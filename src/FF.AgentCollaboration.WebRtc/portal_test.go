package main

import (
	"bytes"
	"encoding/json"
	"io"
	"testing"
	"time"

	"github.com/pion/webrtc/v4"
)

func TestDirectLanCandidatePair(t *testing.T) {
	for _, test := range []struct {
		name   string
		kind   webrtc.ICECandidateType
		remote string
		direct bool
	}{
		{"private host", webrtc.ICECandidateTypeHost, "192.168.1.5", true},
		{"private peer reflexive", webrtc.ICECandidateTypePrflx, "192.168.1.5", true},
		{"public peer reflexive", webrtc.ICECandidateTypePrflx, "203.0.113.5", false},
		{"private relay", webrtc.ICECandidateTypeRelay, "192.168.1.5", false},
		{"private server reflexive", webrtc.ICECandidateTypeSrflx, "192.168.1.5", false},
	} {
		t.Run(test.name, func(t *testing.T) {
			pair := &webrtc.ICECandidatePair{
				Local:  &webrtc.ICECandidate{Typ: webrtc.ICECandidateTypeHost, Address: "192.168.1.2"},
				Remote: &webrtc.ICECandidate{Typ: test.kind, Address: test.remote},
			}
			if isDirectLanPair(pair) != test.direct {
				t.Fatalf("unexpected classification for %s", pair)
			}
		})
	}
}

func TestPortalDataChannel(t *testing.T) {
	peer, err := webrtc.NewPeerConnection(webrtc.Configuration{})
	if err != nil {
		t.Fatal(err)
	}
	defer peer.Close()
	channel, err := peer.CreateDataChannel(portalLabel, nil)
	if err != nil {
		t.Fatal(err)
	}
	received := make(chan []byte, 1)
	channel.OnMessage(func(message webrtc.DataChannelMessage) { received <- message.Data })
	offer, err := peer.CreateOffer(nil)
	if err != nil {
		t.Fatal(err)
	}
	gathered := webrtc.GatheringCompletePromise(peer)
	if err := peer.SetLocalDescription(offer); err != nil {
		t.Fatal(err)
	}
	select {
	case <-gathered:
	case <-time.After(5 * time.Second):
		t.Fatal("local ICE gathering timed out")
	}
	input, commands := io.Pipe()
	defer commands.Close()
	responses, output := io.Pipe()
	defer responses.Close()
	done := make(chan error, 1)
	go func() {
		defer output.Close()
		done <- run(input, output, webrtc.ICETransportPolicyAll)
	}()
	encode, decode := json.NewEncoder(commands), json.NewDecoder(responses)
	if err := encode.Encode(startRequest{Role: "portal", Offer: peer.LocalDescription().SDP}); err != nil {
		t.Fatal(err)
	}
	var answer struct{ SDP string }
	if err := decode.Decode(&answer); err != nil {
		t.Fatal(err)
	}
	if err := peer.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeAnswer, SDP: answer.SDP}); err != nil {
		t.Fatal(err)
	}
	var ready struct{ Ready bool }
	if err := decode.Decode(&ready); err != nil || !ready.Ready {
		t.Fatalf("worker failed to connect: %v", err)
	}
	frame := bytes.Repeat([]byte{0x01, 0x8A, 0xFF}, 12000)
	if err := encode.Encode(map[string][]byte{"frame": frame}); err != nil {
		t.Fatal(err)
	}
	var joined []byte
	for {
		select {
		case data := <-received:
			if len(data) < 2 || len(data) >= 16*1024 {
				t.Fatal("unsafe part size")
			}
			joined = append(joined, data[1:]...)
			if err := channel.Send(data); err != nil {
				t.Fatal(err)
			}
			if data[0] == 1 {
				continue
			}
		case <-time.After(5 * time.Second):
			t.Fatal("provider frame timed out")
		}
		break
	}
	if !bytes.Equal(joined, frame) {
		t.Fatal("provider frame changed")
	}
	var reply struct{ Frame []byte }
	if err := decode.Decode(&reply); err != nil || !bytes.Equal(reply.Frame, frame) {
		t.Fatalf("guest frame changed: %v", err)
	}
	if err := commands.Close(); err != nil {
		t.Fatal(err)
	}
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("worker did not stop after input closed")
	}
}
