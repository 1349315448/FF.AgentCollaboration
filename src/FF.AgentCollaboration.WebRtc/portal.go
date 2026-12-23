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
	peer.OnDataChannel(func(channel *webrtc.DataChannel) {
		if channel.Label() != portalLabel {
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
		channel.OnMessage(func(message webrtc.DataChannelMessage) {
			if message.IsString || len(message.Data) > 96*1024 {
				cancel()
				return
			}
			write.Lock()
			err := writer.Encode(struct {
				Frame []byte `json:"frame"`
			}{message.Data})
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
			if decoder.Decode(&input) != nil || len(input.Frame) > 96*1024 {
				return
			}
			for channel.BufferedAmount() > 256*1024 && ctx.Err() == nil {
				time.Sleep(10 * time.Millisecond)
			}
			if channel.Send(input.Frame) != nil {
				return
			}
		}
	}()
	<-ctx.Done()
	return nil
}
