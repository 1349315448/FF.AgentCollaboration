package main

import (
	"context"
	"encoding/json"
	"net"
	"strings"
	"time"

	"github.com/pion/webrtc/v4"
)

const portalGatherLimit = 5 * time.Second

func portalPath(pair *webrtc.ICECandidatePair) string {
	if pair == nil || pair.Local == nil || pair.Remote == nil {
		return "unknown"
	}
	lan := true
	for _, c := range []*webrtc.ICECandidate{pair.Local, pair.Remote} {
		if c.Typ == webrtc.ICECandidateTypeRelay {
			return "turn-relay"
		}
		ip := net.ParseIP(c.Address)
		if (c.Typ != webrtc.ICECandidateTypeHost && c.Typ != webrtc.ICECandidateTypePrflx) || !(ip.IsPrivate() || ip.IsLinkLocalUnicast()) {
			lan = false
		}
	}
	if lan {
		return "direct-lan"
	}
	return "direct-wan"
}

type candidateCounts struct {
	Host     int  `json:"host"`
	Srflx    int  `json:"srflx"`
	Prflx    int  `json:"prflx"`
	Relay    int  `json:"relay"`
	V4       int  `json:"v4"`
	V6       int  `json:"v6"`
	MdnsSeen bool `json:"mdnsSeen"`
}

func (counts *candidateCounts) add(sdp string) {
	for _, line := range strings.Split(sdp, "\n") {
		if !strings.HasPrefix(line, "a=candidate:") {
			continue
		}
		f := strings.Fields(line)
		if len(f) < 8 || f[6] != "typ" {
			continue
		}
		switch f[7] {
		case "host":
			counts.Host++
		case "srflx":
			counts.Srflx++
		case "prflx":
			counts.Prflx++
		case "relay":
			counts.Relay++
		default:
			continue
		}
		if ip := net.ParseIP(f[4]); ip != nil {
			if ip.To4() != nil {
				counts.V4++
			} else {
				counts.V6++
			}
		} else if strings.HasSuffix(strings.ToLower(f[4]), ".local") {
			counts.MdnsSeen = true
		}
	}
}

func publishPortal(ctx context.Context, peer *webrtc.PeerConnection, answer webrtc.SessionDescription, offer string, writer *json.Encoder) (bool, error) {
	gathered := webrtc.GatheringCompletePromise(peer)
	start := time.Now()
	if err := peer.SetLocalDescription(answer); err != nil {
		return false, err
	}
	return waitPortal(ctx, gathered, time.After(portalGatherLimit), start, offer, func() string { return peer.LocalDescription().SDP }, writer)
}

func waitPortal(ctx context.Context, gathered <-chan struct{}, deadline <-chan time.Time, start time.Time, offer string, local func() string, writer *json.Encoder) (bool, error) {
	timedOut := false
	select {
	case <-ctx.Done():
		return false, ctx.Err()
	case <-gathered:
	case <-deadline:
		timedOut = true
	}
	sdp := local()
	var counts candidateCounts
	counts.add(sdp)
	ok := counts.Host+counts.Srflx+counts.Prflx+counts.Relay > 0
	counts.add(offer)
	result := map[string]any{"gatherMs": time.Since(start).Milliseconds(), "counts": counts, "gatherTimedOut": timedOut}
	if ok {
		result["sdp"] = sdp
	} else {
		result["reason"] = "no_candidates"
	}
	return ok, writer.Encode(result)
}
