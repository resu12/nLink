package stdio

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"slices"
	"sync"
	"testing"
	"testing/synctest"
	"time"
)

type gatedMediaLane struct {
	recordingLane
	entered, stopped chan struct{}
}

func (l *gatedMediaLane) BeginSend(dst string, p []byte) (func() error, error) {
	_, _ = l.recordingLane.BeginSend(dst, p)
	if dst == "hold" {
		close(l.entered)
		return func() error {
			<-l.stopped
			return l.message(dst, "", p)
		}, nil
	}
	return nil, l.message(dst, "", p)
}

type rejectingMediaLane struct{ gatedMediaLane }

func (l *rejectingMediaLane) BeginSend(dst string, p []byte) (func() error, error) {
	if dst == "reject" {
		l.recordingLane.BeginSend(dst, p)
		return func() error { return errors.New("fixture send refused") }, nil
	}
	return l.gatedMediaLane.BeginSend(dst, p)
}

func checkMediaSendDuration(t *testing.T, w record, avgMedian, p95Max int) {
	t.Helper()
	if w["media_send_started_to_media_send_resolved_avg_ms"] != float64(avgMedian) || w["media_send_started_to_media_send_resolved_median_ms"] != float64(avgMedian) ||
		w["media_send_started_to_media_send_resolved_p95_ms"] != float64(p95Max) || w["media_send_started_to_media_send_resolved_max_ms"] != float64(p95Max) {
		t.Fatalf("want media send duration %d/%d/%d/%d ms, got %v", avgMedian, avgMedian, p95Max, p95Max, w)
	}
}

func checkMediaSendStartDelay(t *testing.T, w record, expected int64) {
	t.Helper()
	for _, stat := range []string{"avg", "median", "p95", "max"} {
		if got := w["queue_dequeue_to_media_send_started_"+stat+"_ms"]; got != float64(expected) {
			t.Errorf("media send start delay %s: got %v, want %d ms", stat, got, expected)
		}
	}
}

func checkMediaFrameToEnqueue(t *testing.T, w record, expected int64) {
	t.Helper()
	for _, stat := range []string{"avg", "median", "p95", "max"} {
		if got := w["binary_send_frame_observed_to_queue_enqueue_"+stat+"_ms"]; got != float64(expected) {
			t.Errorf("media frame-to-enqueue %s: got %v, want %d ms", stat, got, expected)
		}
	}
}

func TestMediaSummaryFrameIngressAndDequeueToSDKStart(t *testing.T) {
	for _, tc := range []struct {
		name                     string
		ingressDelay, startDelay time.Duration
	}{{"immediate", 0, 0}, {"beforeEnqueue", 50 * time.Millisecond, 0}, {"afterDequeue", 0, 50 * time.Millisecond}} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				lane := &recordingLane{}
				var out, diag bytes.Buffer
				paused, resume := make(chan struct{}), make(chan struct{})
				release := sync.OnceFunc(func() { close(resume) })
				b := newBridge(writeFunc(func(p []byte) (int, error) {
					var r record
					if err := json.Unmarshal(p, &r); err != nil {
						return 0, err
					}
					if r["event"] == "bridge_media_send_summary" {
						return out.Write(p)
					}
					if tc.startDelay != 0 && r["event"] == "screen_share_queue_state" && r["queueDepth"] == float64(0) && r["inFlight"] == true {
						// The head has left the real queue. Block its state write before the worker enters the SDK.
						close(paused)
						<-resume
					}
					return len(p), nil
				}), bufferSink{&diag}, func(id string) Lane {
					if id == "peer-media" {
						return lane
					}
					return &recordingLane{}
				})
				requireOK(t, b.connect(command{Identifier: "peer"}))
				defer b.closeSession()
				stop := b.startSummaryMonitor(mediaSampleWindow, b.mediaWindow.take)
				defer stop()
				defer release()
				payload := []byte{7, 11}
				done := make(chan error, 1)
				reader, writer := io.Pipe()
				defer writer.Close()
				go func() {
					defer reader.Close()
					done <- b.readSend(bufio.NewReader(reader))
				}()
				frame := sendFrameTo("loopback.fixture", payload)
				frame[3] = 1 // media
				_, err := writer.Write(frame[:len(frame)-1])
				requireOK(t, err)
				synctest.Wait()
				const assemblyDelay = 25 * time.Millisecond
				time.Sleep(assemblyDelay)
				if tc.ingressDelay > 0 {
					b.lockPublication()
				}
				_, err = writer.Write(frame[len(frame)-1:])
				synctest.Wait()
				if tc.ingressDelay > 0 {
					premature := len(b.current.media.waiting) != 0 || b.current.media.inFlight || len(lane.sent) != 0
					time.Sleep(tc.ingressDelay)
					b.unlockPublication()
					if premature {
						t.Fatal("media enqueue or send bypassed the held publication lock")
					}
				}
				requireOK(t, err)
				if tc.startDelay != 0 {
					select {
					case <-paused:
					default:
						t.Fatal("did not reach the post-dequeue gate")
					}
					time.Sleep(tc.startDelay)
					synctest.Wait()
					if len(lane.sent) != 0 {
						t.Fatal("SDK entered while the dequeue state write was held")
					}
					release()
				}
				requireOK(t, <-done)
				synctest.Wait()
				check := func(after time.Duration, ingress, start, other int64, sent int) {
					t.Helper()
					time.Sleep(after)
					synctest.Wait()
					var w record
					requireOK(t, json.Unmarshal(out.Bytes(), &w))
					out.Reset()
					checkMediaFrameToEnqueue(t, w, ingress)
					checkMediaSendStartDelay(t, w, start)
					checkMediaSendDuration(t, w, int(other), int(other))
					for _, stat := range []string{"avg", "median", "p95", "max"} {
						if got := w["queue_enqueue_to_queue_dequeue_"+stat+"_ms"]; got != float64(other) {
							t.Fatalf("queue wait %s: got %v, want %d", stat, got, other)
						}
					}
					if w["frames_sent"] != float64(sent) || w["send_failures"] != float64(0) || w["queue_drops"] != float64(0) || w["sample_window_ms"] != float64(2000) {
						t.Fatalf("unexpected media window: %v", w)
					}
				}
				check(mediaSampleWindow-assemblyDelay-tc.ingressDelay-tc.startDelay, tc.ingressDelay.Milliseconds(), tc.startDelay.Milliseconds(), 0, 1)
				check(mediaSampleWindow, -1, -1, -1, 0)
				if !slices.Equal(lane.destinations, []string{"loopback.fixture"}) || len(lane.sent) != 1 || !bytes.Equal(lane.sent[0], payload) || diag.Len() != 0 {
					t.Fatalf("SDK calls %v, payloads %v, diagnostics %q", lane.destinations, lane.sent, &diag)
				}
			})
		})
	}
}

func TestMediaSummaryCountsSettledSendsOncePerWindow(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		reader, input := io.Pipe()
		lane := &rejectingMediaLane{gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}}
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
				if r["event"] == "bridge_media_send_summary" {
					summaries = append(summaries, r)
				}
			}
			return len(p), nil
		})
		done := make(chan error, 1)
		go func() {
			done <- Run(reader, out, bufferSink{&diag}, func(id string) Lane {
				if id == "peer-media" {
					return lane
				}
				return &recordingLane{}
			})
		}()
		defer func() { release(); input.Close(); requireOK(t, <-done) }()
		_, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n")
		requireOK(t, err)
		send := func(dst string, value byte) {
			frame := sendFrameTo(dst, []byte{value})
			frame[3] = 1 // media
			_, err := input.Write(frame)
			requireOK(t, err)
			synctest.Wait()
		}
		check := func(window, sent, failures, durationAvgMedian, durationP95Max int) {
			t.Helper()
			time.Sleep(2 * time.Second)
			synctest.Wait()
			if len(summaries) != window {
				t.Fatalf("want %d media summaries, got %v", window, summaries)
			}
			r := summaries[window-1]
			checkMediaSendDuration(t, r, durationAvgMedian, durationP95Max)
			if r["sample_window_ms"] != float64(2000) || r["frames_sent"] != float64(sent) || r["send_failures"] != float64(failures) {
				t.Fatalf("window %d: want sent/failed %d/%d in 2000 ms, got %v", window, sent, failures, r)
			}
		}
		send("hold", 7)
		<-lane.entered
		check(1, 0, 0, -1, -1)
		release()
		synctest.Wait()
		send("reject", 11)
		check(2, 1, 1, 1000, 2000) // One 2000 ms success and one immediate rejection.
		check(3, 0, 0, -1, -1)
		if !slices.Equal(lane.destinations, []string{"hold", "reject"}) || diag.String() != "ScreenShare queue send failed: send rejected.\n" {
			t.Fatalf("SDK entries %v, diagnostics %q", lane.destinations, &diag)
		}
	})
}

func TestMediaSummaryReportsWaitingQueueAndCountsFlushOnce(t *testing.T) {
	testMediaSummaryWaitingFrames(t, true)
}

func TestMediaSummaryHandoffDoesNotRecountEnqueue(t *testing.T) {
	testMediaSummaryWaitingFrames(t, false)
}

func testMediaSummaryWaitingFrames(t *testing.T, flush bool) {
	t.Helper()
	synctest.Test(t, func(t *testing.T) {
		lane := &gatedMediaLane{entered: make(chan struct{}), stopped: make(chan struct{})}
		release := sync.OnceFunc(func() { close(lane.stopped) })
		lane.onClose = release
		var diag bytes.Buffer
		var windows []record
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if p[0] == '{' {
				var r record
				if err := json.Unmarshal(p, &r); err != nil {
					return 0, err
				}
				if r["event"] == "bridge_media_send_summary" {
					windows = append(windows, r)
				}
			}
			return len(p), nil
		}), bufferSink{&diag}, func(id string) Lane {
			if id == "peer-media" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "peer"}))
		defer b.closeSession()
		stop := b.startSummaryMonitor(mediaSampleWindow, b.mediaWindow.take)
		defer stop()
		tick := func(ms int) { time.Sleep(time.Duration(ms) * time.Millisecond); synctest.Wait() }
		check := func(ms, window int, mode string, depth, age, drops, sent int) {
			t.Helper()
			tick(ms)
			if len(windows) != window {
				t.Fatalf("want %d media summaries, got %v", window, windows)
			}
			w := windows[window-1]
			if window <= 2 {
				checkMediaFrameToEnqueue(t, w, 0) // Head in window 1, both followers in window 2.
			} else {
				checkMediaFrameToEnqueue(t, w, -1)
			}
			if w["queue_mode"] != mode || w["queue_depth"] != float64(depth) || w["oldest_queued_age_ms"] != float64(age) ||
				w["queue_drops"] != float64(drops) || w["frames_sent"] != float64(sent) || w["send_failures"] != float64(0) || w["sample_window_ms"] != float64(2000) {
				t.Fatalf("window %d: want mode/depth/age/drops/sent %s/%d/%d/%d/%d, got %v", window, mode, depth, age, drops, sent, w)
			}
		}
		requireOK(t, b.enqueueMedia(b.current, "hold", []byte{7}))
		<-lane.entered
		check(2000, 1, "normal", 0, 0, 0, 0)
		tick(500)
		requireOK(t, b.enqueueMedia(b.current, "first", []byte{11}))
		tick(1000)
		requireOK(t, b.enqueueMedia(b.current, "second", []byte{13}))
		generation := int64(0)
		requireOK(t, b.setMediaPolicy(command{}, true, &generation, false))
		check(500, 2, "catch_up_only", 2, 1500, 0, 0)
		drops, sent := 0, 3
		names, payloads := []string{"hold", "first", "second"}, [][]byte{{7}, {11}, {13}}
		if flush {
			requireOK(t, b.setMediaPolicy(command{}, true, &generation, true))
			drops, sent = 2, 1
			names, payloads = names[:1], payloads[:1]
		}
		release()
		synctest.Wait()
		check(2000, 3, "catch_up_only", 0, 0, drops, sent)
		check(2000, 4, "catch_up_only", 0, 0, 0, 0)
		if !slices.Equal(lane.destinations, names) || !slices.EqualFunc(lane.sent, payloads, bytes.Equal) || diag.Len() != 0 {
			t.Fatalf("SDK entries %v, payloads %v, diagnostics %q", lane.destinations, lane.sent, &diag)
		}
	})
}

func TestMediaSummaryQueueWaitIsSampledOnlyAtDispatch(t *testing.T) {
	testMediaQueueWaitAndSendDuration(t, true)
}

func TestMediaSummarySendDurationExcludesQueueWaitAndDrops(t *testing.T) {
	testMediaQueueWaitAndSendDuration(t, false)
}

func testMediaQueueWaitAndSendDuration(t *testing.T, holdAcrossTick bool) {
	t.Helper()
	synctest.Test(t, func(t *testing.T) {
		names := []string{"head", "follower"}
		payloads := [][]byte{{7}, {11}}
		lane := &overlapBulkLane{results: map[string]chan error{"head": make(chan error, 1), "follower": make(chan error, 1), "drop": make(chan error, 5)}}
		for i := 0; i < 5; i++ {
			lane.results["drop"] <- nil
		} // An unintended send must be observable, not block the test.
		lane.onClose = func() {
			for _, ch := range lane.results {
				close(ch)
			}
		}
		var out, diag bytes.Buffer
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"event":"bridge_media_send_summary"`)) {
				return out.Write(p)
			}
			return len(p), nil
		}), bufferSink{&diag}, func(id string) Lane {
			if id == "peer-media" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "peer"}))
		defer b.closeSession()
		stop := b.startSummaryMonitor(mediaSampleWindow, b.mediaWindow.take)
		defer stop()
		tick := func(d time.Duration) { time.Sleep(d); synctest.Wait() }
		check := func(avgMedian, p95Max, durationAvgMedian, durationP95Max, sent, drops int) {
			t.Helper()
			var w record
			requireOK(t, json.Unmarshal(out.Bytes(), &w))
			out.Reset()
			checkMediaSendDuration(t, w, durationAvgMedian, durationP95Max)
			if avgMedian < 0 { // No new dispatch, even if the previous SDK wait settled or queued frames were dropped.
				checkMediaSendStartDelay(t, w, -1)
			} else {
				checkMediaSendStartDelay(t, w, 0)
			}
			if w["queue_enqueue_to_queue_dequeue_avg_ms"] != float64(avgMedian) || w["queue_enqueue_to_queue_dequeue_median_ms"] != float64(avgMedian) ||
				w["queue_enqueue_to_queue_dequeue_p95_ms"] != float64(p95Max) || w["queue_enqueue_to_queue_dequeue_max_ms"] != float64(p95Max) ||
				w["sample_window_ms"] != float64(2000) || w["frames_sent"] != float64(sent) || w["send_failures"] != float64(0) || w["queue_drops"] != float64(drops) {
				t.Fatalf("want wait %d/%d/%d/%d, %d sends and %d drops, got %v", avgMedian, avgMedian, p95Max, p95Max, sent, drops, w)
			}
		}
		for i, name := range names {
			requireOK(t, b.enqueueMedia(b.current, name, payloads[i]))
		}
		tick(100 * time.Millisecond)
		if !slices.Equal(lane.destinations, names[:1]) {
			t.Fatalf("before release: SDK calls %v", lane.destinations)
		}
		lane.results["head"] <- nil
		synctest.Wait()
		if !slices.Equal(lane.destinations, names) {
			t.Fatalf("at handoff: SDK calls %v", lane.destinations)
		}
		if holdAcrossTick {
			tick(1900 * time.Millisecond)
			check(50, 100, 100, 100, 1, 0)
		} else {
			tick(250 * time.Millisecond)
		}
		requireOK(t, b.setMediaPolicy(command{}, true, nil, false))
		for i := 0; i < 5; i++ {
			requireOK(t, b.enqueueMedia(b.current, "drop", []byte{byte(i)}))
		}
		requireOK(t, b.setMediaPolicy(command{}, true, nil, true)) // One evicted and four flushed.
		wantEnqueues := 7                                          // Head, follower and five new frames, never their handoff or drops.
		if holdAcrossTick {
			wantEnqueues = 5 // Head and follower were already sampled in the previous window.
		}
		b.mediaWindow.mu.Lock()
		gotEnqueues := len(b.mediaWindow.frameToEnqueueMs)
		b.mediaWindow.mu.Unlock()
		if gotEnqueues != wantEnqueues {
			t.Fatalf("after overflow and flush: got %d ingress samples, want %d", gotEnqueues, wantEnqueues)
		}
		lane.results["follower"] <- nil
		synctest.Wait()
		if holdAcrossTick {
			tick(2 * time.Second)
			check(-1, -1, 1900, 1900, 1, 5)
		} else {
			tick(1650 * time.Millisecond)
			check(50, 100, 175, 250, 2, 5)
			tick(2 * time.Second)
			check(-1, -1, -1, -1, 0, 0)
		}
		if !slices.Equal(lane.destinations, names) || !slices.EqualFunc(lane.sent, payloads, bytes.Equal) || diag.Len() != 0 {
			t.Fatalf("SDK calls %v payloads %v diagnostics %q", lane.destinations, lane.sent, &diag)
		}
	})
}

func TestRetirementWriteFailureClosesLanesWithoutStartingReplacement(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var lanes []*gatedMediaLane
		failWrite := false
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if failWrite {
				return 0, io.ErrClosedPipe
			}
			return len(p), nil
		}), bufferSink{io.Discard}, func(id string) Lane {
			l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
			l.onClose = func() { close(l.stopped) }
			lanes = append(lanes, l)
			return l
		})
		c := command{Cmd: "connect"}
		requireOK(t, b.connect(c))
		requireOK(t, b.enqueueMedia(b.current, "hold", []byte{1}))
		<-lanes[1].entered
		requireOK(t, b.enqueueMedia(b.current, "queued", []byte{2}))
		failWrite = true
		if err := b.connect(c); !errors.Is(err, io.ErrClosedPipe) || b.current != nil || len(lanes) != 3 {
			t.Fatalf("retirement failure: err=%v, replacement installed=%t, lanes=%d", err, b.current != nil, len(lanes))
		}
		for _, l := range lanes {
			if l.closed != 1 {
				t.Fatalf("lane %s closed %d times", l.id, l.closed)
			}
		}
	})
}

func TestBlockedRetirementReportDoesNotHoldOldLanesOrWorker(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out bytes.Buffer
		var lanes []*gatedMediaLane
		reportEntered, drainReport := make(chan struct{}), make(chan struct{})
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"droppedSinceLast":1`)) {
				close(reportEntered)
				<-drainReport
			}
			return out.Write(p)
		}), bufferSink{io.Discard}, func(id string) Lane {
			l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
			l.onClose = func() { close(l.stopped) }
			lanes = append(lanes, l)
			return l
		})
		c := command{Cmd: "connect", ConnectID: "same-id"}
		requireOK(t, b.connect(c))
		old := b.current
		// Hold the send's final callback even after the lane has been closed.
		finishSend := make(chan struct{})
		callback := lanes[1].message
		lanes[1].message = func(src, topic string, p []byte) error {
			<-finishSend
			return callback(src, topic, p)
		}
		requireOK(t, b.enqueueMedia(old, "hold", []byte{1}))
		<-lanes[1].entered
		requireOK(t, b.enqueueMedia(old, "queued", []byte{2}))
		out.Reset()
		reconnected := make(chan error, 1)
		go func() { reconnected <- b.connect(c) }()
		synctest.Wait()
		for _, l := range lanes[:3] {
			if l.closed != 1 {
				t.Errorf("lane %s not closed before the retirement write", l.id)
			}
		}
		select {
		case <-reportEntered:
			t.Error("retirement write started before the held send finished")
		default:
		}
		close(finishSend)
		joined := make(chan struct{})
		go func() { old.media.worker.Wait(); close(joined) }()
		synctest.Wait()
		select {
		case <-joined:
		default:
			t.Error("old worker still running with the retirement write blocked")
		}
		select {
		case <-reportEntered:
		default:
			t.Error("retirement report not offered to stdout")
		}
		if b.current != nil || len(lanes) != 3 || out.Len() != 0 {
			t.Error("replacement or stale output appeared before stdout drained")
		}
		close(drainReport)
		requireOK(t, <-reconnected)
		dec := json.NewDecoder(&out)
		var report, ack map[string]any
		requireOK(t, dec.Decode(&report))
		requireOK(t, dec.Decode(&ack))
		if report["event"] != "screen_share_queue_state" || report["inFlight"] != true || report["droppedSinceLast"] != float64(1) ||
			ack["event"] != "ok" || ack["cmd"] != "connect" || dec.Decode(&ack) != io.EOF || len(lanes) != 6 {
			t.Fatalf("unexpected retirement report or replacement ACK: %v / %v", report, ack)
		}
		requireOK(t, b.closeSession())
	})
}

func TestMediaQueueLimitAndRetirement(t *testing.T) {
	for _, tc := range []struct {
		name              string
		count, size, keep int
	}{
		{"normal-count", 25, 1, 24}, {"normal-bytes", 7, 64 * 1024, 6},
	} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var out bytes.Buffer
				var lanes []*gatedMediaLane
				b := newBridge(&out, bufferSink{io.Discard}, func(id string) Lane {
					l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
					l.onClose = func() { close(l.stopped) }
					lanes = append(lanes, l)
					return l
				})
				defer b.finishLosses()
				defer b.closeSession()
				c := command{Cmd: "connect", ConnectID: "same-id"}
				requireOK(t, b.connect(c))
				requireOK(t, b.enqueueMedia(b.current, "hold", []byte{0}))
				<-lanes[1].entered
				for n := 1; n <= tc.count; n++ {
					requireOK(t, b.enqueueMedia(b.current, "old-queued", bytes.Repeat([]byte{byte(n)}, tc.size)))
				}
				q := &b.current.media
				if !q.inFlight || len(q.waiting) != tc.keep || q.bytes != tc.keep*tc.size {
					t.Fatal("wrong waiting limits")
				}
				for i, item := range q.waiting {
					if item.payload[0] != byte(tc.count-tc.keep+i+1) {
						t.Fatal("did not evict oldest first")
					}
				}
				requireOK(t, b.setMediaPolicy(command{Cmd: "setScreenSharePolicy"}, true, nil, false))
				if w := b.mediaWindow.take(); w["queue_drops"] != int64(tc.count-tc.keep) || w["queue_depth"] != tc.keep || w["queue_mode"] != "catch_up_only" {
					t.Fatalf("overflow summary: %v", w)
				}
				out.Reset() // Old sender is held until connect closes its lane.
				requireOK(t, b.connect(c))
				if w := b.mediaWindow.take(); w["queue_drops"] != int64(tc.keep) || w["queue_depth"] != 0 || w["queue_mode"] != "normal" ||
					w["queue_enqueue_to_queue_dequeue_max_ms"] != int64(-1) {
					t.Fatalf("retirement summary: %v", w)
				}
				dec := json.NewDecoder(bytes.NewReader(out.Bytes()))
				var retired, ack map[string]any
				requireOK(t, dec.Decode(&retired))
				requireOK(t, dec.Decode(&ack))
				if retired["event"] != "screen_share_queue_state" || retired["droppedSinceLast"] != float64(tc.keep) ||
					retired["queueDepth"] != float64(0) || retired["queuedBytes"] != float64(0) || retired["inFlight"] != true ||
					retired["mode"] != "normal" || ack["event"] != "ok" || ack["cmd"] != "connect" || dec.Decode(&ack) != io.EOF ||
					lanes[1].closed != 1 || !slices.Equal(lanes[1].destinations, []string{"hold"}) {
					t.Fatal("retiring send published a callback or drained old frames into the successor")
				}
				if q := &b.current.media; q.catchUp || q.inFlight || len(q.waiting) != 0 || q.bytes != 0 {
					t.Fatal("successor inherited old queue")
				}
				requireOK(t, b.enqueueMedia(b.current, "survivor", []byte{42}))
				b.current.media.worker.Wait()
				if !slices.Equal(lanes[4].destinations, []string{"survivor"}) || !bytes.Contains(out.Bytes(), []byte("survivor")) {
					t.Fatal("new media lane did not send and publish")
				}
			})
		})
	}
}
