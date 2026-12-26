package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"maps"
	"os"
	"os/exec"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"

	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

type countedLane struct {
	*fixtureLane
	closes int
}

// synctest.Wait finishes the current tick. Take snapshots under the writers'
// lock so reads are also ordered before callbacks on the next tick.
type timedFixture struct {
	mu    sync.Mutex
	lanes []*fixtureLane
	out   []byte
}

func (f *timedFixture) Write(p []byte) (int, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.out = append(f.out, p...)
	return len(p), nil
}

func (f *timedFixture) snapshot() ([]*fixtureLane, []byte) {
	f.mu.Lock()
	defer f.mu.Unlock()
	return slices.Clone(f.lanes), bytes.Clone(f.out)
}

func startTimedFixture(t *testing.T) (*io.PipeWriter, *timedFixture, func()) {
	in, input := io.Pipe()
	stderr, diagnostic := io.Pipe()
	go io.Copy(io.Discard, stderr)
	f := new(timedFixture)
	factory := newFixtureLanes()
	done := make(chan error, 1)
	go func() {
		done <- stdio.Run(in, f, diagnostic, func(id string) stdio.Lane {
			l := factory(id).(*fixtureLane)
			f.mu.Lock()
			f.lanes = append(f.lanes, l)
			f.mu.Unlock()
			return l
		})
	}()
	return input, f, func() {
		input.Close()
		if err := <-done; err != nil {
			t.Error(err)
		}
		diagnostic.Close()
		stderr.Close()
	}
}

func TestFixtureOneTLSFallbackWithoutTraffic(t *testing.T) {
	checkFixtureRPCFallback(t, false)
}

func TestFixtureMultiRPCFallbackWithoutTraffic(t *testing.T) {
	checkFixtureRPCFallback(t, true)
}

func checkFixtureRPCFallback(t *testing.T, multiple bool) {
	const a, b = "https://rpc-a.test", "https://rpc-b.test"
	type window struct {
		rpc, key, stage string
		attempts        float64
		ready, clients  int
	}
	stimulus, seed := "NLINK_FIXTURE_TLS_ONLY_RPC", a
	windows := []window{
		{a, "abaaf283", "initial", 0, 0, 3},
		{a, "abaaf283", "tls_fallback", 1, 1, 6},
		{a, "abaaf283", "tls_fallback", 0, 1, 6},
	}
	if multiple {
		stimulus, seed = "NLINK_FIXTURE_UNREADY_RPC", a+";"+b
		windows = []window{
			{a, "abaaf283", "initial", 0, 0, 3},
			{a, "abaaf283", "tls_fallback", 1, 0, 6},
			{b, "6a213cc8", "fallback", 1, 1, 9},
			{b, "6a213cc8", "fallback", 0, 1, 9},
		}
	}
	type scenario struct {
		name, optIn string
		preflight   bool
	}
	cases := []scenario{
		{"enabled", "1", false}, {"default", "", false}, {"partial", "1", false},
		{"progress", "1", true}, {"progress-only", "", true},
	}
	if !multiple {
		cases = append(cases, scenario{"preflight-timeout", "1", true})
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", tc.optIn)
			t.Setenv(stimulus, a)
			synctest.Test(t, func(t *testing.T) {
				input, fixture, stop := startTimedFixture(t)
				defer stop()
				options := ""
				if tc.preflight || tc.name == "enabled" {
					options = fmt.Sprintf(`,"preflightRpcEnabled":%t,"preflightTimeoutMs":700,"preflightConcurrency":8,"preflightCacheTtlMs":600000`, tc.preflight)
				}
				delay, ticks := 2500.0, windows
				if tc.name == "preflight-timeout" {
					delay, ticks = 1000, windows[1:] // TLS is ready before the first health tick.
				} else {
					options += `,"fallbackDelayMs":2500`
				}
				started := time.Now()
				start := float64(started.UnixMilli())
				if _, err := fmt.Fprintf(input, `{"cmd":"connect","id":"bootstrap","identifier":"peer","connectId":"attempt-A","seedRpc":%q%s}`+"\n", seed, options); err != nil {
					t.Fatal(err)
				}
				synctest.Wait()
				if tc.name == "preflight-timeout" {
					time.Sleep(999 * time.Millisecond)
					synctest.Wait()
					lanes, _ := fixture.snapshot()
					if len(lanes) != 3 {
						t.Fatalf("999 ms: got %d lanes, want only the initial three", len(lanes))
					}
					time.Sleep(time.Millisecond)
					synctest.Wait()
					lanes, _ = fixture.snapshot()
					if len(lanes) != 6 {
						t.Fatalf("1000 ms: got %d lanes, want one TLS retry (six lanes total)", len(lanes))
					}
				}
				offset := 0
				var transcript []map[string]any
				acks, ready, pongs := 0, 0, 0
				for i, want := range ticks {
					// Leave the same ping incomplete across every fallback deadline.
					if tc.name == "partial" && (i == 1 || i == len(ticks)-1) {
						part := "{\"cmd\":\"pi"
						if i != 1 {
							part = "ng\",\"id\":\"split\"}\n"
						}
						if _, err := io.WriteString(input, part); err != nil {
							t.Fatal(err)
						}
						synctest.Wait()
					}
					time.Sleep(time.Until(started.Add(time.Duration(i+1) * 2 * time.Second)))
					synctest.Wait()
					lanes, out := fixture.snapshot()
					if len(lanes) != want.clients {
						t.Fatalf("tick %d: got %d lanes, want %d", i+1, len(lanes), want.clients)
					}
					for j, l := range lanes {
						rpc := a
						if j >= 6 {
							rpc = b
						}
						if l.message == nil || l.rpc != rpc || l.tls != (j/3 == 1) || l.id != []string{"peer", "peer-media", "peer-bulk"}[j%3] {
							t.Fatalf("tick %d: unexpected bootstrap on lane %d (%s, %q, tls=%v)", i+1, j, l.id, l.rpc, l.tls)
						}
						select {
						case <-l.stopped:
							if j >= want.clients-3 {
								t.Fatalf("current lane %d closed", j)
							}
						default:
							if j < want.clients-3 {
								t.Fatalf("retired lane %d still open", j)
							}
						}
					}
					summaries := 0
					dec := json.NewDecoder(bytes.NewReader(out[offset:]))
					offset = len(out)
					for {
						var r map[string]any
						err := dec.Decode(&r)
						if err == io.EOF {
							break
						}
						if err != nil {
							t.Fatal(err) // No binary payloads.
						}
						if r["type"] == "pong" && r["id"] == "split" {
							pongs++
						}
						event, _ := r["event"].(string)
						if strings.HasPrefix(event, "rpc_") || event == "ok" {
							transcript = append(transcript, r)
						}
						switch r["event"] {
						case "ok":
							acks++
						case "ready":
							ready++
							transcript = append(transcript, map[string]any{"event": event, "connectId": r["connectId"]})
							if r["connectId"] != "attempt-A" {
								t.Fatalf("changed connect identity: %v", r)
							}
						case "error", "disconnected":
							t.Fatalf("unexpected protocol record: %v", r)
						case "bridge_transport_health_summary":
							summaries++
							fields := map[string]any{"rpc_fallback_attempt_count_since_last": want.attempts,
								"selected_rpc": want.rpc, "selected_rpc_key": want.key, "selected_rpc_stage": want.stage,
								"control_ready": float64(want.ready), "media_ready": float64(want.ready), "bulk_ready": float64(want.ready),
								"ready_emitted": float64(want.ready), "sample_window_ms": 2000.0, "frames_sent_since_last": 0.0,
								"total_messages_received_since_last": 0.0, "total_bytes_received_since_last": 0.0}
							for name, want := range fields {
								if r[name] != want {
									t.Errorf("tick %d: %s = %v, want %v", i+1, name, r[name], want)
								}
							}
						}
					}
					if acks != 1 || ready != want.ready || (tc.optIn == "1" && summaries != 1) || (tc.optIn == "" && summaries != 0) {
						t.Fatalf("tick %d: %d ACKs, %d ready events and %d summaries", i+1, acks, ready, summaries)
					}
				}
				if tc.name == "partial" && pongs != 1 {
					t.Fatalf("got %d replies to split ping", pongs)
				}
				// Same progress fields and ACK/ready ordering as the Node transcript.
				ack := map[string]any{"event": "ok", "cmd": "connect", "id": "bootstrap"}
				expected := []map[string]any{ack}
				if tc.preflight {
					expected = []map[string]any{
						{"event": "rpc_preflight", "connectId": "attempt-A", "timeoutMs": 700.0, "concurrency": 8.0, "cacheTtlMs": 600000.0, "ts": start},
						{"event": "rpc_selected", "connectId": "attempt-A", "rpc": a, "stage": "initial", "tls": 0.0, "ts": start},
						ack,
						{"event": "rpc_fallback_attempt", "connectId": "attempt-A", "rpc": a, "stage": "tls_fallback", "tls": 1.0, "fallbackDelayMs": delay, "ts": start + delay},
						{"event": "rpc_selected", "connectId": "attempt-A", "rpc": a, "stage": "tls_fallback", "tls": 1.0, "ts": start + delay},
					}
					if multiple {
						expected = append(expected,
							map[string]any{"event": "rpc_fallback_attempt", "connectId": "attempt-A", "rpc": b, "stage": "fallback", "tls": 0.0, "fallbackDelayMs": 2500.0, "ts": start + 5000},
							map[string]any{"event": "rpc_selected", "connectId": "attempt-A", "rpc": b, "stage": "fallback", "tls": 0.0, "ts": start + 5000})
					}
				}
				expected = append(expected, map[string]any{"event": "ready", "connectId": "attempt-A"})
				if !slices.EqualFunc(transcript, expected, maps.Equal[map[string]any, map[string]any]) {
					t.Fatalf("bootstrap transcript: got %v, want %v", transcript, expected)
				}
			})
		})
	}
}

func TestFixtureReconnectCancelsPendingRPCFallback(t *testing.T) {
	const rpc = "https://rpc-a.test"
	t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", "1")
	t.Setenv("NLINK_FIXTURE_TLS_ONLY_RPC", rpc)
	synctest.Test(t, func(t *testing.T) {
		input, fixture, stop := startTimedFixture(t)
		defer stop()
		start := time.Now()
		connect := func(peer string) {
			t.Helper()
			if _, err := fmt.Fprintf(input, `{"cmd":"connect","id":%q,"identifier":%q,"connectId":%q,"seedRpc":%q,"preflightRpcEnabled":true,"fallbackDelayMs":2500}`+"\n", peer, peer, peer, rpc); err != nil {
				t.Fatal(err)
			}
			synctest.Wait()
		}
		checkLanes := func(ms, count int) {
			t.Helper()
			time.Sleep(time.Until(start.Add(time.Duration(ms) * time.Millisecond)))
			synctest.Wait()
			lanes, out := fixture.snapshot()
			if len(lanes) != count {
				t.Fatalf("%d ms: got %d lanes, want %d", ms, len(lanes), count)
			}
			wantReady := 0
			if ms >= 4500 {
				wantReady = 1
			}
			if ready := bytes.Count(out, []byte(`"event":"ready"`)); ready != wantReady {
				t.Fatalf("%d ms: got %d ready events, want %d", ms, ready, wantReady)
			}
			for i, l := range lanes {
				peer := "replacement"
				if i < 3 {
					peer = "original"
				}
				if l.id != peer+[]string{"", "-media", "-bulk"}[i%3] || l.message == nil || l.rpc != rpc || l.tls != (i >= 6) {
					t.Fatalf("%d ms: unexpected bootstrap on lane %d (%s, %q, tls=%v)", ms, i, l.id, l.rpc, l.tls)
				}
				select {
				case <-l.stopped:
					if i >= count-3 {
						t.Fatalf("%d ms: current lane %d closed", ms, i)
					}
				default:
					if i < count-3 {
						t.Fatalf("%d ms: retired lane %d still open", ms, i)
					}
				}
			}
		}
		connect("original")
		checkLanes(2000, 3)
		connect("replacement")
		checkLanes(2000, 6)
		checkLanes(2500, 6) // Retired deadline must not replace the new plain lanes.
		checkLanes(4499, 6)
		checkLanes(4500, 9)
		checkLanes(8000, 9)

		var attempts []any
		var events []string
		_, out := fixture.snapshot()
		for dec := json.NewDecoder(bytes.NewReader(out)); ; {
			var r map[string]any
			err := dec.Decode(&r)
			if err == io.EOF {
				break
			}
			if err != nil {
				t.Fatal(err) // No binary payloads.
			}
			event, _ := r["event"].(string)
			switch event {
			case "bridge_transport_health_summary":
				attempts = append(attempts, r["rpc_fallback_attempt_count_since_last"])
				if r["frames_sent_since_last"] != 0.0 || r["total_messages_received_since_last"] != 0.0 || r["total_bytes_received_since_last"] != 0.0 {
					t.Fatalf("unexpected traffic: %v", r)
				}
			case "ok":
				events = append(events, "ok:"+r["id"].(string))
			case "ready":
				events = append(events, "ready:"+r["connectId"].(string))
				if r["controlAddress"] != "replacement.fixture" {
					t.Fatalf("wrong ready peer: %v", r)
				}
			case "error", "disconnected":
				t.Fatalf("unexpected protocol record: %v", r)
			default:
				if strings.HasPrefix(event, "rpc_") {
					events = append(events, fmt.Sprintf("%s:%s@%d", event, r["connectId"], int64(r["ts"].(float64))-start.UnixMilli()))
					if event == "rpc_fallback_attempt" && (r["rpc"] != rpc || r["stage"] != "tls_fallback" || r["tls"] != 1.0 || r["fallbackDelayMs"] != 2500.0) {
						t.Fatalf("wrong retry: %v", r)
					}
				}
			}
		}
		want := []string{
			"rpc_preflight:original@0", "rpc_selected:original@0", "ok:original",
			"rpc_preflight:replacement@2000", "rpc_selected:replacement@2000", "ok:replacement",
			"rpc_fallback_attempt:replacement@4500", "rpc_selected:replacement@4500", "ready:replacement",
		}
		if !slices.Equal(attempts, []any{0.0, 0.0, 1.0, 0.0}) || !slices.Equal(events, want) {
			t.Fatalf("fallback counts %v, events %v", attempts, events)
		}
	})
}

func TestFixtureOneTLSFallbackDuringHeldJSONSend(t *testing.T) {
	const rpc = "https://rpc-a.test"
	t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", "1")
	t.Setenv("NLINK_FIXTURE_TLS_ONLY_RPC", rpc)
	synctest.Test(t, func(t *testing.T) {
		input, fixture, stop := startTimedFixture(t)
		defer stop()
		write := func(line string) {
			t.Helper()
			if _, err := io.WriteString(input, line+"\n"); err != nil {
				t.Fatal(err)
			}
			synctest.Wait()
		}
		write(`{"cmd":"connect","id":"bootstrap","identifier":"peer","connectId":"attempt-A","seedRpc":"https://rpc-a.test","fallbackDelayMs":2500}`)
		write(`{"cmd":"send","id":"held","destination":"hold-control.fixture","payloadBase64":"YQ=="}`)
		_, entry := fixture.snapshot()
		if bytes.Count(entry, []byte("entered-control.fixture")) != 1 || bytes.Contains(entry, []byte(`"event":"ready"`)) {
			t.Fatalf("expected one send entry before readiness: %q", entry)
		}
		offset := len(entry) // Discard the connect ACK and binary entry marker.
		write(`{"cmd":"ping","id":"queued"}`)
		time.Sleep(2499 * time.Millisecond)
		synctest.Wait()
		lanes, out := fixture.snapshot()
		if len(lanes) != 3 || len(lanes[0].gates["control"]) != 1 ||
			bytes.Contains(out[offset:], []byte(`"id":`)) || bytes.Contains(out[offset:], []byte(`"event":"ready"`)) {
			t.Fatalf("send did not stay pending until fallback: %s", out[offset:])
		}
		time.Sleep(time.Millisecond)
		synctest.Wait()
		lanes, out = fixture.snapshot()
		if ready := bytes.Count(out[offset:], []byte(`"event":"ready"`)); len(lanes) != 6 || ready != 1 {
			t.Fatalf("at 2500 ms: got %d lanes and %d ready events, want 6 and 1", len(lanes), ready)
		}
		time.Sleep(3500 * time.Millisecond)
		synctest.Wait()
		lanes, out = fixture.snapshot()
		if len(lanes) != 6 {
			t.Fatalf("unexpected additional bootstrap: %d lanes", len(lanes))
		}
		for i, l := range lanes {
			if l.rpc != rpc || l.tls != (i >= 3) || l.message == nil {
				t.Fatalf("unexpected bootstrap on lane %d", i)
			}
		}
		var attempts []any
		var replies []map[string]any
		for dec := json.NewDecoder(bytes.NewReader(out[offset:])); ; {
			var r map[string]any
			err := dec.Decode(&r)
			if err == io.EOF {
				break
			}
			if err != nil {
				t.Fatal(err)
			}
			if r["event"] == "bridge_transport_health_summary" {
				attempts = append(attempts, r["rpc_fallback_attempt_count_since_last"])
			} else if r["id"] != nil || r["event"] == "ready" || r["event"] == "disconnected" {
				replies = append(replies, r)
			}
		}
		if !slices.Equal(attempts, []any{0.0, 1.0, 0.0}) || len(replies) != 3 ||
			replies[0]["event"] != "ready" || replies[0]["connectId"] != "attempt-A" ||
			replies[1]["event"] != "error" || replies[1]["id"] != "held" || replies[1]["reason"] != "send failed." ||
			replies[2]["type"] != "pong" || replies[2]["id"] != "queued" {
			t.Fatalf("fallback counts %v, replies %v", attempts, replies)
		}
	})
}

func TestFixtureSDKErrorHealthWindows(t *testing.T) {
	for _, tc := range []struct{ name, optIn string }{{"enabled", "1"}, {"default", ""}} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", tc.optIn)
			t.Setenv("NLINK_FIXTURE_HEALTH_SDK_ERRORS", "1")
			synctest.Test(t, func(t *testing.T) {
				input, fixture, stop := startTimedFixture(t)
				defer stop()
				if _, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n"); err != nil {
					t.Fatal(err)
				}
				synctest.Wait()
				ready, offset := 0, 0
				for i, counts := range [][2]int{{1, 2}, {0, 0}} {
					time.Sleep(2 * time.Second)
					synctest.Wait()
					summaries := 0
					_, out := fixture.snapshot()
					dec := json.NewDecoder(bytes.NewReader(out[offset:]))
					offset = len(out)
					for {
						var r map[string]any
						err := dec.Decode(&r)
						if err == io.EOF {
							break
						}
						if err != nil { // In particular, binary payloads aren't allowed.
							t.Fatal(err)
						}
						switch r["event"] {
						case "ready":
							ready++
						case "disconnected", "error":
							t.Fatalf("unexpected protocol record: %v", r)
						case "bridge_transport_health_summary":
							summaries++
							fields := map[string]any{"connect_failed_count_since_last": float64(counts[0]), "ws_error_count_since_last": float64(counts[1]),
								"sample_window_ms": 2000.0, "control_ready": 1.0, "media_ready": 1.0, "bulk_ready": 1.0, "ready_emitted": 1.0,
								"disconnect_count_since_last": 0.0, "latest_disconnect_reason": "(none)", "frames_sent_since_last": 0.0,
								"total_messages_received_since_last": 0.0, "total_bytes_received_since_last": 0.0}
							for name, want := range fields {
								if r[name] != want {
									t.Errorf("tick %d: %s = %v, want %v", i+1, name, r[name], want)
								}
							}
						}
					}
					if ready != 1 || (tc.optIn == "" && summaries != 0) || (tc.optIn == "1" && summaries != 1) {
						t.Fatalf("tick %d: got %d ready events and %d health summaries", i+1, ready, summaries)
					}
				}
			})
		})
	}
}

func (l *countedLane) Close() { l.closes++; l.fixtureLane.Close() }

func TestNoUnsubscribeFixtureStillSupportsPublish(t *testing.T) {
	lane := newFixtureLanes()("no-unsubscribe-fixture")
	if _, ok := lane.(stdio.DirectSender); !ok {
		t.Fatal("disabling unsubscribe also hid direct send")
	}
	if _, ok := lane.(stdio.Publisher); !ok {
		t.Fatal("disabling unsubscribe also hid publish")
	}
	if _, ok := lane.(interface{ Unsubscribe(string, string) error }); ok {
		t.Fatal("unsubscribe should remain unavailable")
	}
}

func TestControlReleasePublishesOnlyItsHeldEchoBeforeReturning(t *testing.T) {
	makeLane := newFixtureLanes()
	control := makeLane("peer")
	_ = makeLane("peer-media")
	bulk := makeLane("peer-bulk")
	var seen []string
	err := bulk.Start(func(string) error { return nil }, func(src, _ string, data []byte, _ time.Time) (bool, error) {
		seen = append(seen, src+":"+string(data))
		return true, nil
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	wait1, err := bulk.BeginSend("hold-bulk-1.fixture", []byte("first"))
	if err != nil {
		t.Fatal(err)
	}
	wait2, err := bulk.BeginSend("hold-bulk-2.fixture", []byte("second"))
	if err != nil {
		t.Fatal(err)
	}
	waitRelease, err := control.BeginSend("release-bulk-1.fixture", nil)
	if err == nil && waitRelease != nil {
		err = waitRelease()
	}
	if err != nil || !slices.Equal(seen, []string{"entered-bulk-1.fixture:first", "entered-bulk-2.fixture:second", "hold-bulk-1.fixture:first"}) {
		t.Fatalf("release returned before publishing exactly the selected echo: %v / %v", seen, err)
	}
	bulk.Close()
	if err := wait1(); err != nil {
		t.Fatalf("retirement changed an already-published release: %v", err)
	}
	if err := wait2(); err == nil || len(seen) != 3 {
		t.Fatal("retirement completed or echoed the unrelated hold")
	}
}

func TestFanoutFailedAdmissionPreservesNotReadyOnce(t *testing.T) {
	for _, failure := range []string{"occupied", "oversized-marker"} {
		t.Run(failure, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				// Connect the fixture to the real marker encoder, including its 64 KiB limit.
				in, input := io.Pipe()
				stderr, diagnostic := io.Pipe()
				defer stderr.Close()
				var out bytes.Buffer
				var control stdio.Lane
				var bulk *roundRobinLane
				done := make(chan error, 1)
				lanes := newFixtureLanes()
				go func() {
					done <- stdio.Run(in, &out, diagnostic, func(id string) stdio.Lane {
						l := lanes(id)
						switch id {
						case "round-robin-fixture":
							control = l
						case "round-robin-fixture-bulk":
							bulk = l.(*roundRobinLane)
						}
						return l
					})
				}()
				defer func() {
					input.Close()
					if err := <-done; err != nil {
						t.Error(err)
					}
				}()
				if _, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"round-robin-fixture\"}\n"); err != nil {
					t.Fatal(err)
				}
				synctest.Wait()
				const once = "rr-fanout-not-ready-once.fixture"
				payload := []byte{0, 255, 10, 13, 128}
				release := func() error {
					_, err := control.BeginSend("release-bulk-fanout.fixture", nil)
					return err
				}
				if failure == "occupied" {
					owner, err := bulk.BeginDirectSend("rr-fanout-refused.fixture", payload, true)
					if owner == nil || err != nil {
						t.Fatalf("first hold: %v", err)
					}
					if wait, err := bulk.BeginDirectSend(once, payload, true); wait != nil || err == nil || err.Error() != "fanout gate already occupied" {
						t.Fatalf("busy admission: wait=%t err=%v", wait != nil, err)
					}
					if bytes.Count(out.Bytes(), []byte("bulk-fanout-call.fixture")) != 2 {
						t.Error("the busy SDK call did not publish its marker")
					}
					if err := release(); err != nil {
						t.Fatal(err)
					}
					if err := owner(); err == nil || err.Error() != "Fixture fanout refused." {
						t.Fatalf("wrong owner's release: %v", err)
					}
				} else {
					if wait, err := bulk.BeginDirectSend(once, make([]byte, 64<<10), true); wait != nil || err == nil || err.Error() != "message exceeds protocol v2 limits" {
						t.Fatalf("oversized marker: wait=%t err=%v", wait != nil, err)
					}
					if err := release(); err == nil {
						t.Error("failed marker left a releasable gate")
					}
				}
				wait, err := bulk.BeginDirectSend(once, payload, true)
				if wait == nil || err != nil {
					t.Fatalf("first admitted not-ready outcome lost: wait=%t err=%v", wait != nil, err)
				}
				if err := release(); err != nil {
					t.Fatal(err)
				}
				if err := wait(); !errors.Is(err, stdio.ErrBulkNotReady) {
					t.Fatalf("not-ready release: %v", err)
				}
				if wait, err := bulk.BeginDirectSend(once, payload, true); wait != nil || err != nil {
					t.Fatalf("outcome was not one-shot: wait=%t err=%v", wait != nil, err)
				}
			})
		})
	}
}

func TestReconnectRejectsFanoutRetryWaitingForAdmission(t *testing.T) {
	checkFanoutRetryAtReconnect(t, "admission")
}

func TestReconnectCountsFanoutRetryOnlyIfMarkerPublished(t *testing.T) {
	for _, boundary := range []string{"before-publication", "after-publication"} {
		t.Run(boundary, func(t *testing.T) { checkFanoutRetryAtReconnect(t, boundary) })
	}
}

func checkFanoutRetryAtReconnect(t *testing.T, boundary string) {
	synctest.Test(t, func(t *testing.T) {
		in, input := io.Pipe()
		stderr, diagnostic := io.Pipe()
		defer stderr.Close()
		go io.Copy(io.Discard, stderr)
		var out bytes.Buffer
		var old *roundRobinLane
		done := make(chan error, 1)
		lanes := newFixtureLanes()
		go func() {
			done <- stdio.Run(in, &out, diagnostic, func(id string) stdio.Lane {
				l := lanes(id)
				if id == "round-robin-fixture-bulk" {
					old = l.(*roundRobinLane)
				}
				return l
			})
		}()
		defer func() {
			input.Close()
			if err := <-done; err != nil {
				t.Error(err)
			}
		}()
		write := func(frame []byte) {
			t.Helper()
			if _, err := input.Write(frame); err != nil {
				t.Fatal(err)
			}
			synctest.Wait()
		}
		send := func(lane byte, dst string) {
			h := make([]byte, 16)
			h[1], h[2], h[3] = 2, 1, lane
			binary.LittleEndian.PutUint16(h[6:], uint16(len(dst)))
			binary.LittleEndian.PutUint32(h[10:], 1)
			write(append(append(h, dst...), 42))
		}
		write([]byte("{\"cmd\":\"connect\",\"identifier\":\"round-robin-fixture\"}\n{\"cmd\":\"setBulkSendPolicy\",\"mode\":\"round_robin\",\"concurrency\":4}\n"))
		if old == nil {
			t.Fatal("round-robin bulk lane did not start")
		}
		var release func()
		var atMarker bool
		var retry atomic.Bool
		if boundary != "admission" {
			allow := make(chan struct{})
			release = func() { close(allow) }
			publish := old.message
			old.message = func(src, topic string, data []byte, arrived time.Time) (bool, error) {
				if src != "bulk-fanout-call.fixture" || !retry.Load() {
					return publish(src, topic, data, arrived)
				}
				atMarker = true
				if boundary == "before-publication" {
					<-allow
				}
				published, err := publish(src, topic, data, arrived)
				if boundary == "after-publication" {
					<-allow
				}
				return published, err
			}
		}
		send(2, "rr-reject-all.fixture") // An independent fanout really succeeded.
		send(2, "rr-fanout-not-ready-once.fixture")
		send(0, "release-bulk-fanout.fixture")
		if boundary == "admission" {
			old.fanout.lock()
			release = old.fanout.unlock
		} else {
			retry.Store(true)
		}
		defer func() {
			if release != nil {
				release()
			}
		}()
		time.Sleep(100 * time.Millisecond) // Virtual first retry backoff.
		synctest.Wait()
		wantSent, wantMarkers := 1, 2
		if boundary == "after-publication" {
			wantSent, wantMarkers = 2, 3
		}
		if atMarker != (boundary != "admission") || bytes.Count(out.Bytes(), []byte("bulk-subclient-call.fixture")) != 9 ||
			bytes.Count(out.Bytes(), []byte("bulk-fanout-call.fixture")) != wantMarkers {
			t.Fatalf("retry did not reach %s after its three subclient rejections", boundary)
		}
		write([]byte("{\"cmd\":\"connect\",\"id\":71,\"identifier\":\"replacement\"}\n"))
		select {
		case <-old.stopped:
		default:
			t.Fatal("old lane was not closed while the retry waited")
		}
		if bytes.Contains(out.Bytes(), []byte(`"id":71`)) {
			t.Fatal("replacement connected before the retired worker drained")
		}
		release()
		release = nil
		synctest.Wait()
		begin := bytes.Index(out.Bytes(), []byte(`"event":"bridge_bulk_send_summary"`))
		ack := bytes.Index(out.Bytes(), []byte(`"id":71`))
		if begin < 0 || ack < begin {
			t.Fatal("missing retirement summary before replacement acknowledgment")
		}
		summary := out.Bytes()[begin:ack]
		if !bytes.Contains(summary, []byte(fmt.Sprintf(`"frames_enqueued":2,"frames_sent":%d`, wantSent))) ||
			!bytes.Contains(summary, []byte(fmt.Sprintf(`"send_mode_fanout_frames":%d`, wantSent))) {
			t.Fatalf("want %d settled fanouts at %s: %s", wantSent, boundary, summary)
		}
		if bytes.Count(out.Bytes(), []byte("bulk-fanout-call.fixture")) != wantMarkers {
			t.Fatal("the retired retry published a fanout marker")
		}
	})
}

func TestControlReleaseDoesNotOvertakeMediaEntryPublication(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		makeLane := newFixtureLanes()
		control, media := makeLane("peer"), makeLane("peer-media")
		entered, allow := make(chan struct{}), make(chan struct{})
		var seen []string
		err := media.Start(func(string) error { return nil }, func(src, _ string, _ []byte, _ time.Time) (bool, error) {
			if src == "entered-media.fixture" {
				close(entered)
				<-allow
			}
			seen = append(seen, src)
			return true, nil
		}, nil)
		if err != nil {
			t.Fatal(err)
		}
		done := make(chan error, 2)
		send := func(l stdio.Lane, dst string) {
			wait, err := l.BeginSend(dst, nil)
			if wait != nil && err == nil {
				err = wait()
			}
			done <- err
		}
		go send(media, "hold-media.fixture")
		<-entered
		go send(control, "release-media.fixture")
		synctest.Wait()
		if len(done) != 0 || len(seen) != 0 {
			t.Error("release overtook its entry marker")
		}
		close(allow)
		for range 2 {
			if err := <-done; err != nil {
				t.Error(err)
			}
		}
		if !slices.Equal(seen, []string{"entered-media.fixture", "hold-media.fixture"}) {
			t.Fatal(seen)
		}
	})
}

func TestRejectedSendBehindBlockedLossStillShutsDown(t *testing.T) {
	in, input := io.Pipe()
	stderr, diagnostic := io.Pipe()
	defer stderr.Close()
	defer input.Close()
	var out bytes.Buffer
	var lanes []*countedLane
	done := make(chan error, 1)
	go func() {
		makeLane := newFixtureLanes()
		done <- stdio.Run(in, &out, diagnostic, func(id string) stdio.Lane {
			l := &countedLane{fixtureLane: makeLane(id).(*fixtureLane)}
			lanes = append(lanes, l)
			return l
		})
	}()
	send := func(dest string) []byte {
		h := make([]byte, 16)
		h[1], h[2], h[3] = 2, 1, 1
		binary.LittleEndian.PutUint16(h[6:], uint16(len(dest)))
		return append(h, dest...)
	}
	if _, err := input.Write(append([]byte("{\"cmd\":\"connect\"}\n"), send("disconnect.fixture")...)); err != nil {
		t.Fatal(err)
	}
	var first [1]byte
	if _, err := io.ReadFull(stderr, first[:]); err != nil || first[0] != 'I' {
		t.Fatalf("expected a blocked loss diagnostic, got %q, %v", first, err)
	}
	rejected := send("reject.fixture")
	rejected[3] = 0 // Exercise a rejection on the stdin command loop, not the media worker.
	stream := append(bytes.Repeat(rejected, 8), "{\"cmd\":\"ping\",\"id\":9}\n{\"cmd\":\"shutdown\"}\n"...)
	if _, err := input.Write(stream); err != nil {
		t.Fatal(err)
	}
	input.Close()
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(1500 * time.Millisecond):
		stderr.Close() // Rescue the old implementation only after recording failure.
		<-done
		t.Fatal("rejected SEND prevented shutdown with stderr undrained")
	}
	if !strings.Contains(out.String(), `"type":"pong"`) || !strings.Contains(out.String(), `"reason":"shutdown"`) || len(lanes) != 3 {
		t.Fatalf("unexpected protocol output or lane count: %q, %d", out.String(), len(lanes))
	}
	for _, l := range lanes {
		if l.closes != 1 {
			t.Fatalf("lane closed %d times", l.closes)
		}
	}
}

func TestFatalStdoutExitsChild(t *testing.T) {
	// Use the real fixture entry point and OS stderr; no SDK or network.
	args := os.Args
	if len(args) >= 3 && args[len(args)-2] == "--fixture-fatal-child" {
		if args[len(args)-1] == "blocked" {
			go func() { _, _ = os.Stderr.Write(bytes.Repeat([]byte{'x'}, 2<<20)) }()
		}
		_ = os.Stdout.Close() // Make the first pong fail on every OS.
		main()
		os.Exit(0) // Returning from main on failure would be incorrect.
	}
	for _, mode := range []string{"healthy", "blocked"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			defer cancel()
			cmd := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestFatalStdoutExitsChild$", "--", "--fixture-fatal-child", mode)
			input, err := cmd.StdinPipe()
			if err != nil {
				t.Fatal(err)
			}
			stderr, err := cmd.StderrPipe()
			if err != nil {
				t.Fatal(err)
			}
			if err := cmd.Start(); err != nil {
				t.Fatal(err)
			}
			defer func() {
				cancel()
				if cmd.ProcessState == nil {
					_ = cmd.Wait()
				}
			}()
			if mode == "blocked" {
				var first [1]byte
				if _, err := io.ReadFull(stderr, first[:]); err != nil || first[0] != 'x' {
					t.Fatalf("child did not enter stderr write: %q, %v", first, err)
				}
			}
			if _, err := io.WriteString(input, "{\"cmd\":\"ping\"}\n"); err != nil {
				t.Fatal(err)
			}
			if mode == "healthy" {
				p, err := io.ReadAll(stderr)
				if err != nil || !bytes.HasPrefix(p, []byte("write bridge stdout:")) {
					t.Fatalf("fatal diagnostic: %q, %v", p, err)
				}
			}
			var exit *exec.ExitError
			err = cmd.Wait()
			if ctx.Err() != nil || !errors.As(err, &exit) || exit.ExitCode() != 1 {
				t.Fatalf("want prompt exit 1, got %v (deadline: %v)", err, ctx.Err())
			}
		})
	}
}

func TestInlineDisconnectDoesNotBlockCommands(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		in, input := io.Pipe()
		stderr, diagnostic := io.Pipe()
		defer input.Close()
		defer stderr.Close()
		var out bytes.Buffer
		done := make(chan error, 1)
		go func() {
			done <- stdio.Run(in, &out, diagnostic, newFixtureLanes())
		}()
		const dest = "disconnect.fixture"
		h := make([]byte, 16)
		h[1], h[2], h[3] = 2, 1, 1 // A media SEND invokes the disconnect callback inline.
		binary.LittleEndian.PutUint16(h[6:], uint16(len(dest)))
		send := append(h, dest...)
		stream := append([]byte("{\"cmd\":\"connect\",\"id\":1}\n"), send...)
		if _, err := input.Write(stream); err != nil {
			t.Fatal(err)
		}
		var first [1]byte
		if _, err := io.ReadFull(stderr, first[:]); err != nil || first[0] != 'I' {
			t.Fatalf("loss diagnostic did not start: %q, %v", first, err)
		}
		if _, err := input.Write(append(bytes.Repeat(send, 31), "{\"cmd\":\"ping\",\"id\":2}\n{\"cmd\":\"connect\",\"id\":3}\n"...)); err != nil {
			t.Fatal(err)
		}
		synctest.Wait() // Only one byte drained: the first stderr write is still blocked.
		dec := json.NewDecoder(bytes.NewReader(out.Bytes()))
		for _, want := range []string{"ok", "ready", "pong", "ok", "ready"} {
			var r map[string]any
			err := dec.Decode(&r)
			for err == nil && r["event"] == "screen_share_queue_state" {
				r = nil
				err = dec.Decode(&r)
			}
			if err != nil || (r["event"] != want && r["type"] != want) {
				t.Errorf("while stderr blocked: wanted %s, got %v (%v)", want, r, err)
				break
			}
		}
		input.Close()
		synctest.Wait()
		// A permanently undrained optional log must not keep the child alive on exit.
		select {
		case err := <-done:
			if err != nil {
				t.Fatal(err)
			}
		case <-time.After(time.Second):
			t.Error("shutdown waited for the parent to drain stderr")
			stderr.Close()
			<-done
		}
	})
}
