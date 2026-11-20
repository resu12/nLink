package stdio

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"os"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"
)

// Unlike a held completion, "blocked" cannot return even its wait function until Close.
type closeOnlyControlLane struct {
	recordingLane
	headDone, entered, stopped chan struct{}
	publishing                 bool
}

func TestControlSendTimeoutAdvancesFollowerOnce(t *testing.T) {
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "1000")
	synctest.Test(t, func(t *testing.T) {
		var out, diag, want bytes.Buffer
		lane := &gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}
		release := sync.OnceFunc(func() { close(lane.stopped) })
		lane.onClose = release
		b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
			if id == "control" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "control"}))
		defer b.closeSession()
		defer release()
		out.Reset()
		s := b.current
		send := func(dst string, data []byte) error {
			frame := sendFrameTo(dst, data)
			frame[3] = 0 // binary control lane
			return b.readSend(bufio.NewReader(bytes.NewReader(frame)))
		}
		requireOK(t, send("hold", []byte{1}))
		<-lane.entered
		requireOK(t, send("follower", []byte{2}))
		synctest.Wait()
		time.Sleep(999 * time.Millisecond)
		synctest.Wait()
		if !slices.Equal(lane.destinations, []string{"hold"}) || diag.Len() != 0 || out.Len() != 0 {
			t.Fatalf("at 999 ms: SDK entries %v, diagnostics %q, output %q", lane.destinations, &diag, &out)
		}
		time.Sleep(time.Millisecond)
		synctest.Wait()
		const timeout = "Control queue send failed: send_timeout_after_1000ms\n"
		entries := []string{"hold", "follower"}
		requireOK(t, writeMessage(&want, 0, "follower", "", []byte{2}, 0))
		if !slices.Equal(lane.destinations, entries) || diag.String() != timeout || !bytes.Equal(out.Bytes(), want.Bytes()) {
			t.Fatalf("at 1000 ms: SDK entries %v, diagnostics %q, output %q", lane.destinations, &diag, &out)
		}
		release()
		synctest.Wait()
		time.Sleep(2 * time.Second)
		synctest.Wait()
		requireOK(t, writeMessage(&want, 0, "hold", "", []byte{1}, 0))
		if !slices.Equal(lane.destinations, entries) || diag.String() != timeout || !bytes.Equal(out.Bytes(), want.Bytes()) || lane.closed != 0 || b.current != s {
			t.Fatalf("after late settlement: SDK entries %v, closes %d, diagnostics %q, output %q", lane.destinations, lane.closed, &diag, &out)
		}
	})
}

func TestControlSendDeadlineWithBothSignalsReady(t *testing.T) {
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "1000")
	for _, tc := range []struct {
		name     string
		settleAt time.Duration
		wantDiag string
	}{
		{"before", 999 * time.Millisecond, ""},
		{"at", time.Second, "Control queue send failed: send_timeout_after_1000ms\n"},
		{"after", 1001 * time.Millisecond, "Control queue send failed: send_timeout_after_1000ms\n"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var out, diag, want bytes.Buffer
				lane := &gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}
				release := sync.OnceFunc(func() { close(lane.stopped) })
				lane.onClose = release
				b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
					if id == "control" {
						return lane
					}
					return &recordingLane{}
				})
				requireOK(t, b.connect(command{Identifier: "control"}))
				defer b.closeSession()
				defer release()
				out.Reset()
				s := b.current
				q := &s.control
				q.active, q.admission = true, make(chan struct{}, 1)
				// Use the worker's ordinary head handoff, but leave it unbuffered.
				// It blocks after arming the timer and before deciding which signal won.
				head := make(chan error)
				q.worker.Add(1)
				go b.drainControl(s, controlSend{destination: "hold", payload: []byte{1}}, time.Now().UnixMilli(), head)
				decide := sync.OnceFunc(func() { requireOK(t, <-head) })
				defer decide()
				<-lane.entered
				requireOK(t, b.enqueueControl(s, "follower", []byte{2}))
				synctest.Wait()
				time.Sleep(tc.settleAt)
				release()
				synctest.Wait() // The SDK result has been published while the decision is gated.
				time.Sleep(1002*time.Millisecond - tc.settleAt)
				synctest.Wait() // The timer is due in every case.
				requireOK(t, writeMessage(&want, 0, "hold", "", []byte{1}, 0))
				if q.completing.Load() != 0 || !slices.Equal(lane.destinations, []string{"hold"}) || diag.Len() != 0 || !bytes.Equal(out.Bytes(), want.Bytes()) {
					t.Fatalf("before decision: outstanding %d, SDK entries %v, diagnostics %q, output %q", q.completing.Load(), lane.destinations, &diag, &out)
				}
				decide()
				synctest.Wait()
				requireOK(t, writeMessage(&want, 0, "follower", "", []byte{2}, 0))
				if diag.String() != tc.wantDiag || !slices.Equal(lane.destinations, []string{"hold", "follower"}) || !bytes.Equal(out.Bytes(), want.Bytes()) || lane.closed != 0 || b.current != s {
					t.Fatalf("after decision: SDK entries %v, diagnostics %q (want %q), output %q, closes %d", lane.destinations, &diag, tc.wantDiag, &out, lane.closed)
				}
			})
		})
	}
}

func TestControlSendTimeoutSetting(t *testing.T) {
	for raw, ms := range map[string]int{"": 1000, "999": 1000, "1250.9": 1250, " 2e3 ": 2000,
		"0x800": 2048, "40000": 30000, "invalid": 5000, "Infinity": 5000, "1_500": 5000} {
		t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", raw)
		if got := controlSendTimeout(); got != time.Duration(ms)*time.Millisecond {
			t.Errorf("setting %q: got %s, want %d ms", raw, got, ms)
		}
	}
}

func TestControlSummaryPayloadRateAndTimeout(t *testing.T) {
	const key = "NLINK_NKN_CONTROL_SEND_TIMEOUT_MS"
	for _, tc := range []struct {
		name, override string
		timeoutMs      int
	}{{"default", "", 5000}, {"override", "1000", 1000}} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv(key, tc.override)
			if tc.override == "" {
				requireOK(t, os.Unsetenv(key)) // An empty setting is not the default.
			}
			synctest.Test(t, func(t *testing.T) {
				var out, diag bytes.Buffer
				lane := &recordingLane{}
				b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
					if id == "control" {
						return lane
					}
					return &recordingLane{}
				})
				requireOK(t, b.connect(command{Identifier: "control"}))
				defer b.closeSession()
				out.Reset()
				stop := b.startControlSummaryMonitor()
				defer stop()
				payload := []byte{7, 11, 13, 17, 19}
				frame := sendFrameTo("loopback.fixture", payload)
				frame[3] = 0 // binary control lane
				requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(frame))))
				synctest.Wait()
				for _, want := range []struct{ frames, bytes, rate int }{{1, 5, 3}, {0, 0, 0}} {
					time.Sleep(2 * time.Second)
					synctest.Wait()
					var w record
					requireOK(t, json.Unmarshal(out.Bytes(), &w))
					out.Reset()
					if w["event"] != "bridge_control_send_summary" || w["sample_window_ms"] != float64(2000) ||
						w["frames_sent"] != float64(want.frames) || w["payload_bytes_sent"] != float64(want.bytes) || w["send_failures"] != float64(0) {
						t.Fatalf("unexpected control window: %v", w)
					}
					if w["payload_bytes_per_second"] != float64(want.rate) || w["send_timeout_ms"] != float64(tc.timeoutMs) {
						t.Errorf("rate/timeout = %v/%v, want %d/%d", w["payload_bytes_per_second"], w["send_timeout_ms"], want.rate, tc.timeoutMs)
					}
					for name := range w {
						if strings.HasPrefix(name, "transient_not_ready_") {
							t.Errorf("unexpected control field %s", name)
						}
					}
				}
				if !slices.Equal(lane.destinations, []string{"loopback.fixture"}) || len(lane.sent) != 1 || !bytes.Equal(lane.sent[0], payload) || diag.Len() != 0 {
					t.Fatalf("SDK calls %v, payloads %v, diagnostics %q", lane.destinations, lane.sent, &diag)
				}
			})
		})
	}
}

func TestControlSendSummaryCountsOnlyFIFOOutcomes(t *testing.T) {
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "1000")
	synctest.Test(t, func(t *testing.T) {
		reader, input := io.Pipe()
		lane := &gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}
		release := sync.OnceFunc(func() { close(lane.stopped) })
		lane.onClose = release
		var summaries []record
		var diag bytes.Buffer
		out := writeFunc(func(p []byte) (int, error) {
			if p[0] == '{' {
				var r record
				if err := json.Unmarshal(p, &r); err != nil {
					return 0, err
				}
				if r["event"] == "bridge_control_send_summary" {
					summaries = append(summaries, r)
				}
			}
			return len(p), nil
		})
		done := make(chan error, 1)
		go func() {
			done <- Run(reader, out, bufferSink{&diag}, func(id string) Lane {
				if id == "old" {
					return lane
				}
				return &recordingLane{}
			})
		}()
		defer func() { release(); input.Close(); requireOK(t, <-done) }()
		write := func(p []byte) { _, err := input.Write(p); requireOK(t, err); synctest.Wait() }
		send := func(dst string, payload []byte) {
			frame := sendFrameTo(dst, payload)
			frame[3] = 0
			write(frame)
		}
		tick := func(d time.Duration) { time.Sleep(d); synctest.Wait() }
		check := func(count, frames, payloadBytes, failures int) {
			t.Helper()
			if len(summaries) != count {
				t.Fatalf("want %d control summaries, got %v", count, summaries)
			}
			r := summaries[count-1]
			if r["sample_window_ms"] != float64(2000) || r["frames_sent"] != float64(frames) ||
				r["payload_bytes_sent"] != float64(payloadBytes) || r["send_failures"] != float64(failures) ||
				r["queue_depth"] != float64(0) || r["queued_bytes"] != float64(0) || r["in_flight"] != float64(0) || r["oldest_queued_age_ms"] != float64(0) {
				t.Fatalf("want frames/bytes/failures %d/%d/%d for 2000 ms, got %v", frames, payloadBytes, failures, r)
			}
		}
		write([]byte("{\"cmd\":\"connect\",\"identifier\":\"old\"}\n"))
		send("hold", []byte{0, 13, 255})
		send("follower", []byte{10, 128})
		tick(time.Second)
		if !slices.Equal(lane.destinations, []string{"hold", "follower"}) || diag.String() != "Control queue send failed: send_timeout_after_1000ms\n" {
			t.Fatalf("unexpected FIFO outcome: SDK calls %v, diagnostics %q", lane.destinations, &diag)
		}
		tick(999 * time.Millisecond)
		if len(summaries) != 0 {
			t.Fatalf("early control summary: %v", summaries)
		}
		tick(time.Millisecond)
		check(1, 1, 2, 1)
		checkControlSendDuration(t, summaries[0], 500, 1000) // One 1000 ms timeout and one immediate follower.
		release()                                            // The original SDK wait now settles in the otherwise idle window.
		synctest.Wait()
		tick(1999 * time.Millisecond)
		check(1, 1, 2, 1)
		tick(time.Millisecond)
		check(2, 0, 0, 0)
		checkControlSendDuration(t, summaries[1], -1, -1)
		if lane.closed != 0 || !slices.Equal(lane.destinations, []string{"hold", "follower"}) {
			t.Fatalf("late release closed the lane or retried a send: closes=%d calls=%v", lane.closed, lane.destinations)
		}
		// Reconnect between ticks must neither emit a retirement summary nor
		// erase the successful control send from the current process window.
		tick(time.Second)
		send("before-reconnect", []byte{9})
		write([]byte("{\"cmd\":\"connect\",\"identifier\":\"new\"}\n"))
		check(2, 0, 0, 0)
		tick(time.Second)
		check(3, 1, 1, 0)
		checkControlSendDuration(t, summaries[2], 0, 0)
	})
}

func TestControlSummarySeparatesWaitingBytesFromInFlightSend(t *testing.T) {
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "5000")
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		lane := &gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}
		release := sync.OnceFunc(func() { close(lane.stopped) })
		lane.onClose = release
		b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
			if id == "control" {
				return lane
			}
			return &recordingLane{}
		})
		stop := b.startControlSummaryMonitor()
		defer stop()
		defer b.closeSession()
		defer release()
		requireOK(t, b.connect(command{Cmd: "connect", Identifier: "control"}))
		out.Reset()
		send := func(dst string, p []byte) {
			frame := sendFrameTo(dst, p)
			frame[3] = 0
			requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(frame))))
		}
		checkTick := func(depth, queuedBytes, inFlight, sent int) {
			t.Helper()
			time.Sleep(2 * time.Second)
			synctest.Wait()
			var r record
			requireOK(t, json.Unmarshal(out.Bytes(), &r))
			if r["event"] != "bridge_control_send_summary" || r["sample_window_ms"] != float64(2000) ||
				r["queue_depth"] != float64(depth) || r["queued_bytes"] != float64(queuedBytes) ||
				r["in_flight"] != float64(inFlight) || r["frames_sent"] != float64(sent) ||
				r["send_failures"] != float64(0) || r["queue_clears"] != float64(0) {
				t.Fatalf("want queue %d/%d/%d and %d sent, got %v", depth, queuedBytes, inFlight, sent, r)
			}
			out.Reset()
		}
		names := []string{"hold", "first", "second"}
		payloads := [][]byte{{1, 2, 3, 4}, {5, 6}, {7, 8, 9}}
		send(names[0], payloads[0])
		<-lane.entered
		checkTick(0, 0, 1, 0)
		send(names[1], payloads[1])
		send(names[2], payloads[2])
		checkTick(2, 5, 1, 0)
		if !slices.Equal(lane.destinations, names[:1]) {
			t.Fatalf("early SDK entries: %v", lane.destinations)
		}
		release() // At 4 s, before the 5 s deadline.
		synctest.Wait()
		var echoes bytes.Buffer
		for i, name := range names {
			requireOK(t, writeMessage(&echoes, 0, name, "", payloads[i], 0))
		}
		if !bytes.Equal(out.Bytes(), echoes.Bytes()) {
			t.Fatal("wrong order, count or payload in control echoes")
		}
		out.Reset()
		checkTick(0, 0, 0, 3)
		if !slices.Equal(lane.destinations, names) || !slices.EqualFunc(lane.sent, payloads, bytes.Equal) || diag.Len() != 0 {
			t.Fatalf("SDK entries %v payloads %v diagnostics %q", lane.destinations, lane.sent, &diag)
		}
	})
}

func TestControlFollowerIngressAndQueueWaitShareEnqueueTimestamp(t *testing.T) {
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "5000")
	synctest.Test(t, func(t *testing.T) {
		lane := &gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}
		release := sync.OnceFunc(func() { close(lane.stopped) })
		lane.onClose = release
		b := newBridge(io.Discard, bufferSink{io.Discard}, func(id string) Lane {
			if id == "control" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "control"}))
		defer b.closeSession()
		defer release()
		send := func(dst string, p byte) {
			frame := sendFrameTo(dst, []byte{p})
			frame[3] = 0
			requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(frame))))
		}
		send("hold", 1)
		<-lane.entered
		b.controlWindow.take() // Exclude the head's ingress and dequeue samples.

		var clockReads int
		b.controlWindow.ingressNow = func() time.Time {
			stamp := time.Now()
			clockReads++
			switch clockReads {
			case 1:
				time.Sleep(30 * time.Millisecond) // Between frame observation and enqueue.
			case 2:
				time.Sleep(17 * time.Millisecond) // After sampling enqueue, before storing the follower.
			}
			return stamp
		}
		observedAt := time.Now()
		send("follower", 2)
		time.Sleep(53 * time.Millisecond)
		release()
		synctest.Wait()
		elapsed := time.Since(observedAt).Milliseconds()
		if elapsed != 100 || clockReads != 2 || !slices.Equal(lane.destinations, []string{"hold", "follower"}) {
			t.Fatalf("unexpected fixture timeline: elapsed %d ms, clock reads %d, SDK entries %v", elapsed, clockReads, lane.destinations)
		}
		w := b.controlWindow.take()
		for _, stat := range []string{"avg", "median", "p95", "max"} {
			ingress, okIngress := w["binary_send_frame_observed_to_queue_enqueue_"+stat+"_ms"].(int64)
			wait, okWait := w["queue_enqueue_to_queue_dequeue_"+stat+"_ms"].(int64)
			if !okIngress || !okWait || ingress != 30 || wait != 70 || ingress+wait != elapsed {
				t.Errorf("%s: ingress %d + queue wait %d = %d ms; want 30 + 70 = %d ms", stat, ingress, wait, ingress+wait, elapsed)
			}
		}
	})
}

func TestControlSummaryOldestQueuedAgeFollowsOriginalEnqueueAtHandoff(t *testing.T) {
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "5000")
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		names := []string{"head", "first", "second"}
		payloads := [][]byte{{1}, {2, 3}, {4, 5, 6}}
		lane := &overlapBulkLane{results: map[string]chan error{}}
		for _, name := range names {
			lane.results[name] = make(chan error, 1)
		}
		lane.results["second"] <- nil // The last send completes as soon as it enters the SDK.
		lane.onClose = func() {
			for _, ch := range lane.results {
				close(ch)
			}
		}
		b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
			if id == "control" {
				return lane
			}
			return &recordingLane{}
		})
		stop := b.startControlSummaryMonitor()
		defer stop()
		defer b.closeSession()
		requireOK(t, b.connect(command{Identifier: "control"}))
		out.Reset()
		send := func(i int) {
			frame := sendFrameTo(names[i], payloads[i])
			frame[3] = 0
			requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(frame))))
		}
		tick := func(d time.Duration) { time.Sleep(d); synctest.Wait() }
		check := func(ageMs, depth, sent, ingressMs int) {
			t.Helper()
			var r record
			requireOK(t, json.Unmarshal(out.Bytes(), &r))
			if r["event"] != "bridge_control_send_summary" || r["sample_window_ms"] != float64(2000) ||
				r["oldest_queued_age_ms"] != float64(ageMs) || r["queue_depth"] != float64(depth) ||
				r["frames_sent"] != float64(sent) || r["send_failures"] != float64(0) {
				t.Fatalf("want age %d ms, depth %d, sent %d; got %v", ageMs, depth, sent, r)
			}
			checkControlIngress(t, r, int64(ingressMs))
			out.Reset()
		}
		release := func(i, end int) {
			t.Helper()
			lane.results[names[i]] <- nil
			synctest.Wait()
			var want bytes.Buffer
			for j := i; j < end; j++ {
				requireOK(t, writeMessage(&want, 0, names[j], "", payloads[j], 0))
			}
			if !bytes.Equal(out.Bytes(), want.Bytes()) {
				t.Fatalf("wrong control echoes after releasing %s", names[i])
			}
			out.Reset()
		}
		send(0)
		tick(2 * time.Second)
		check(0, 0, 0, 0)
		tick(500 * time.Millisecond)
		send(1)
		tick(time.Second)
		send(2)
		tick(500 * time.Millisecond)
		check(1500, 2, 0, 0)
		if !slices.Equal(lane.destinations, names[:1]) {
			t.Fatalf("unexpected SDK entries before handoff: %v", lane.destinations)
		}
		release(0, 1)
		if !slices.Equal(lane.destinations, names[:2]) {
			t.Fatalf("first follower not held at handoff: %v", lane.destinations)
		}
		tick(2 * time.Second)
		check(2500, 1, 1, -1)
		release(1, 3)
		tick(2 * time.Second)
		check(0, 0, 2, -1)
		if !slices.Equal(lane.destinations, names) || !slices.EqualFunc(lane.sent, payloads, bytes.Equal) || diag.Len() != 0 {
			t.Fatalf("SDK entries %v payloads %v diagnostics %q", lane.destinations, lane.sent, &diag)
		}
	})
}

func checkControlSendDuration(t *testing.T, w record, avgMedian, p95Max int) {
	t.Helper()
	if w["control_send_started_to_control_send_resolved_avg_ms"] != float64(avgMedian) ||
		w["control_send_started_to_control_send_resolved_median_ms"] != float64(avgMedian) ||
		w["control_send_started_to_control_send_resolved_p95_ms"] != float64(p95Max) ||
		w["control_send_started_to_control_send_resolved_max_ms"] != float64(p95Max) ||
		w["send_p95_ms"] != float64(p95Max) || w["send_max_ms"] != float64(p95Max) {
		t.Fatalf("want control send duration %d/%d/%d/%d ms with matching aliases: %v", avgMedian, avgMedian, p95Max, p95Max, w)
	}
}

func checkControlStartDelay(t *testing.T, w record, expected any) {
	t.Helper()
	for _, stat := range []string{"avg", "median", "p95", "max"} {
		if got := w["queue_dequeue_to_control_send_started_"+stat+"_ms"]; got != expected {
			t.Errorf("control dequeue-to-start %s: want %v, got %v", stat, expected, got)
		}
	}
}

func checkControlIngress(t *testing.T, w record, expected int64) {
	t.Helper()
	for _, stat := range []string{"avg", "median", "p95", "max"} {
		if got := w["binary_send_frame_observed_to_queue_enqueue_"+stat+"_ms"]; got != float64(expected) {
			t.Errorf("control frame-to-enqueue %s: want %d, got %v", stat, expected, got)
		}
	}
}

func TestControlSummaryFrameIngressAndDequeueToSendStart(t *testing.T) {
	for _, tc := range []struct {
		name                           string
		queueLockDelay, admissionDelay time.Duration
	}{{"immediate", 0, 0}, {"queueLock", 50 * time.Millisecond, 0}, {"admissionGate", 0, 50 * time.Millisecond}} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var out, diag bytes.Buffer
				lane := &recordingLane{}
				b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
					if id == "control" {
						return lane
					}
					return &recordingLane{}
				})
				requireOK(t, b.connect(command{Identifier: "control"}))
				defer b.closeSession()
				out.Reset()
				stop := b.startControlSummaryMonitor()
				defer stop()
				q := &b.current.control
				payload := []byte{7, 11}
				frame := sendFrameTo("loopback.fixture", payload)
				frame[3] = 0
				reader, writer := io.Pipe()
				defer writer.Close()
				observed := make(chan struct{})
				var lockDelay atomic.Int64
				var clockReads int
				var atEnqueueUnderLock bool
				b.controlWindow.ingressNow = func() time.Time {
					stamp := time.Now().Add(time.Duration(lockDelay.Load()))
					clockReads++
					if clockReads == 1 {
						close(observed)
					} else if clockReads == 2 {
						atEnqueueUnderLock = !q.mu.TryLock()
						if !atEnqueueUnderLock {
							q.mu.Unlock()
						}
					}
					return stamp
				}
				done := make(chan error, 1)
				go func() {
					defer reader.Close()
					done <- b.readSend(bufio.NewReader(reader))
				}()
				_, err := writer.Write(frame[:len(frame)-1])
				requireOK(t, err)
				synctest.Wait()
				const assemblyDelay = 25 * time.Millisecond
				time.Sleep(assemblyDelay)
				select {
				case <-observed:
					t.Fatal("observed an incomplete frame")
				default:
				}
				if tc.queueLockDelay > 0 {
					q.mu.Lock()
				}
				var release func()
				if tc.admissionDelay > 0 {
					q.admission = make(chan struct{}, 1)
					q.admission <- struct{}{}
					release = sync.OnceFunc(func() { <-q.admission })
					defer release()
				}
				_, err = writer.Write(frame[len(frame)-1:])
				if tc.queueLockDelay > 0 {
					if err == nil {
						<-observed // The full frame has been validated; enqueue cannot take the real FIFO lock.
						if q.active || len(q.waiting) != 0 || len(lane.sent) != 0 {
							t.Error("frame bypassed the held queue lock")
						}
						// A sync.Mutex wait cannot advance synctest time. Advance only the diagnostic clock while holding it.
						lockDelay.Store(int64(tc.queueLockDelay))
					}
					q.mu.Unlock()
				}
				requireOK(t, err)
				if tc.admissionDelay > 0 {
					synctest.Wait()
					time.Sleep(tc.admissionDelay)
					synctest.Wait()
					if !q.active || len(q.waiting) != 0 || b.controlWindow.inFlight != 1 || len(lane.sent) != 0 {
						t.Fatal("expected dequeued head waiting at admission with no SDK call")
					}
					release()
				}
				requireOK(t, <-done)
				if clockReads != 2 || !atEnqueueUnderLock {
					t.Fatalf("want one observed/enqueued timestamp pair ending inside the queue lock; reads=%d locked=%t", clockReads, atEnqueueUnderLock)
				}
				check := func(after time.Duration, ingress, start, other, sent int64) {
					t.Helper()
					time.Sleep(after)
					synctest.Wait()
					var w record
					requireOK(t, json.Unmarshal(out.Bytes(), &w))
					out.Reset()
					checkControlIngress(t, w, ingress)
					checkControlStartDelay(t, w, float64(start))
					for _, stat := range []string{"avg", "median", "p95", "max"} {
						if w["queue_enqueue_to_queue_dequeue_"+stat+"_ms"] != float64(other) {
							t.Fatalf("gate time leaked into queue wait: %v", w)
						}
					}
					checkControlSendDuration(t, w, int(other), int(other))
					if w["event"] != "bridge_control_send_summary" || w["frames_sent"] != float64(sent) ||
						w["payload_bytes_sent"] != float64(sent*int64(len(payload))) || w["send_failures"] != float64(0) {
						t.Fatalf("unexpected control summary: %v", w)
					}
				}
				check(2*time.Second-assemblyDelay-tc.admissionDelay, tc.queueLockDelay.Milliseconds(), tc.admissionDelay.Milliseconds(), 0, 1)
				check(2*time.Second, -1, -1, -1, 0)
				if !slices.Equal(lane.destinations, []string{"loopback.fixture"}) || len(lane.sent) != 1 || !bytes.Equal(lane.sent[0], payload) || diag.Len() != 0 {
					t.Fatalf("SDK entries %v payloads %v diagnostics %q", lane.destinations, lane.sent, &diag)
				}
			})
		})
	}
}

func TestControlSummaryQueueWaitIsSampledAtDequeue(t *testing.T) {
	testControlQueueWaitAndSendDuration(t, true)
}

func TestControlSummarySendDurationExcludesQueueWait(t *testing.T) {
	testControlQueueWaitAndSendDuration(t, false)
}

func testControlQueueWaitAndSendDuration(t *testing.T, holdAcrossTick bool) {
	t.Helper()
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "5000")
	synctest.Test(t, func(t *testing.T) {
		var summaries, diag bytes.Buffer
		names := []string{"head", "follower"}
		payloads := [][]byte{{1}, {2, 3}}
		lane := &overlapBulkLane{results: map[string]chan error{"head": make(chan error, 1), "follower": make(chan error, 1)}}
		lane.onClose = func() {
			for _, ch := range lane.results {
				close(ch)
			}
		}
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"event":"bridge_control_send_summary"`)) {
				return summaries.Write(p)
			}
			return len(p), nil
		}), bufferSink{&diag}, func(id string) Lane {
			if id == "control" {
				return lane
			}
			return &recordingLane{}
		})
		stop := b.startControlSummaryMonitor()
		defer stop()
		defer b.closeSession()
		requireOK(t, b.connect(command{Identifier: "control"}))
		for i, name := range names {
			frame := sendFrameTo(name, payloads[i])
			frame[3] = 0
			requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(frame))))
		}
		tick := func(d time.Duration) { time.Sleep(d); synctest.Wait() }
		check := func(avgMedian, p95Max, sendAvgMedian, sendP95Max, inFlight, sent, sentBytes int) {
			t.Helper()
			var w record
			requireOK(t, json.Unmarshal(summaries.Bytes(), &w)) // Exactly one summary at this tick.
			if w["queue_enqueue_to_queue_dequeue_avg_ms"] != float64(avgMedian) || w["queue_enqueue_to_queue_dequeue_median_ms"] != float64(avgMedian) ||
				w["queue_enqueue_to_queue_dequeue_p95_ms"] != float64(p95Max) || w["queue_enqueue_to_queue_dequeue_max_ms"] != float64(p95Max) ||
				w["sample_window_ms"] != float64(2000) || w["queue_depth"] != float64(0) || w["in_flight"] != float64(inFlight) ||
				w["frames_sent"] != float64(sent) || w["payload_bytes_sent"] != float64(sentBytes) || w["send_failures"] != float64(0) {
				t.Fatalf("want wait %d/%d/%d/%d ms, in-flight %d, %d sends totaling %d bytes: %v", avgMedian, avgMedian, p95Max, p95Max, inFlight, sent, sentBytes, w)
			}
			checkControlSendDuration(t, w, sendAvgMedian, sendP95Max)
			start := float64(-1)
			if avgMedian >= 0 { // Both sends entered on dequeue, including the follower that waited 100 ms.
				start = 0
			}
			checkControlStartDelay(t, w, start)
			summaries.Reset()
		}
		tick(100 * time.Millisecond)
		if !slices.Equal(lane.destinations, names[:1]) {
			t.Fatalf("follower entered before head release: %v", lane.destinations)
		}
		lane.results["head"] <- nil
		synctest.Wait()
		if !slices.Equal(lane.destinations, names) {
			t.Fatalf("expected follower at 100 ms handoff: %v", lane.destinations)
		}
		if holdAcrossTick {
			tick(1900 * time.Millisecond)
			check(50, 100, 100, 100, 1, 1, len(payloads[0]))
		} else {
			tick(250 * time.Millisecond)
		}
		lane.results["follower"] <- nil
		synctest.Wait()
		if !holdAcrossTick {
			tick(1650 * time.Millisecond)
			check(50, 100, 175, 250, 0, 2, len(payloads[0])+len(payloads[1]))
		}
		tick(2 * time.Second)
		if holdAcrossTick {
			check(-1, -1, 1900, 1900, 0, 1, len(payloads[1]))
		} else {
			check(-1, -1, -1, -1, 0, 0, 0)
		}
		if !slices.Equal(lane.destinations, names) || !slices.EqualFunc(lane.sent, payloads, bytes.Equal) || diag.Len() != 0 {
			t.Fatalf("SDK entries %v payloads %v diagnostics %q", lane.destinations, lane.sent, &diag)
		}
	})
}

func TestControlReconnectCountsOnlyWaitingFramesOnNextSummary(t *testing.T) {
	testControlReconnectQueueClears(t, false)
}

func TestControlReconnectCountsClearsWhileLaneCloseIsBlocked(t *testing.T) {
	testControlReconnectQueueClears(t, true)
}

func testControlReconnectQueueClears(t *testing.T, holdCloseAcrossTick bool) {
	t.Helper()
	t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "1000")
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		old := &closeOnlyControlLane{headDone: make(chan struct{})}
		old.onClose = func() { close(old.headDone) }
		replacement := &recordingLane{}
		b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
			switch id {
			case "old":
				return old
			case "new":
				return replacement
			default:
				return &recordingLane{}
			}
		})
		stop := b.startControlSummaryMonitor()
		defer stop()
		defer b.closeSession()
		requireOK(t, b.connect(command{Cmd: "connect", Identifier: "old"}))
		out.Reset()
		send := func(dst string, p byte) {
			frame := sendFrameTo(dst, []byte{p})
			frame[3] = 0
			requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(frame))))
		}
		tick := func(d time.Duration) { time.Sleep(d); synctest.Wait() }
		send("head", 1)
		send("waiting-a", 2)
		send("waiting-b", 3)
		tick(999 * time.Millisecond)
		if len(b.current.control.waiting) != 2 || !slices.Equal(old.destinations, []string{"head"}) {
			t.Fatal("fixture did not reach one SDK send with two frames waiting")
		}
		closing, allowClose := make(chan struct{}), make(chan struct{})
		old.onClose = func() { close(closing); <-allowClose; close(old.headDone) }
		connected := make(chan error, 1)
		go func() {
			connected <- b.connect(command{Cmd: "connect", ID: json.RawMessage(`"replacement"`), Identifier: "new"})
		}()
		finishReconnect := sync.OnceFunc(func() { close(allowClose); requireOK(t, <-connected) })
		defer finishReconnect() // Also unblock Close and join the command on assertion failure.
		<-closing
		checkAck := func() {
			t.Helper()
			finishReconnect()
			synctest.Wait()
			if out.String() != "{\"cmd\":\"connect\",\"event\":\"ok\",\"id\":\"replacement\"}\n" || old.closed != 1 || b.current.lanes[0] != replacement {
				t.Fatalf("want only the replacement ACK and an installed replacement; old closes=%d output=%q", old.closed, &out)
			}
			out.Reset()
		}
		if !holdCloseAcrossTick {
			checkAck()
		}
		tick(time.Second)
		if out.Len() != 0 {
			t.Fatalf("summary before the process tick: %q", &out)
		}
		check := func(want int) {
			t.Helper()
			var r record
			requireOK(t, json.Unmarshal(out.Bytes(), &r)) // Exactly one JSON record.
			if r["event"] != "bridge_control_send_summary" || r["sample_window_ms"] != float64(2000) || r["queue_clears"] != float64(want) ||
				r["queue_depth"] != float64(0) || r["queued_bytes"] != float64(0) || r["in_flight"] != float64(0) {
				t.Fatalf("want %d control clears in the two-second window, got %v", want, r)
			}
			wait := float64(-1)
			if want == 2 {
				wait = 0 // Only the directly dispatched head was dequeued; clearing followers is not dequeue.
			}
			for _, stat := range []string{"avg", "median", "p95", "max"} {
				if r["queue_enqueue_to_queue_dequeue_"+stat+"_ms"] != wait {
					t.Fatalf("want %s queue wait %v after %d clears, got %v", stat, wait, want, r)
				}
			}
			checkControlSendDuration(t, r, -1, -1) // Neither the retired head nor cleared followers settled as current sends.
			out.Reset()
		}
		tick(time.Millisecond)
		check(2)
		if holdCloseAcrossTick {
			if b.current.lanes[0] != old {
				t.Fatal("replacement acquired the control lane before old Close returned")
			}
			checkAck()
		}
		tick(2 * time.Second)
		check(0)
		if !slices.Equal(old.destinations, []string{"head"}) || len(replacement.destinations) != 0 || diag.Len() != 0 {
			t.Fatalf("old SDK calls %v, replacement SDK calls %v, diagnostics %q", old.destinations, replacement.destinations, &diag)
		}
	})
}

func (l *closeOnlyControlLane) BeginSend(dst string, p []byte) (func() error, error) {
	l.recordingLane.BeginSend(dst, p)
	switch dst {
	case "head":
		return func() error { <-l.headDone; return nil }, nil
	case "blocked-wait":
		return func() error { return l.message(dst, "", p) }, nil
	case "blocked":
		if l.publishing {
			return nil, l.message(dst, "", p) // The fixture writer holds publication until Close.
		}
		close(l.entered)
		<-l.stopped
		return nil, errors.New("control lane closed")
	default:
		return nil, l.message(dst, "", p)
	}
}

func TestControlReconnectInterruptsCloseOnlySend(t *testing.T) {
	for _, position := range []string{"head", "follower", "publishing-head", "publishing-wait", "timed-out-publishing-wait"} {
		t.Run(position, func(t *testing.T) {
			timedOut := position == "timed-out-publishing-wait"
			publishingWait := timedOut || position == "publishing-wait"
			if timedOut {
				t.Setenv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS", "1000")
			}
			synctest.Test(t, func(t *testing.T) {
				var output, diag bytes.Buffer
				blocked := "blocked"
				if publishingWait {
					blocked = "blocked-wait"
				}
				old := &closeOnlyControlLane{headDone: make(chan struct{}), entered: make(chan struct{}), stopped: make(chan struct{}), publishing: position == "publishing-head" || publishingWait}
				unstop := sync.OnceFunc(func() { close(old.stopped) })
				var closeErr error
				old.onClose = sync.OnceFunc(func() {
					closeErr = errors.Join(old.ready("stale"), old.message("stale", "", []byte{9}), old.disconnected(true))
					unstop()
				})
				replacement := &closeOnlyControlLane{}
				writer := writeFunc(func(p []byte) (int, error) {
					if old.publishing && len(p) > 0 && p[0] == 0 && bytes.Contains(p, []byte(blocked)) {
						close(old.entered) // Inside writeMessage: publication is held until old.onClose.
						<-old.stopped
					}
					return output.Write(p)
				})
				b := newBridge(writer, bufferSink{&diag}, func(id string) Lane {
					switch id {
					case "old":
						return old
					case "replacement":
						return replacement
					default:
						return &recordingLane{}
					}
				})
				requireOK(t, b.connect(command{Identifier: "old"}))
				output.Reset()
				send := func(dst string, p []byte) error {
					frame := sendFrameTo(dst, p)
					frame[3] = 0
					return b.readSend(bufio.NewReader(bytes.NewReader(frame)))
				}
				done := make(chan error, 1)
				go func() {
					if position == "follower" {
						if err := send("head", []byte{1}); err != nil {
							done <- err
							return
						}
					}
					if err := send(blocked, []byte{2}); err != nil {
						done <- err
						return
					}
					if position == "follower" {
						close(old.headDone)
					}
					<-old.entered
					if publishingWait {
						// Exercise completion, not the existing stuck-BeginSend interrupt.
						select {
						case b.current.control.admission <- struct{}{}:
							<-b.current.control.admission
						default:
							done <- errors.New("returned wait still owns admission")
							return
						}
					}
					if timedOut {
						// The timed-out publisher still holds stdout. Its follower returns
						// a separate SDK wait that finishes before reconnect.
						if err := send("head", []byte{3}); err != nil {
							done <- err
							return
						}
						time.Sleep(time.Second)
						synctest.Wait()
						close(old.headDone)
						synctest.Wait()
					} else if err := send("must-not-send", []byte{3}); err != nil {
						done <- err
						return
					}
					done <- b.connect(command{Identifier: "replacement", Cmd: "connect"})
				}()
				select {
				case err := <-done:
					requireOK(t, err)
				case <-time.After(3 * time.Second): // Virtual time; rescue only the failing implementation.
					unstop()
					<-done
					t.Fatal("reconnect did not reach Lane.Close to interrupt " + position)
				}
				defer b.closeSession()
				requireOK(t, closeErr)
				var wantOutput bytes.Buffer
				if old.publishing { // A record already being written must finish intact before the ACK.
					requireOK(t, writeMessage(&wantOutput, 0, blocked, "", []byte{2}, 0))
				}
				wantOutput.WriteString("{\"cmd\":\"connect\",\"event\":\"ok\",\"id\":null}\n")
				if !bytes.Equal(output.Bytes(), wantOutput.Bytes()) {
					t.Fatalf("unexpected retirement output: %q", &output)
				}
				want := []string{blocked}
				if position == "follower" {
					want = []string{"head", "blocked"}
				}
				wantDiag := ""
				if timedOut {
					want = append(want, "head")
					wantDiag = "Control queue send failed: send_timeout_after_1000ms\n"
				}
				if !slices.Equal(old.destinations, want) || old.closed != 1 || diag.String() != wantDiag {
					t.Fatalf("old SDK entries %v, closes %d, diagnostics %q", old.destinations, old.closed, &diag)
				}
				output.Reset()
				payload := []byte{0, 10, 255}
				requireOK(t, send("loopback.fixture", payload))
				var echo bytes.Buffer
				requireOK(t, writeMessage(&echo, 0, "loopback.fixture", "", payload, 0))
				if !slices.Equal(replacement.destinations, []string{"loopback.fixture"}) || !bytes.Equal(output.Bytes(), echo.Bytes()) {
					t.Fatal("replacement did not enter the SDK once and publish exactly one matching control echo")
				}
			})
		})
	}
}

func TestControlReconnectDropsDequeuedFollowerBeforeSDKEntry(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var lanes []*gatedMediaLane // This fake records every BeginSend, even if its callback is suppressed.
		var out bytes.Buffer
		b := newBridge(&out, bufferSink{io.Discard}, func(id string) Lane {
			l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
			lanes = append(lanes, l)
			return l
		})
		requireOK(t, b.connect(command{Identifier: "old"}))
		old := b.current
		requireOK(t, b.enqueueControl(old, "hold", []byte{1}))
		requireOK(t, b.enqueueControl(old, "queued", []byte{2}))
		checkControlStartDelay(t, b.controlWindow.take(), int64(0)) // Isolate the admitted head.

		// Hold the real admission boundary, settle the head, and let the worker pop its follower.
		old.control.admission <- struct{}{}
		close(lanes[0].stopped)
		synctest.Wait()
		if !old.control.active || len(old.control.waiting) != 0 || !slices.Equal(lanes[0].destinations, []string{"hold"}) {
			t.Fatal("the queued frame did not reach the gap between dequeue and SDK entry")
		}
		r := b.controlWindow.take()
		checkControlStartDelay(t, r, int64(-1))
		if r["queue_depth"] != 0 || r["queued_bytes"] != int64(0) || r["in_flight"] != 1 {
			t.Errorf("dequeued follower should be in flight, not waiting: %v", r)
		}

		// Delay physical Close: neither a closed SDK nor a missing echo can hide a stale entry.
		closing, finishClose := make(chan struct{}), make(chan struct{})
		lanes[0].onClose = func() { close(closing); <-finishClose }
		reconnected := make(chan error, 1)
		go func() { reconnected <- b.connect(command{Identifier: "replacement"}) }()
		synctest.Wait()
		if !old.control.retiring.Load() {
			t.Error("reconnect did not revoke control admissions before the worker was released")
		}
		<-old.control.admission
		<-closing
		synctest.Wait()
		close(finishClose)
		requireOK(t, <-reconnected)
		defer b.closeSession()
		r = b.controlWindow.take()
		checkControlStartDelay(t, r, int64(-1))
		if r["in_flight"] != 0 {
			t.Errorf("retired follower leaked in-flight state into the replacement: %v", r)
		}

		out.Reset()
		payload := []byte{0, 10, 255}
		requireOK(t, b.enqueueControl(b.current, "new", payload))
		if !slices.Equal(lanes[0].destinations, []string{"hold"}) || lanes[0].closed != 1 {
			t.Fatalf("retired control lane: SDK entries %v, closes %d", lanes[0].destinations, lanes[0].closed)
		}
		if !slices.Equal(lanes[3].destinations, []string{"new"}) || !bytes.Equal(lanes[3].sent[0], payload) {
			t.Fatalf("replacement control lane: SDK entries %v, payloads %v", lanes[3].destinations, lanes[3].sent)
		}
		var echo bytes.Buffer
		requireOK(t, writeMessage(&echo, 0, "new", "", payload, 0))
		if !bytes.Equal(out.Bytes(), echo.Bytes()) {
			t.Fatal("replacement SDK callback did not publish exactly one matching control echo")
		}
	})
}

func TestControlReconnectLetsWinningFollowerPublishInline(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out bytes.Buffer
		l := &gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}
		b := newBridge(&out, bufferSink{io.Discard}, func(id string) Lane {
			if id == "old" {
				return l
			}
			return &recordingLane{id: id}
		})
		requireOK(t, b.connect(command{Identifier: "old"}))
		old := b.current
		entered, finish := make(chan struct{}), make(chan struct{})
		publish := l.message
		l.message = func(dst, topic string, p []byte) error {
			if dst == "queued" {
				close(entered)
				<-finish
			}
			return publish(dst, topic, p)
		}
		requireOK(t, b.enqueueControl(old, "hold", []byte{1}))
		requireOK(t, b.enqueueControl(old, "queued", []byte{2}))
		close(l.stopped)
		<-entered // Inside BeginSend, before its inline callback takes publication.
		out.Reset()
		reconnected := make(chan error, 1)
		go func() { reconnected <- b.connect(command{Identifier: "next"}) }()
		synctest.Wait()
		if !old.control.retiring.Load() || b.current != old || l.closed != 0 {
			t.Error("retirement overtook an SDK entry that already owned admission")
		}
		close(finish)
		requireOK(t, <-reconnected)
		defer b.closeSession()
		var echo bytes.Buffer
		requireOK(t, writeMessage(&echo, 0, "queued", "", []byte{2}, 0))
		if !bytes.HasPrefix(out.Bytes(), echo.Bytes()) || !slices.Equal(l.destinations, []string{"hold", "queued"}) || l.closed != 1 {
			t.Fatal("winning send did not publish before the replacement acknowledgment")
		}
	})
}
