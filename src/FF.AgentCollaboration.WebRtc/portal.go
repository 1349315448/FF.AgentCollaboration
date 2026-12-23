package main

import (
	"context"
	"encoding/json"
	"errors"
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
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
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
		channel.OnClose(cancel)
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
				cancel()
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
				cancel()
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
		defer cancel()
		for ctx.Err() == nil {
			var input struct{ Frame []byte }
			if decoder.Decode(&input) != nil || len(input.Frame) == 0 || len(input.Frame) > portalMax {
				return
			}
			for len(input.Frame) > 0 {
				deadline := time.Now().Add(3 * time.Second)
				for channel.BufferedAmount() > 128*1024 {
					if ctx.Err() != nil || time.Now().After(deadline) {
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
					return
				}
			}
		}
	}()
	<-ctx.Done()
	return nil
}
