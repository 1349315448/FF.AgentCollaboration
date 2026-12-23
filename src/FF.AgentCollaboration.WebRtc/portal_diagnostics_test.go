package main

import (
	"bytes"
	"context"
	"encoding/json"
	"github.com/pion/webrtc/v4"
	"strings"
	"testing"
	"time"
)

func TestPortalPath(t *testing.T) {
	if portalPath(nil) != "unknown" {
		t.Fatal("missing pair")
	}
	for _, c := range []struct {
		a, b string
		typ  webrtc.ICECandidateType
		want string
	}{
		{"10.1.1.1", "192.168.1.2", webrtc.ICECandidateTypePrflx, "direct-lan"},
		{"fd00::1", "fe80::1", webrtc.ICECandidateTypeHost, "direct-lan"},
		{"2001:db8::1", "2001:db8::2", webrtc.ICECandidateTypeHost, "direct-wan"},
		{"10.1.1.1", "192.168.1.2", webrtc.ICECandidateTypeSrflx, "direct-wan"},
		{"10.1.1.1", "192.168.1.2", webrtc.ICECandidateTypeRelay, "turn-relay"},
	} {
		a := &webrtc.ICECandidate{Address: c.a, Typ: webrtc.ICECandidateTypeHost}
		b := &webrtc.ICECandidate{Address: c.b, Typ: c.typ}
		if portalPath(&webrtc.ICECandidatePair{Local: a, Remote: b}) != c.want || portalPath(&webrtc.ICECandidatePair{Local: b, Remote: a}) != c.want {
			t.Fatal(c.want)
		}
	}
}
func TestPortalGather(t *testing.T) {
	if portalGatherLimit != 5*time.Second {
		t.Fatal(portalGatherLimit)
	}
	offer := "a=candidate:1 1 udp 1 test.local 1 typ host\na=candidate:2 1 udp 1 2001:db8::2 1 typ srflx\na=candidate:3 1 udp 1 192.0.2.1 3 typ relay\na=candidate:4 1 udp 1 192.0.2.2 4 typ prflx"
	var c candidateCounts
	c.add(offer)
	raw, _ := json.Marshal(c)
	if c != (candidateCounts{1, 1, 1, 1, 2, 1, true}) || strings.ContainsAny(string(raw), ".") || strings.Contains(string(raw), "db8") {
		t.Fatal("counts")
	}
	for _, complete := range []bool{true, false} {
		for _, valid := range []bool{true, false} {
			var out bytes.Buffer
			gathered := make(chan struct{})
			deadline := make(chan time.Time)
			if complete {
				close(gathered)
			} else {
				close(deadline)
			}
			local := func() string {
				if valid {
					return offer
				}
				return "v=0"
			}
			ok, err := waitPortal(context.Background(), gathered, deadline, time.Now(), offer, local, json.NewEncoder(&out))
			if err != nil || ok != valid || strings.Contains(out.String(), "no_candidates") == valid || strings.Contains(out.String(), "test.local") != valid {
				t.Fatal("gather result")
			}
		}
	}
}
