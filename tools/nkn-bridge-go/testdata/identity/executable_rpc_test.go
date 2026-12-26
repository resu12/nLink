package identity

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

func TestBridgeExecutableRPCFallback(t *testing.T) {
	v := readIdentityVectors(t)
	a, _ := identitySeeds()
	node := newLocalNode(t, v.PublicKeyB)
	// Keep all attempts to the first seed in discovery, before any WS dial.
	started := make(chan string, 12)
	retired := make(chan string, 12)
	blocked := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var req struct {
			Method string
			Params struct{ Address string }
		}
		if json.NewDecoder(r.Body).Decode(&req) != nil {
			t.Error("invalid discovery")
			return
		}
		key := req.Method + ":" + req.Params.Address
		select {
		case started <- key:
		default:
			t.Error("too many attempts")
			return
		}
		select {
		case <-r.Context().Done():
			retired <- key
		case <-time.After(5 * time.Second):
			t.Error("discovery outlived its owning attempt")
		}
	}))
	t.Cleanup(blocked.Close)
	p := startBridge(t)
	p.command(t, map[string]any{"cmd": "connect", "id": 9, "connectId": "fallback", "identifier": "owner", "seedBase64": a, "numSubClients": 1,
		"seedRpc": blocked.URL + ";" + node.rpc, "preflightRpcEnabled": true, "fallbackDelayMs": 1000})
	if p.event(t, "rpc_preflight")["connectId"] != "fallback" {
		t.Fatal("missing preflight")
	}
	progress := func(event, rpc, stage string, tls float64) {
		t.Helper()
		r := p.event(t, event)
		if r["connectId"] != "fallback" || r["rpc"] != rpc || r["stage"] != stage || r["tls"] != tls {
			t.Fatalf("incorrect %s for %s", event, stage)
		}
	}
	progress("rpc_selected", blocked.URL, "initial", 0)
	if r := p.event(t, "ok"); r["cmd"] != "connect" || r["id"] != 9.0 {
		t.Fatal("missing initial ACK")
	}
	p.write(t, []byte("{\"cmd\":\"pi"))
	for _, attempt := range []struct {
		rpc, stage string
		tls        float64
	}{{blocked.URL, "tls_fallback", 1}, {node.rpc, "fallback", 0}} {
		progress("rpc_fallback_attempt", attempt.rpc, attempt.stage, attempt.tls)
		progress("rpc_selected", attempt.rpc, attempt.stage, attempt.tls)
	}
	p.write(t, []byte("ng\",\"id\":\"partial\"}\n"))
	if p.event(t, "pong")["id"] != "partial" {
		t.Fatal("lost partial input")
	}
	lanes := node.register(t, p, "fallback", "owner", v.PublicKey)
	for _, events := range []chan string{started, retired} {
		seen := map[string]bool{}
		for range 12 {
			select {
			case key := <-events:
				seen[key] = true
			case <-time.After(time.Second):
				t.Fatal("missing SDK discovery or cancellation")
			}
		}
		for _, method := range []string{"getwsaddr", "getwssaddr"} {
			for _, prefix := range []string{"", "__0__."} {
				for _, suffix := range []string{"", "-media", "-bulk"} {
					if !seen[method+":"+prefix+"owner"+suffix+"."+v.PublicKey] {
						t.Fatalf("missing %s discovery or cancellation", method)
					}
				}
			}
		}
	}
	p.command(t, map[string]any{"cmd": "shutdown"})
	p.finish(t)
	assertRetired(t, lanes)
}
