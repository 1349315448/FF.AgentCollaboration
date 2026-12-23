package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"sync"
	"time"

	"github.com/pion/webrtc/v4"
)

const portalLabel = "ff-portal-v1"

// Ordered binary messages carry one fragment flag followed by ciphertext.
// Reassemble before AES-GCM verification. A fragment never advances the nonce.
const portalPart = 15 * 1024
const portalMax = 96 * 1024

func servePortal(decoder *json.Decoder, writer *json.Encoder, request startRequest) error {
	peer, err := webrtc.NewPeerConnection(webrtc.Configuration{ICEServers: request.IceServers})
	if err != nil {
		return err
	}
	defer peer.Close()
	ctx, cancel := context.WithCancelCause(context.Background())
	defer cancel(nil)
	peer.OnICEConnectionStateChange(func(state webrtc.ICEConnectionState) {
		switch state {
		case webrtc.ICEConnectionStateFailed:
			cancel(errors.New("ice_failed"))
		case webrtc.ICEConnectionStateClosed:
			cancel(errors.New("rtc_closed"))
		}
	})
	opened := make(chan *webrtc.DataChannel, 1)
	var write sync.Mutex
	var claimed sync.Once
	peer.OnDataChannel(func(channel *webrtc.DataChannel) {
		accepted := false
		if channel.Label() == portalLabel && channel.Ordered() {
			claimed.Do(func() { accepted = true })
		}
		if !accepted {
			_ = channel.Close()
			return
		}
		channel.OnClose(func() { cancel(errors.New("rtc_closed")) })
		channel.OnOpen(func() {
			select {
			case opened <- channel:
			default:
				_ = channel.Close()
			}
		})
		var pending []byte
		channel.OnMessage(func(message webrtc.DataChannelMessage) {
			data := message.Data
			if message.IsString || len(data) < 2 || len(data) > portalPart+1 || data[0] > 1 ||
				(data[0] == 1 && len(data) != portalPart+1) || len(pending)+len(data)-1 > portalMax {
				cancel(errors.New("dc_fragment_error"))
				return
			}
			if data[0] == 1 {
				pending = append(pending, data[1:]...)
				return
			}
			frame := data[1:]
			if pending != nil {
				frame = append(pending, frame...)
				pending = nil
			}
			write.Lock()
			err := writer.Encode(struct {
				Frame []byte `json:"frame"`
			}{frame})
			write.Unlock()
			if err != nil {
				cancel(errors.New("pipe_closed"))
			}
		})
	})
	if err := peer.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeOffer, SDP: request.Offer}); err != nil {
		return err
	}
	answer, err := peer.CreateAnswer(nil)
	if err != nil {
		return err
	}
	if ok, err := publishPortal(ctx, peer, answer, request.Offer, writer); !ok || err != nil {
		return err
	}
	var channel *webrtc.DataChannel
	select {
	case channel = <-opened:
	case <-ctx.Done():
		return ctx.Err()
	case <-time.After(10 * time.Second):
		return errors.New("remote device ICE negotiation timed out")
	}
	write.Lock()
	pair, _ := peer.SCTP().Transport().ICETransport().GetSelectedCandidatePair()
	err = writer.Encode(map[string]any{"ready": true, "transport": portalPath(pair)})
	write.Unlock()
	if err != nil {
		return err
	}
	go func() {
		defer cancel(errors.New("pipe_closed"))
		for ctx.Err() == nil {
			var input struct{ Frame []byte }
			if decoder.Decode(&input) != nil || len(input.Frame) == 0 || len(input.Frame) > portalMax {
				return
			}
			for len(input.Frame) > 0 {
				deadline := time.Now().Add(10 * time.Second)
				for channel.BufferedAmount() > 256*1024 {
					if time.Now().After(deadline) {
						cancel(errors.New("dc_backpressure"))
						return
					}
					if ctx.Err() != nil {
						return
					}
					time.Sleep(10 * time.Millisecond)
				}
				n := min(portalPart, len(input.Frame))
				part := make([]byte, 1+n)
				copy(part[1:], input.Frame[:n])
				input.Frame = input.Frame[n:]
				if len(input.Frame) > 0 {
					part[0] = 1
				}
				if ctx.Err() != nil || channel.Send(part) != nil {
					cancel(errors.New("dc_send_error"))
					return
				}
			}
		}
	}()
	<-ctx.Done()
	// Only fixed local causes, never peer text or the JSON frame stream.
	fmt.Fprintln(os.Stderr, "portal_closed", context.Cause(ctx))
	return nil
}
