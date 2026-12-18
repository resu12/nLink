package stdio

import (
	"bytes"
	"encoding/json"
	"io"
	"slices"
	"sync"
	"testing"
	"testing/synctest"
	"time"
)

func TestFixtureTransportHealthCountsSettledFramesAcrossLanes(t *testing.T) {
	testFixtureTransportHealth(t, false)
}

func TestFixtureTransportHealthCountsInjectedReceivesWithoutSending(t *testing.T) {
	testFixtureTransportHealth(t, true)
}

func TestConfiguredSubclients(t *testing.T) {
	for _, tc := range []struct {
		command string
		want    [3]int
	}{
		{`{"numSubClients":null,"NumSubClients":2}`, [3]int{4, 8, 4}},
		{`{"numSubClients":" ","mediaNumSubClients":"12 media"}`, [3]int{4, 12, 4}},
		{`{"numSubClients":"invalid"}`, [3]int{4, 4, 4}},
		{`{"numSubClients":0,"mediaNumSubClients":20}`, [3]int{1, 16, 1}},
		{`{"numSubClients":5,"mediaNumSubClients":3,"bulkNumSubClients":2,"BulkNumSubClients":9}`, [3]int{5, 3, 2}},
	} {
		var fields map[string]json.RawMessage
		requireOK(t, json.Unmarshal([]byte(tc.command), &fields))
		if got := configuredSubclients(fields); got != tc.want {
			t.Errorf("%s: got %v, want %v", tc.command, got, tc.want)
		}
	}
}

func TestFixtureTransportHealthBulkPolicyAcrossSwitchAndReconnect(t *testing.T) {
	t.Setenv("NLINK_NKN_BULK_SEND_MODE", "")
	for _, tc := range []struct{ name, optIn string }{{"enabled", "1"}, {"default", ""}} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", tc.optIn)
			synctest.Test(t, func(t *testing.T) {
				reader, input := io.Pipe()
				var records []record
				out := writeFunc(func(p []byte) (int, error) {
					var r record
					if err := json.Unmarshal(p, &r); err != nil {
						return 0, err // No binary payloads expected.
					}
					records = append(records, r)
					return len(p), nil
				})
				var lanes []*heldSubclients
				done := make(chan error, 1)
				go func() {
					done <- Run(reader, out, bufferSink{io.Discard}, func(id string) Lane {
						l := &heldSubclients{recordingLane: recordingLane{id: id}}
						lanes = append(lanes, l)
						return l
					})
				}()
				defer func() { input.Close(); requireOK(t, <-done) }()
				for i, step := range []struct {
					cmd, mode string
					slots     int
				}{
					{`{"cmd":"connect","identifier":"peer","id":"step"}`, "fanout", 4},
					{`{"cmd":"setBulkSendPolicy","mode":"round_robin","concurrency":6,"id":"step"}`, "round_robin", 6},
					{`{"cmd":"connect","identifier":"peer","id":"step"}`, "fanout", 4},
				} {
					records = nil
					_, err := io.WriteString(input, step.cmd+"\n")
					requireOK(t, err)
					synctest.Wait()
					if !slices.ContainsFunc(records, func(r record) bool { return r["event"] == "ok" && r["id"] == "step" }) {
						t.Fatalf("step %d not acknowledged: %v", i+1, records)
					}
					if i != 1 {
						for _, l := range lanes[len(lanes)-3:] {
							requireOK(t, l.ready(l.id))
						}
					}
					records = nil
					time.Sleep(2 * time.Second)
					synctest.Wait()
					summaries := 0
					for _, r := range records {
						switch r["event"] {
						case "bridge_bulk_send_summary", "bulk_queue_state":
							if i != 1 {
								t.Fatalf("idle connection unexpectedly started the bulk queue: %v", r)
							}
						case "bridge_transport_health_summary":
							summaries++
							if r["bulk_send_mode"] != step.mode || r["bulk_send_concurrency"] != float64(step.slots) ||
								r["sample_window_ms"] != 2000.0 || r["frames_sent_since_last"] != 0.0 ||
								r["total_messages_received_since_last"] != 0.0 || r["total_bytes_received_since_last"] != 0.0 {
								t.Errorf("tick %d: want %s/%d, no traffic; got %v", i+1, step.mode, step.slots, r)
							}
						}
					}
					if (tc.optIn == "1" && summaries != 1) || (tc.optIn == "" && summaries != 0) {
						t.Fatalf("tick %d: %d health summaries", i+1, summaries)
					}
				}
				for _, l := range lanes {
					if len(l.sent) != 0 || len(l.selected) != 0 {
						t.Fatalf("unexpected SDK send on %s", l.id)
					}
				}
			})
		})
	}
}

// Pause the retiring goroutine immediately after its first health unlock. The real
// ticker can now sample, even though reconnect still holds the publication lock.
type pauseAfterHealthUnlock struct {
	sync.Locker
	after func()
}

func (m *pauseAfterHealthUnlock) Unlock() {
	after := m.after
	m.after = nil
	m.Locker.Unlock()
	if after != nil {
		after()
	}
}

func TestFixtureTransportHealthTickAtFirstReconnectUnlock(t *testing.T) {
	t.Setenv("NLINK_NKN_BULK_SEND_MODE", "")
	synctest.Test(t, func(t *testing.T) {
		var lanes []*heldSubclients
		b := newBridge(io.Discard, bufferSink{io.Discard}, func(id string) Lane {
			l := &heldSubclients{recordingLane: recordingLane{id: id}}
			lanes = append(lanes, l)
			return l
		})
		w := newTransportHealthWindow()
		gate := &pauseAfterHealthUnlock{Locker: w.mu}
		w.mu = gate
		b.transportHealth = w
		_, err := b.dispatch([]byte(`{"cmd":"connect","identifier":"peer","numSubClients":2,"bulkNumSubClients":3}`))
		requireOK(t, err)
		defer b.closeSession()
		for _, l := range lanes {
			requireOK(t, l.ready(l.id))
		}
		_, err = b.dispatch([]byte(`{"cmd":"setBulkSendPolicy","mode":"round_robin","concurrency":6}`))
		requireOK(t, err)
		ticks := make(chan record, 1)
		stop := b.startSummaryMonitor(transportHealthInterval, func() record {
			r := w.take()
			ticks <- r // Observe the actual sample before publication can block.
			return r
		})
		defer stop()
		time.Sleep(transportHealthInterval)
		before := <-ticks
		synctest.Wait()

		unlocked, resume := make(chan struct{}), make(chan struct{})
		gate.after = func() { close(unlocked); <-resume }
		done := make(chan error, 1)
		go func() { done <- b.connect(command{Identifier: "replacement"}) }()
		<-unlocked
		time.Sleep(transportHealthInterval)
		during := <-ticks
		close(resume)
		requireOK(t, <-done)

		check := func(r record, ready int, mode string, slots int) {
			t.Helper()
			if r["control_ready"] != ready || r["media_ready"] != ready || r["bulk_ready"] != ready ||
				r["ready_emitted"] != ready || r["bulk_send_mode"] != mode || r["bulk_send_concurrency"] != slots {
				t.Fatalf("want readiness %d and policy %s/%d; got %v", ready, mode, slots, r)
			}
		}
		check(before, 1, "round_robin", 6)
		check(during, 0, "fanout", 4)
		if before["control_subclients"] != 2 || before["media_subclients"] != 2 || before["bulk_subclients"] != 3 ||
			during["control_subclients"] != 4 || during["media_subclients"] != 8 || during["bulk_subclients"] != 4 {
			t.Fatalf("subclients not reset with readiness and policy: before %v, during %v", before, during)
		}
	})
}

type healthConnectStep struct {
	members, id, key string
	readyID          any // Legacy Go ready-event projection, independent of telemetry.
	subclients       [3]float64
	rejected         bool
}

type expectedRPC struct{ rpc, key string }

func TestFixtureTransportHealthInitialRPCRotatesAcrossReconnectWithoutTraffic(t *testing.T) {
	a := expectedRPC{"https://rpc-a.test", "abaaf283"}
	b := expectedRPC{"https://rpc-b.test", "6a213cc8"}
	step := healthConnectStep{`,"seedRpc":" ` + a.rpc + ` ; ` + b.rpc + ` "`, "(none)", "3c6b183d", nil, [3]float64{4, 8, 4}, false}
	checkHealthReconnects(t, []healthConnectStep{step, step, step}, a, b, a)
}

func TestFixtureTransportHealthRPCSelectionSkipsRejectedReconnect(t *testing.T) {
	const pair = `,"seedRpc":"https://rpc-a.test,HTTPS://RPC-A.TEST;https://rpc-b.test"`
	step := healthConnectStep{pair, "(none)", "3c6b183d", nil, [3]float64{4, 8, 4}, false}
	rejected := step
	rejected.members += `,"bulkSendConcurrency":{"toString":null}`
	rejected.rejected = true
	a := expectedRPC{"https://rpc-a.test", "abaaf283"}
	b := expectedRPC{"https://rpc-b.test", "6a213cc8"}
	checkHealthReconnects(t, []healthConnectStep{step, rejected, step}, a, a, b)
}

func TestFixtureTransportHealthSubclientsAcrossReconnect(t *testing.T) {
	checkHealthReconnects(t, []healthConnectStep{
		{"", "(none)", "3c6b183d", nil, [3]float64{4, 8, 4}, false},
		{`,"numSubClients":2,"bulkNumSubClients":3`, "(none)", "3c6b183d", nil, [3]float64{2, 2, 3}, false},
		{"", "(none)", "3c6b183d", nil, [3]float64{4, 8, 4}, false},
	})
}

func TestFixtureTransportHealthRejectedReconnectReportsAttemptedIdentity(t *testing.T) {
	checkHealthReconnects(t, []healthConnectStep{
		{`,"connectId":"attempt-A","numSubClients":2`, "attempt-A", "fc3a54c3", "attempt-A", [3]float64{2, 2, 2}, false},
		{`,"connectId":"attempt-B","bulkSendConcurrency":{"toString":null}`, "attempt-B", "7c4d25c3", nil, [3]float64{4, 8, 4}, true},
	})
}

func TestFixtureTransportHealthConnectIdentityAcrossReconnect(t *testing.T) {
	defaults := [3]float64{4, 8, 4}
	checkHealthReconnects(t, []healthConnectStep{
		{`,"connectId":" attempt-A "`, " attempt-A ", "fc3a54c3", " attempt-A ", defaults, false},
		{`,"connectId":"attempt-B"`, "attempt-B", "7c4d25c3", "attempt-B", defaults, false},
		{"", "(none)", "3c6b183d", nil, defaults, false},
		{`,"connectId":"attempt-A","ConnectID":"attempt-B"`, "attempt-A", "fc3a54c3", "attempt-B", defaults, false},
		{`,"ConnectID":"attempt-B"`, "(none)", "3c6b183d", "attempt-B", defaults, false},
	})
}

func checkHealthReconnects(t *testing.T, steps []healthConnectStep, wantRPC ...expectedRPC) {
	t.Helper()
	if len(wantRPC) != 0 && len(wantRPC) != len(steps) {
		t.Fatal("expected one RPC per reconnect step")
	}
	for _, tc := range []struct{ name, optIn string }{{"enabled", "1"}, {"default", ""}} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", tc.optIn)
			synctest.Test(t, func(t *testing.T) {
				reader, input := io.Pipe()
				var out bytes.Buffer
				var lanes []*recordingLane
				done := make(chan error, 1)
				go func() {
					done <- Run(reader, &out, bufferSink{io.Discard}, func(id string) Lane {
						l := &recordingLane{id: id}
						lanes = append(lanes, l)
						return l
					})
				}()
				defer func() { input.Close(); requireOK(t, <-done) }()
				for i, want := range steps {
					prior := len(lanes)
					wantReady := 1
					if want.rejected {
						wantReady = 0
					}
					// A map encoder would sort the lookalike before the exact key and miss the overwrite.
					_, err := io.WriteString(input, `{"cmd":"connect","identifier":"peer","id":"request"`+want.members+"}\n")
					requireOK(t, err)
					synctest.Wait()
					if len(lanes)-prior != 3*wantReady {
						t.Fatalf("connect %d: got %d new lanes", i+1, len(lanes)-prior)
					}
					for _, l := range lanes[prior:] {
						requireOK(t, l.ready(l.id))
					}
					time.Sleep(2 * time.Second)
					synctest.Wait()
					var summaries, ready, rejected int
					for dec := json.NewDecoder(&out); ; {
						var r record
						err := dec.Decode(&r)
						if err == io.EOF {
							break
						}
						requireOK(t, err) // A binary payload is not a JSON protocol record.
						switch r["event"] {
						case "ready":
							ready++
							if got := r["connectId"]; got != want.readyID {
								t.Errorf("tick %d: ready connectId = %v, want %v", i+1, got, want.readyID)
							}
						case "error":
							if !want.rejected || r["cmd"] != "connect" || r["id"] != "request" {
								t.Fatalf("unexpected error: %v", r)
							}
							rejected++
						case "disconnected", "bridge_bulk_send_summary", "bulk_queue_state":
							t.Fatalf("unexpected protocol record: %v", r)
						case "bridge_transport_health_summary":
							summaries++
							if tc.optIn == "1" && len(wantRPC) != 0 {
								expected := wantRPC[i]
								if r["selected_rpc"] != expected.rpc || r["selected_rpc_key"] != expected.key || r["selected_rpc_stage"] != "initial" {
									t.Errorf("tick %d: got RPC %v / %v / %v, want %s / %s / initial", i+1, r["selected_rpc"], r["selected_rpc_key"], r["selected_rpc_stage"], expected.rpc, expected.key)
								}
							}
							if r["ready_emitted"] != float64(wantReady) {
								t.Errorf("tick %d: ready_emitted = %v, want %d", i+1, r["ready_emitted"], wantReady)
							}
							if r["connect_id"] != want.id || r["connect_key"] != want.key {
								t.Errorf("tick %d: got identity %v / %v, want %q / %s", i+1, r["connect_id"], r["connect_key"], want.id, want.key)
							}
							for j, lane := range channels {
								if r[lane+"_subclients"] != want.subclients[j] {
									t.Errorf("tick %d: want %s subclients %v, got %v", i+1, lane, want.subclients[j], r[lane+"_subclients"])
								}
							}
							if r["bulk_send_concurrency"] != 4.0 || r["sample_window_ms"] != 2000.0 || r["frames_sent_since_last"] != 0.0 ||
								r["total_messages_received_since_last"] != 0.0 || r["total_bytes_received_since_last"] != 0.0 {
								t.Errorf("unexpected concurrency, window or traffic: %v", r)
							}
						}
					}
					if ready != wantReady || ready+rejected != 1 || (tc.optIn == "" && summaries != 0) || (tc.optIn == "1" && summaries != 1) {
						t.Fatalf("tick %d: got %d ready, %d rejected and %d health summaries", i+1, ready, rejected, summaries)
					}
				}
				for _, l := range lanes {
					if len(l.sent) != 0 {
						t.Fatalf("unexpected SDK send on %s", l.id)
					}
				}
			})
		})
	}
}

type sdkErrorTestLane struct {
	recordingLane
	connectFailed, wsError func()
}

func (l *sdkErrorTestLane) SetSDKErrorHandlers(connectFailed, wsError func()) {
	l.connectFailed, l.wsError = connectFailed, wsError
}

func TestFixtureSDKErrorCallbacksIgnoreRetiredLanes(t *testing.T) {
	var lanes []*sdkErrorTestLane
	b := newBridge(io.Discard, bufferSink{io.Discard}, func(string) Lane {
		l := &sdkErrorTestLane{}
		lanes = append(lanes, l)
		return l
	})
	b.transportHealth = newTransportHealthWindow()
	defer b.closeSession()
	requireOK(t, b.connect(command{Identifier: "peer"}))
	old := lanes[0]
	old.connectFailed() // Already counted in this process-wide window.
	old.onClose = old.wsError
	requireOK(t, b.connect(command{Identifier: "peer"})) // Same ID, different owner.
	old.connectFailed()
	old.wsError()
	lanes[3].wsError() // The new owner can report an error even before ready.
	w := b.transportHealth.take()
	if w["connect_failed_count_since_last"] != int64(1) || w["ws_error_count_since_last"] != int64(1) {
		t.Fatalf("unexpected counts across replacement: %v", w)
	}
}

func testFixtureTransportHealth(t *testing.T, receiveOnly bool) {
	t.Helper()
	for _, mode := range []string{"1", ""} {
		name := "enabled"
		if mode == "" {
			name = "default"
		}
		t.Run(name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", mode)
			synctest.Test(t, func(t *testing.T) {
				reader, input := io.Pipe()
				var control, bulk recordingLane
				var media rejectingMediaLane
				var diag bytes.Buffer
				var windows []record
				var published [3]int
				out := writeFunc(func(p []byte) (int, error) {
					if p[0] == 0 {
						published[p[3]]++
					} else if bytes.Contains(p, []byte(`"event":"bridge_transport_health_summary"`)) {
						var w record
						if err := json.Unmarshal(p, &w); err != nil {
							return 0, err
						}
						windows = append(windows, w)
					}
					return len(p), nil
				})
				done := make(chan error, 1)
				go func() {
					done <- Run(reader, out, bufferSink{&diag}, func(id string) Lane {
						switch id {
						case "peer-media":
							return &media
						case "peer-bulk":
							return &bulk
						default:
							return &control
						}
					})
				}()
				defer func() { input.Close(); requireOK(t, <-done) }()
				_, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n")
				requireOK(t, err)
				send := func(channel byte, dst string, value byte) {
					frame := sendFrameTo(dst, []byte{value})
					frame[3] = channel
					_, err := input.Write(frame)
					requireOK(t, err)
					synctest.Wait()
				}
				wantSent := 3
				wantReceived := [4][2]int{{}, {1, 1}, {}, {1, 1}} // Only the successful media fake echoes this send.
				if receiveOnly {
					synctest.Wait() // All three Start callbacks are installed.
					lanes := []*recordingLane{&control, &media.recordingLane, &bulk}
					for i, payloads := range [][][]byte{{{0, 255}}, {{1}, {2, 3}}, {{4}, {5}, {6, 7, 8}}} {
						for _, p := range payloads {
							requireOK(t, lanes[i].message("health-receive.fixture", "", p))
						}
					}
					wantSent = 0
					wantReceived = [4][2]int{{1, 2}, {2, 3}, {3, 5}, {6, 10}}
				} else {
					send(0, "loopback.fixture", 0)
					send(1, "loopback.fixture", 1)
					send(2, "loopback.fixture", 2)
					send(1, "reject", 99)
				}
				time.Sleep(1999 * time.Millisecond)
				synctest.Wait()
				if len(windows) != 0 {
					t.Fatal("transport health emitted before its first two-second tick")
				}
				for i, expected := range []int{wantSent, 0} {
					delay := 2 * time.Second
					if i == 0 {
						delay = time.Millisecond
					}
					time.Sleep(delay) // Virtual time only: no IPC or SDK sends.
					synctest.Wait()
					if mode == "" {
						if len(windows) != 0 {
							t.Fatalf("default fixture published partial health: %v", windows)
						}
						continue
					}
					if len(windows) != i+1 || windows[i]["sample_window_ms"] != float64(2000) ||
						windows[i]["frames_sent_since_last"] != float64(expected) || len(windows[i]) != 34 {
						t.Fatalf("window %d: want 2000 ms, %d successful sends, receive counts, ages and readiness; got %v", i+1, expected, windows)
					}
					for j, lane := range []string{"control", "media", "bulk", "total"} {
						want := wantReceived[j]
						if j < 3 {
							age := -1
							if want[0] != 0 { // All callbacks in this fixture arrive at time zero.
								age = (i + 1) * 2000
							}
							if got := windows[i][lane+"_last_received_age_ms"]; got != float64(age) {
								t.Fatalf("window %d: %s age %v, want %d", i+1, lane, got, age)
							}
						}
						if i == 1 {
							want = [2]int{}
						}
						w := windows[i]
						if w[lane+"_messages_received_since_last"] != float64(want[0]) || w[lane+"_bytes_received_since_last"] != float64(want[1]) {
							t.Fatalf("window %d, %s: want %d messages / %d bytes; got %v", i+1, lane, want[0], want[1], w)
						}
					}
				}
				if receiveOnly {
					if published != [3]int{1, 2, 3} || len(control.sent)+len(media.sent)+len(bulk.sent) != 0 || diag.Len() != 0 {
						t.Fatalf("receive-only: published %v, SDK sends %v/%v/%v; stderr %q", published, control.sent, media.sent, bulk.sent, &diag)
					}
					return
				}
				if !slices.EqualFunc(control.sent, [][]byte{{0}}, bytes.Equal) ||
					!slices.EqualFunc(media.sent, [][]byte{{1}, {99}}, bytes.Equal) ||
					!slices.EqualFunc(bulk.sent, [][]byte{{2}}, bytes.Equal) ||
					diag.String() != "ScreenShare queue send failed: send rejected.\n" {
					t.Fatalf("SDK calls control/media/bulk %v/%v/%v; stderr %q", control.sent, media.sent, bulk.sent, &diag)
				}
			})
		})
	}
}

func TestFixtureTransportHealthReceiveAgesUseArrivalAndSurviveIdle(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var lanes []*recordingLane
		var windows []record
		var published [3]int
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if p[0] == 0 {
				published[p[3]]++
			} else if bytes.Contains(p, []byte(`"event":"bridge_transport_health_summary"`)) {
				var w record
				if err := json.Unmarshal(p, &w); err != nil {
					return 0, err
				}
				windows = append(windows, w)
			}
			return len(p), nil
		}), bufferSink{io.Discard}, func(id string) Lane {
			l := &recordingLane{id: id}
			lanes = append(lanes, l)
			return l
		})
		b.transportHealth = newTransportHealthWindow()
		stop := b.startSummaryMonitor(transportHealthInterval, b.transportHealth.take)
		defer stop()
		requireOK(t, b.connect(command{Identifier: "peer"}))
		defer b.closeSession()
		advance := func(ms int) { time.Sleep(time.Duration(ms) * time.Millisecond); synctest.Wait() }
		receive := func(lane int) error { return lanes[lane].message("health-age.fixture", "", []byte{1}) }
		check := func(window int, ages [3]int, counts [4]int) {
			t.Helper()
			if len(windows) != window {
				t.Fatalf("want %d windows, got %v", window, windows)
			}
			w := windows[window-1]
			if w["sample_window_ms"] != float64(2000) || w["frames_sent_since_last"] != float64(0) {
				t.Fatalf("unexpected window or sent count: %v", w)
			}
			for i, lane := range []string{"control", "media", "bulk", "total"} {
				if i < 3 && w[lane+"_last_received_age_ms"] != float64(ages[i]) {
					t.Errorf("window %d: %s age %v, want %d", window, lane, w[lane+"_last_received_age_ms"], ages[i])
				}
				if w[lane+"_messages_received_since_last"] != float64(counts[i]) || w[lane+"_bytes_received_since_last"] != float64(counts[i]) {
					t.Errorf("window %d: want %d one-byte %s receives, got %v", window, counts[i], lane, w)
				}
			}
		}
		advance(500)
		b.lockPublication()
		done := make(chan error, 1)
		go func() { done <- receive(0) }()
		synctest.Wait() // Control arrived at 500 ms but cannot publish until 750 ms.
		advance(250)
		premature := published[0] != 0
		b.unlockPublication()
		requireOK(t, <-done)
		if premature {
			t.Fatal("callback bypassed the held publication gate")
		}
		advance(750)
		requireOK(t, receive(1))
		advance(500)
		check(1, [3]int{1500, 500, -1}, [4]int{1, 1, 0, 2})
		advance(500)
		requireOK(t, receive(2))
		advance(500)
		requireOK(t, receive(0))
		advance(1000)
		check(2, [3]int{1000, 2500, 1500}, [4]int{1, 0, 1, 2})
		requireOK(t, b.connect(command{Identifier: "replacement"}))
		requireOK(t, receive(0)) // Retired callback: no frame, count, or fresh timestamp.
		advance(2000)
		check(3, [3]int{3000, 4500, 3500}, [4]int{})
		if published != [3]int{2, 1, 1} {
			t.Fatalf("published frames: %v", published)
		}
		for _, l := range lanes {
			if len(l.sent) != 0 {
				t.Fatalf("unexpected SDK send on %s", l.id)
			}
		}
	})
}

func TestFixtureTransportHealthReadinessAgeStartsWithLastLaneWithoutTraffic(t *testing.T) {
	for _, tc := range []struct{ name, optIn string }{{"enabled", "1"}, {"default", ""}} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", tc.optIn)
			synctest.Test(t, func(t *testing.T) {
				reader, input := io.Pipe()
				var lanes []*recordingLane
				var windows []record
				ready := 0
				out := writeFunc(func(p []byte) (int, error) {
					if p[0] == 0 {
						t.Error("unexpected inbound payload")
					} else {
						var r record
						if err := json.Unmarshal(p, &r); err != nil {
							return 0, err
						}
						switch r["event"] {
						case "ready":
							ready++
						case "bridge_transport_health_summary":
							windows = append(windows, r)
						}
					}
					return len(p), nil
				})
				done := make(chan error, 1)
				go func() {
					done <- Run(reader, out, bufferSink{io.Discard}, func(id string) Lane {
						l := &recordingLane{id: id}
						lanes = append(lanes, l)
						return l
					})
				}()
				defer func() { input.Close(); requireOK(t, <-done) }()
				_, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n")
				requireOK(t, err)
				synctest.Wait()
				requireOK(t, lanes[0].ready("control"))
				requireOK(t, lanes[1].ready("media"))
				for i, wantAge := range []int{-1, 1500, 3500} {
					if i == 1 {
						time.Sleep(500 * time.Millisecond)
						requireOK(t, lanes[2].ready("bulk"))
						time.Sleep(1500 * time.Millisecond)
					} else {
						time.Sleep(2 * time.Second)
					}
					synctest.Wait()
					wantReady := 1
					if i == 0 {
						wantReady = 0
					}
					if ready != wantReady {
						t.Fatalf("tick %d: got %d ready events, want %d", i+1, ready, wantReady)
					}
					if tc.optIn == "" {
						if len(windows) != 0 {
							t.Fatal("default fixture emitted a health summary")
						}
						continue
					}
					if len(windows) != i+1 {
						t.Fatalf("tick %d: got %d summaries", i+1, len(windows))
					}
					for field, want := range map[string]int{"control_ready": 1, "media_ready": 1, "bulk_ready": wantReady,
						"ready_emitted": wantReady, "client_ready_age_ms": wantAge, "sample_window_ms": 2000,
						"frames_sent_since_last": 0, "total_messages_received_since_last": 0, "total_bytes_received_since_last": 0} {
						if got := windows[i][field]; got != float64(want) {
							t.Errorf("tick %d: %s = %v, want %d", i+1, field, got, want)
						}
					}
				}
				for _, l := range lanes {
					if len(l.sent) != 0 {
						t.Fatalf("unexpected SDK send on %s", l.id)
					}
				}
			})
		})
	}
}

func TestFixtureTransportHealthOnlyControlLossCountsAndReasonSurvivesIdle(t *testing.T) {
	for _, tc := range []struct{ name, optIn string }{{"enabled", "1"}, {"default", ""}} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", tc.optIn)
			synctest.Test(t, func(t *testing.T) {
				reader, input := io.Pipe()
				var out, diag bytes.Buffer
				var lanes []*recordingLane
				done := make(chan error, 1)
				go func() {
					done <- Run(reader, &out, bufferSink{&diag}, func(id string) Lane {
						l := &recordingLane{id: id}
						lanes = append(lanes, l)
						return l
					})
				}()
				defer func() { input.Close(); requireOK(t, <-done) }()
				_, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n")
				requireOK(t, err)
				synctest.Wait()
				for _, l := range lanes {
					requireOK(t, l.ready(l.id))
				}
				var reasons []any
				for i, want := range []struct {
					count, control, events int
					reason                 string
				}{{0, 1, 0, "(none)"}, {1, 0, 1, "Closed"}, {0, 0, 1, "Closed"}} {
					time.Sleep(time.Second)
					switch i {
					case 0:
						requireOK(t, lanes[1].disconnected(false))
					case 1:
						requireOK(t, lanes[0].disconnected(true))
					}
					time.Sleep(time.Second)
					synctest.Wait()
					var summaries []record
					for dec := json.NewDecoder(&out); ; {
						var r record
						err := dec.Decode(&r)
						if err == io.EOF {
							break
						}
						requireOK(t, err) // No binary payload may be published.
						switch r["event"] {
						case "disconnected":
							reasons = append(reasons, r["reason"])
						case "bridge_transport_health_summary":
							summaries = append(summaries, r)
						}
					}
					if len(reasons) != want.events || (want.events != 0 && reasons[0] != "Closed") {
						t.Fatalf("tick %d: unexpected disconnect events %v", i+1, reasons)
					}
					if tc.optIn == "" {
						if len(summaries) != 0 {
							t.Fatal("default fixture emitted a health summary")
						}
						continue
					}
					if len(summaries) != 1 {
						t.Fatalf("tick %d: got %d summaries", i+1, len(summaries))
					}
					fields := record{"disconnect_count_since_last": float64(want.count), "latest_disconnect_reason": want.reason,
						"control_ready": float64(want.control), "media_ready": 0.0, "bulk_ready": 1.0, "sample_window_ms": 2000.0,
						"frames_sent_since_last": 0.0, "total_messages_received_since_last": 0.0, "total_bytes_received_since_last": 0.0}
					for field, value := range fields {
						if got := summaries[0][field]; got != value {
							t.Errorf("tick %d: %s = %v, want %v", i+1, field, got, value)
						}
					}
				}
				for _, l := range lanes {
					if len(l.sent) != 0 {
						t.Fatalf("unexpected SDK send on %s", l.id)
					}
				}
				if got := diag.String(); got != "Ignoring media disconnect while control channel remains authoritative (Disconnected)\n" {
					t.Fatalf("unexpected lane diagnostics: %q", got)
				}
			})
		})
	}
}
