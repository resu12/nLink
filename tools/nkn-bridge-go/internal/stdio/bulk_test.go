package stdio

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"slices"
	"strings"
	"sync"
	"testing"
	"testing/synctest"
	"time"
)

type notReadyBulkLane struct {
	recordingLane
	outcomes []error
}

func (l *notReadyBulkLane) BeginSend(dst string, data []byte) (func() error, error) {
	l.recordingLane.BeginSend(dst, data)
	if dst == "retry" && len(l.sent) <= len(l.outcomes) {
		return nil, l.outcomes[len(l.sent)-1]
	}
	return nil, nil
}

func (b *bridge) checkBulkEntries(t *testing.T, lane *recordingLane, want int) {
	t.Helper()
	synctest.Wait()     // Complete any entries already admitted.
	b.lockPublication() // The next timer must pass this gate before admitting another.
	defer b.unlockPublication()
	if got := len(lane.sent); got != want {
		t.Fatalf("at %v: got %d SDK entries, want %d; destinations %v", time.Now(), got, want, lane.destinations)
	}
}

func TestBulkFirstRetryDeadlineAndRetirement(t *testing.T) {
	for _, action := range []string{"drain", "reconnect"} {
		t.Run(action, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var lanes []*notReadyBulkLane
				var out, diag bytes.Buffer
				b := newBridge(&out, bufferSink{&diag}, func(id string) Lane {
					l := &notReadyBulkLane{outcomes: []error{ErrBulkNotReady, errors.New("permanent rejection")}}
					lanes = append(lanes, l)
					return l
				})
				defer b.closeSession()
				connect := command{Cmd: "connect", ConnectID: "same-id"}
				requireOK(t, b.connect(connect))
				old := b.current
				requireOK(t, b.enableBulkQueue(old, command{}, 1, nil))
				requireOK(t, b.enqueueBulk(old, "retry", []byte{10, 255}))
				time.Sleep(99 * time.Millisecond)
				out.Reset()
				requireOK(t, b.enqueueBulk(old, "follower", []byte{0}))
				synctest.Wait()
				var waiting record
				requireOK(t, json.NewDecoder(&out).Decode(&waiting))
				if waiting["event"] != "bulk_queue_state" || waiting["transientNotReady"] != true ||
					waiting["transientNotReadyRemainingMs"] != float64(1) {
					t.Fatalf("at 99 ms the published backoff should have 1 ms remaining: %v", waiting)
				}
				if !slices.Equal(lanes[2].destinations, []string{"retry"}) || old.bulk.bytes != 3 || old.bulk.inFlight != 0 {
					t.Fatalf("enqueue bypassed backoff or lost the retry: %v / %+v", lanes[2].destinations, old.bulk.snapshot(0))
				}
				if action == "reconnect" {
					out.Reset()
					requireOK(t, b.connect(connect))
					var cleared record
					requireOK(t, json.NewDecoder(&out).Decode(&cleared))
					if cleared["event"] != "bulk_queue_state" || cleared["clearedSinceLast"] != float64(2) ||
						cleared["queuedBytes"] != float64(0) || cleared["transientNotReady"] != false || cleared["transientNotReadyRemainingMs"] != float64(0) {
						t.Fatalf("retry survived the clear: %v", cleared)
					}
					out.Reset()
					time.Sleep(100 * time.Millisecond)
					synctest.Wait()
					if out.Len() != 0 || len(lanes[2].sent) != 1 || len(lanes[5].sent) != 0 {
						t.Fatal("retired retry wrote or entered a lane after replacement")
					}
					requireOK(t, b.enableBulkQueue(b.current, command{}, 1, nil))
					requireOK(t, b.enqueueBulk(b.current, "survivor", nil))
					if !slices.Equal(lanes[5].destinations, []string{"survivor"}) {
						t.Fatal("replacement queue did not send")
					}
					return
				}
				time.Sleep(time.Millisecond - time.Nanosecond)
				b.checkBulkEntries(t, &lanes[2].recordingLane, 1)
				time.Sleep(time.Nanosecond)
				synctest.Wait()
				// A permanent rejection on retry must not loop or lose the follower.
				if !slices.Equal(lanes[2].destinations, []string{"retry", "retry", "follower"}) ||
					!bytes.Equal(lanes[2].sent[0], lanes[2].sent[1]) || old.bulk.inFlight != 0 || old.bulk.bytes != 0 ||
					strings.Count(diag.String(), "Bulk queue send failed:") != 1 {
					t.Fatalf("wrong first-retry boundary: %v / %q", lanes[2].destinations, diag.String())
				}
			})
		})
	}
}

func TestBulkSuccessiveRetriesResetBackoffAfterSuccess(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		lane := &notReadyBulkLane{outcomes: []error{ErrBulkNotReady, ErrBulkNotReady, nil, ErrBulkNotReady}}
		var diag bytes.Buffer
		b := newBridge(io.Discard, bufferSink{&diag}, func(id string) Lane {
			if id == "sequence-bulk" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "sequence"}))
		defer b.closeSession()
		s := b.current
		requireOK(t, b.enableBulkQueue(s, command{}, 1, nil))
		first, follower := []byte{0, 13, 255}, []byte{10, 128}
		requireOK(t, b.enqueueBulk(s, "retry", first))
		requireOK(t, b.enqueueBulk(s, "retry", follower))
		for _, step := range []struct {
			delay         time.Duration
			before, after int
		}{{100 * time.Millisecond, 1, 2}, {200 * time.Millisecond, 2, 4}, {100 * time.Millisecond, 4, 5}} {
			time.Sleep(step.delay - time.Nanosecond)
			b.checkBulkEntries(t, &lane.recordingLane, step.before)
			time.Sleep(time.Nanosecond)
			b.checkBulkEntries(t, &lane.recordingLane, step.after)
		}
		if !slices.EqualFunc(lane.sent, [][]byte{first, first, first, follower, follower}, bytes.Equal) ||
			len(s.bulk.waiting) != 0 || s.bulk.bytes != 0 || s.bulk.inFlight != 0 || s.bulk.inFlightBytes != 0 || diag.Len() != 0 {
			t.Fatalf("wrong retry sequence or final state: %v / %v / %q", lane.sent, s.bulk.snapshot(0), diag.String())
		}
	})
}

func TestBulkCappedRetryDeadlinesAndExhaustion(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		// 33 rejections of the original, then one of its follower, then success.
		lane := &notReadyBulkLane{outcomes: slices.Repeat([]error{ErrBulkNotReady}, 34)}
		var diag bytes.Buffer
		b := newBridge(io.Discard, bufferSink{&diag}, func(id string) Lane {
			if id == "capped-bulk" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "capped"}))
		defer b.closeSession()
		s := b.current
		requireOK(t, b.enableBulkQueue(s, command{}, 1, nil))
		exhausted, follower := []byte{0, 13, 255}, []byte{10, 128}
		requireOK(t, b.enqueueBulk(s, "retry", exhausted))
		requireOK(t, b.enqueueBulk(s, "retry", follower))
		checkDeadline := func(delay time.Duration, before, after int) {
			t.Helper()
			time.Sleep(delay - time.Nanosecond)
			b.checkBulkEntries(t, &lane.recordingLane, before)
			time.Sleep(time.Nanosecond)
			b.checkBulkEntries(t, &lane.recordingLane, after)
		}
		for retry := 1; retry <= 32; retry++ {
			delay := 750 * time.Millisecond
			if retry <= 3 {
				delay = (100 * time.Millisecond) << (retry - 1)
			}
			after := retry + 1
			if retry == 32 {
				after++ // Terminal rejection frees the one slot; the follower enters immediately.
			}
			checkDeadline(delay, retry, after)
		}
		checkDeadline(750*time.Millisecond, 34, 35)
		for i, payload := range lane.sent {
			want := exhausted
			if i >= 33 {
				want = follower
			}
			if !bytes.Equal(payload, want) {
				t.Fatalf("SDK entry %d: got %x, want %x", i+1, payload, want)
			}
		}
		if diag.String() != "Bulk queue send failed: send rejected.\n" || len(s.bulk.waiting) != 0 ||
			s.bulk.bytes != 0 || s.bulk.inFlight != 0 || s.bulk.inFlightBytes != 0 {
			t.Fatalf("wrong exhaustion result: %q / %v", diag.String(), s.bulk.snapshot(0))
		}
	})
}

// Hold each SDK completion independently; only successful completions echo.
type overlapBulkLane struct {
	recordingLane
	results map[string]chan error
}

func (l *overlapBulkLane) BeginSend(dst string, p []byte) (func() error, error) {
	l.recordingLane.BeginSend(dst, p)
	return func() error {
		err, ok := <-l.results[dst]
		if !ok {
			return io.ErrClosedPipe
		}
		if err != nil {
			return err
		}
		return l.message(dst, "", p)
	}, nil
}

func newOverlapBulkTest(t *testing.T, output io.Writer, diag *bytes.Buffer) (*bridge, *overlapBulkLane) {
	t.Helper()
	lane := &overlapBulkLane{results: map[string]chan error{
		"retry": make(chan error, 1), "success": make(chan error, 1), "follower": make(chan error, 1),
	}}
	lane.onClose = func() {
		for _, ch := range lane.results {
			close(ch)
		}
	}
	b := newBridge(output, bufferSink{diag}, func(id string) Lane {
		if id == "overlap-bulk" {
			return lane
		}
		return &recordingLane{}
	})
	requireOK(t, b.connect(command{Identifier: "overlap"}))
	requireOK(t, b.enableBulkQueue(b.current, command{}, 2, nil))
	return b, lane
}

func TestBulkInterEnqueueGapsAreLocalToEachWindow(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var windows bytes.Buffer
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"event":"bridge_bulk_send_summary"`)) {
				return windows.Write(p)
			}
			return len(p), nil
		}), bufferSink{io.Discard}, func(string) Lane { return &recordingLane{} })
		defer b.closeSession()
		requireOK(t, b.connect(command{Cmd: "connect", Identifier: "gaps"}))
		send := func(i byte) {
			t.Helper()
			requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(sendFrameTo("loopback.fixture", []byte{i})))))
			synctest.Wait()
		}
		check := func(frames, p95, maxGap float64) {
			t.Helper()
			synctest.Wait()
			var w record
			requireOK(t, json.Unmarshal(b.takePublished(&windows), &w))
			if w["frames_enqueued"] != frames || w["frames_sent"] != frames ||
				w["inter_enqueue_gap_p95_ms"] != p95 || w["inter_enqueue_gap_max_ms"] != maxGap {
				t.Fatalf("unexpected bulk window: %v", w)
			}
		}
		send(0)
		for i := byte(1); i <= 20; i++ {
			if i == 1 {
				time.Sleep(100 * time.Millisecond)
			} else {
				time.Sleep(10 * time.Millisecond)
			}
			send(i)
		}
		time.Sleep(bulkSampleWindow - 290*time.Millisecond)
		check(21, 10, 100)
		time.Sleep(10 * time.Millisecond)
		send(21)
		time.Sleep(bulkSampleWindow - 10*time.Millisecond)
		check(1, -1, -1)
	})
}

func TestBulkFrameIngressAndDequeueToSendStart(t *testing.T) {
	for _, tc := range []struct {
		name                     string
		ingressDelay, startDelay time.Duration
	}{{"immediate", 0, 0}, {"publicationLock", 50 * time.Millisecond, 0}, {"dequeueWrite", 0, 50 * time.Millisecond}} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var windows bytes.Buffer
				lane := &recordingLane{} // BeginSend records the payload and completes inline.
				var reservations, entriesAtDequeue int
				b := newBridge(writeFunc(func(p []byte) (int, error) {
					if bytes.Contains(p, []byte(`"event":"bridge_bulk_send_summary"`)) {
						return windows.Write(p)
					}
					// This snapshot is written after dequeue, before the reservation reaches the SDK starter.
					if bytes.Contains(p, []byte(`"event":"bulk_queue_state"`)) &&
						bytes.Contains(p, []byte(`"inFlight":1`)) && bytes.Contains(p, []byte(`"queueDepth":0`)) {
						reservations++
						entriesAtDequeue = len(lane.sent)
						time.Sleep(tc.startDelay)
					}
					return len(p), nil
				}), bufferSink{io.Discard}, func(id string) Lane {
					if id == "start-delay-bulk" {
						return lane
					}
					return &recordingLane{}
				})
				defer b.closeSession()
				requireOK(t, b.connect(command{Cmd: "connect", Identifier: "start-delay"}))
				requireOK(t, b.enableBulkQueue(b.current, command{}, 1, nil))
				synctest.Wait() // Anchor the sampler before the gate advances virtual time.
				r, w := io.Pipe()
				defer w.Close()
				done := make(chan error, 1)
				go func() {
					defer r.Close()
					done <- b.readSend(bufio.NewReader(r))
				}()
				frame := sendFrameTo("loopback.fixture", []byte{7})
				_, err := w.Write(frame[:len(frame)-1])
				requireOK(t, err)
				synctest.Wait()
				const assemblyDelay = 25 * time.Millisecond
				time.Sleep(assemblyDelay) // Before validation: never part of a timing sample.
				if tc.ingressDelay > 0 {
					b.lockPublication()
				}
				_, err = w.Write(frame[len(frame)-1:])
				synctest.Wait()
				if tc.ingressDelay > 0 {
					// The last byte was consumed and readSend is waiting to enqueue.
					premature := b.current.bulk.counts.enqueued != 0 || len(lane.sent) != 0
					time.Sleep(tc.ingressDelay)
					b.unlockPublication()
					if premature {
						t.Fatal("bulk enqueue or send bypassed the held publication lock")
					}
				}
				requireOK(t, err)
				requireOK(t, <-done)
				synctest.Wait()
				if reservations != 1 || entriesAtDequeue != 0 || len(lane.sent) != 1 || !bytes.Equal(lane.sent[0], []byte{7}) {
					t.Fatalf("expected one dequeue before one SDK entry: reservations=%d, prior entries=%d, sent=%x", reservations, entriesAtDequeue, lane.sent)
				}
				check := func(frames, ingressDelay, waitAndSend, startDelay float64) {
					t.Helper()
					synctest.Wait()
					var w record
					requireOK(t, json.Unmarshal(b.takePublished(&windows), &w))
					if w["frames_enqueued"] != frames || w["frames_sent"] != frames {
						t.Fatalf("unexpected frame counts: %v", w)
					}
					for _, suffix := range []string{"avg_ms", "median_ms", "p95_ms", "max_ms"} {
						if w["binary_send_frame_observed_to_queue_enqueue_"+suffix] != ingressDelay ||
							w["queue_enqueue_to_queue_dequeue_"+suffix] != waitAndSend ||
							w["queue_dequeue_to_bulk_send_started_"+suffix] != startDelay ||
							w["bulk_send_started_to_bulk_send_resolved_"+suffix] != waitAndSend {
							t.Fatalf("unexpected %s timing: %v", suffix, w)
						}
					}
				}
				time.Sleep(bulkSampleWindow - assemblyDelay - tc.ingressDelay - tc.startDelay)
				check(1, float64(tc.ingressDelay.Milliseconds()), 0, float64(tc.startDelay.Milliseconds()))
				time.Sleep(bulkSampleWindow)
				check(0, -1, -1, -1)
			})
		})
	}
}

func TestBulkQueueWaitAndSendDurationAreSeparate(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var windows, diag bytes.Buffer
		b, lane := newOverlapBulkTest(t, writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"event":"bridge_bulk_send_summary"`)) {
				return windows.Write(p)
			}
			return len(p), nil
		}), &diag)
		defer b.closeSession()
		requireOK(t, b.enableBulkQueue(b.current, command{}, 1, nil))
		requireOK(t, b.enqueueBulk(b.current, "success", []byte{1}))
		requireOK(t, b.enqueueBulk(b.current, "follower", []byte{2}))
		synctest.Wait()
		if !slices.Equal(lane.destinations, []string{"success"}) || len(b.current.bulk.waiting) != 1 {
			t.Fatalf("expected only the first send to start; got %v", lane.destinations)
		}
		time.Sleep(100 * time.Millisecond)
		lane.results["success"] <- nil
		synctest.Wait()
		if !slices.Equal(lane.destinations, []string{"success", "follower"}) ||
			!slices.Equal(b.current.bulk.queueWaitMs, []int64{0, 100}) {
			t.Fatalf("expected both waits at dequeue, before follower completion: %v, %v", lane.destinations, b.current.bulk.queueWaitMs)
		}
		time.Sleep(250 * time.Millisecond)
		lane.results["follower"] <- nil
		synctest.Wait()
		b.lockPublication()
		durations := slices.Clone(b.current.bulk.sendDurationMs)
		b.unlockPublication()
		if !slices.Equal(durations, []int64{100, 250}) {
			t.Fatalf("expected one send duration per completion: %v", durations)
		}
		check := func(frames, avg, median, p95, maxWait, sendAvgMedian, sendP95Max float64) {
			t.Helper()
			synctest.Wait()
			var w record
			requireOK(t, json.Unmarshal(b.takePublished(&windows), &w))
			if w["frames_enqueued"] != frames || w["frames_sent"] != frames ||
				w["queue_enqueue_to_queue_dequeue_avg_ms"] != avg || w["queue_enqueue_to_queue_dequeue_median_ms"] != median ||
				w["queue_enqueue_to_queue_dequeue_p95_ms"] != p95 || w["queue_enqueue_to_queue_dequeue_max_ms"] != maxWait ||
				w["bulk_send_started_to_bulk_send_resolved_avg_ms"] != sendAvgMedian || w["bulk_send_started_to_bulk_send_resolved_median_ms"] != sendAvgMedian ||
				w["bulk_send_started_to_bulk_send_resolved_p95_ms"] != sendP95Max || w["bulk_send_started_to_bulk_send_resolved_max_ms"] != sendP95Max ||
				w["send_p95_ms"] != sendP95Max || w["send_max_ms"] != sendP95Max {
				t.Fatalf("unexpected bulk timing summary: %v", w)
			}
		}
		time.Sleep(bulkSampleWindow - 350*time.Millisecond)
		check(2, 50, 50, 100, 100, 175, 250)
		time.Sleep(bulkSampleWindow)
		check(0, -1, -1, -1, -1, -1, -1)
	})
}

func TestBulkWindowPeaksFollowHeldSendsAcrossTicks(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var windows, diag bytes.Buffer
		b, lane := newOverlapBulkTest(t, writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"event":"bridge_bulk_send_summary"`)) {
				return windows.Write(p)
			}
			return len(p), nil
		}), &diag)
		defer b.closeSession()
		nextWindow := func(current, currentBytes, peak, peakBytes, utilization, idleSlots, saturation float64) {
			t.Helper()
			synctest.Wait()
			time.Sleep(bulkSampleWindow)
			synctest.Wait()
			var w record
			requireOK(t, json.Unmarshal(b.takePublished(&windows), &w))
			if w["in_flight"] != current || w["in_flight_bytes"] != currentBytes ||
				w["in_flight_max"] != peak || w["in_flight_bytes_max"] != peakBytes ||
				w["worker_utilization_percent"] != utilization || w["worker_idle_slot_samples"] != idleSlots ||
				w["worker_saturation_percent"] != saturation {
				t.Fatalf("unexpected occupancy window: %v", w)
			}
		}
		requireOK(t, b.enqueueBulk(b.current, "success", []byte{1, 2, 3}))
		requireOK(t, b.enqueueBulk(b.current, "retry", []byte{4, 5, 6, 7, 8}))
		nextWindow(2, 8, 2, 8, 83, 1, 67)   // Sample occupancies: 1, 2, 2.
		nextWindow(2, 8, 2, 8, 100, 0, 100) // No transitions; Node samples current occupancy at the tick.
		lane.results["success"] <- nil
		synctest.Wait()
		lane.results["retry"] <- nil
		nextWindow(0, 0, 1, 5, 17, 5, 0) // First observed transition in this window left the five-byte send held.
		nextWindow(0, 0, 0, 0, 0, 2, 0)

		requireOK(t, b.enqueueBulk(b.current, "success", []byte{1, 2, 3}))
		requireOK(t, b.enqueueBulk(b.current, "retry", []byte{4, 5, 6, 7, 8}))
		requireOK(t, b.enableBulkQueue(b.current, command{}, 1, nil))
		// Slots at each observation: 2, 2, 1. Utilization uses the final limit and is capped at 100%.
		nextWindow(2, 8, 2, 8, 100, 1, 67)
	})
}

func TestConfiguredBulkQueueReportsQuietTicksButNotEmptyRetirement(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		b := newBridge(&out, bufferSink{&diag}, func(string) Lane { return &recordingLane{} })
		requireOK(t, b.connect(command{Identifier: "quiet"}))
		defer b.closeSession()
		check := func(want int) {
			t.Helper()
			synctest.Wait()
			b.lockPublication()
			defer b.unlockPublication()
			if n := bytes.Count(out.Bytes(), []byte(`"event":"bridge_bulk_send_summary"`)); n != want {
				t.Fatalf("got %d bulk summaries, want %d", n, want)
			}
		}
		requireOK(t, b.enableBulkQueue(b.current, command{}, 1, nil))
		check(0)
		for i := 1; i <= 2; i++ {
			time.Sleep(1999 * time.Millisecond)
			check(i - 1)
			time.Sleep(time.Millisecond)
			check(i)
		}
		requireOK(t, b.connect(command{Identifier: "unconfigured"}))
		check(2) // No empty retirement flush.
		time.Sleep(2 * time.Second)
		check(2) // Neither the retired sampler nor an unconfigured successor emits.
	})
}

func TestBulkReconnectPreservesCompletedFrameExactlyOnce(t *testing.T) {
	for _, tc := range []struct {
		name    string
		sampled bool
	}{{"before-tick", false}, {"after-tick", true}} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var events, diag bytes.Buffer
				b, lane := newOverlapBulkTest(t, writeFunc(func(p []byte) (int, error) {
					if p[0] == 0 {
						return len(p), nil
					} // Only decode JSON records below.
					return events.Write(p)
				}), &diag)
				defer b.closeSession()
				s := b.current
				requireOK(t, b.enableBulkQueue(s, command{}, 1, nil))
				requireOK(t, b.enqueueBulk(s, "success", []byte{1}))
				lane.results["success"] <- nil
				synctest.Wait()
				requireOK(t, b.enqueueBulk(s, "retry", []byte{2}))    // Held until Close.
				requireOK(t, b.enqueueBulk(s, "follower", []byte{3})) // Waiting, never admitted.
				requireOK(t, b.enqueueBulk(s, "follower", []byte{4}))
				synctest.Wait()
				if tc.sampled {
					time.Sleep(2 * time.Second)
					synctest.Wait()
				}
				marker := []byte(`"event":"bridge_bulk_send_summary"`)
				if bytes.Contains(events.Bytes(), marker) != tc.sampled {
					t.Fatal("reconnect did not start on the intended side of the sampling tick")
				}
				requireOK(t, b.connect(command{Identifier: "replacement"}))
				idleStart := events.Len()
				time.Sleep(2 * bulkSampleWindow)
				synctest.Wait()
				if b.current.bulk != nil || events.Len() != idleStart {
					t.Fatalf("unused replacement produced bulk activity: %s", events.Bytes()[idleStart:])
				}
				type window struct{ enqueued, sent, clears, waiting, inFlight float64 }
				want := []window{{enqueued: 4, sent: 1, clears: 2}}
				if tc.sampled {
					// Enqueues and completion were sampled; only the new clears justify a retirement flush.
					want = []window{{enqueued: 4, sent: 1, waiting: 2, inFlight: 1}, {clears: 2}}
				}
				for dec := json.NewDecoder(&events); ; {
					var r record
					err := dec.Decode(&r)
					if err == io.EOF {
						break
					}
					requireOK(t, err)
					if r["event"] != "bridge_bulk_send_summary" {
						continue
					}
					if len(want) == 0 {
						t.Fatalf("extra bulk summary: %v", r)
					}
					w := want[0]
					want = want[1:]
					if r["frames_enqueued"] != w.enqueued || r["queue_clears"] != w.clears ||
						r["payload_bytes_enqueued"] != w.enqueued || r["payload_bytes_sent"] != w.sent ||
						r["sample_window_ms"] != float64(2000) || r["payload_bytes_enqueued_per_second"] != w.enqueued/2 ||
						r["payload_bytes_per_second"] != w.sent || // One sent byte over two seconds rounds to one.
						r["queue_depth"] != w.waiting || r["queued_bytes"] != w.waiting ||
						r["in_flight"] != w.inFlight || r["in_flight_bytes"] != w.inFlight ||
						r["frames_sent"] != w.sent || r["send_mode_fanout_frames"] != w.sent ||
						r["send_failures"] != float64(0) || r["send_mode"] != "fanout" || r["configured_concurrency"] != float64(1) {
						t.Fatalf("wrong retirement counts or policy: %v", r)
					}
				}
				if len(want) != 0 {
					t.Fatalf("missing bulk summaries: %+v", want)
				}
				if !slices.Equal(lane.destinations, []string{"success", "retry"}) {
					t.Fatalf("cleared send entered the old SDK: %v", lane.destinations)
				}
			})
		})
	}
}

func TestBulkReconnectCountsSuccessSettledAcrossRetirement(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var events, diag bytes.Buffer
		echoStarted, releaseEcho := make(chan struct{}), make(chan struct{})
		b, lane := newOverlapBulkTest(t, writeFunc(func(p []byte) (int, error) {
			if p[0] == 0 {
				close(echoStarted)
				<-releaseEcho
				return len(p), nil
			}
			return events.Write(p)
		}), &diag)
		defer b.closeSession()
		old := b.current
		requireOK(t, b.enqueueBulk(old, "success", []byte{1}))
		requireOK(t, b.enqueueBulk(old, "retry", []byte{2}))    // Held until Close.
		requireOK(t, b.enqueueBulk(old, "follower", []byte{3})) // Never entered.
		lane.results["success"] <- nil
		<-echoStarted // The SDK echo holds the publication lock.
		reconnected := make(chan error, 1)
		go func() { reconnected <- b.connect(command{Identifier: "replacement"}) }()
		synctest.Wait() // Reconnect is queued for that lock before finishBulk.
		close(releaseEcho)
		requireOK(t, <-reconnected)

		summaries := 0
		for dec := json.NewDecoder(&events); ; {
			var r record
			err := dec.Decode(&r)
			if err == io.EOF {
				break
			}
			requireOK(t, err)
			if r["event"] == "bridge_bulk_send_summary" {
				summaries++
				if r["frames_enqueued"] != float64(3) || r["frames_sent"] != float64(1) ||
					r["effective_concurrency"] != float64(2) || r["oldest_queued_age_ms"] != float64(0) ||
					r["payload_bytes_enqueued"] != float64(3) || r["payload_bytes_sent"] != float64(1) ||
					r["send_mode_fanout_frames"] != float64(1) || r["send_failures"] != float64(0) {
					t.Fatalf("wrong counts for released, held and waiting frames: %v", r)
				}
			}
		}
		if summaries != 1 || !slices.Equal(lane.destinations, []string{"success", "retry"}) || diag.Len() != 0 {
			t.Fatalf("retired queue: summaries=%d SDK entries=%v diagnostics=%q", summaries, lane.destinations, &diag)
		}
	})
}

func TestBulkOverlappingSuccessAdmitsRetryBeforeFollowerAndOldTimerDoesNotResend(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var events, echoes, diag bytes.Buffer
		b, lane := newOverlapBulkTest(t, writeFunc(func(p []byte) (int, error) {
			if p[0] == 0 {
				return echoes.Write(p)
			}
			return events.Write(p)
		}), &diag)
		defer b.closeSession()
		s := b.current
		retry, success, follower := []byte{0, 13, 255}, []byte{7}, []byte{10, 128}
		requireOK(t, b.enqueueBulk(s, "retry", retry))
		requireOK(t, b.enqueueBulk(s, "success", success))
		requireOK(t, b.enqueueBulk(s, "follower", follower))
		finish := func(dst string, outcome error) {
			lane.results[dst] <- outcome
			synctest.Wait()
		}
		events.Reset()
		finish("retry", ErrBulkNotReady)
		wantRetry, _ := json.Marshal(record{"event": "bulk_transient_not_ready", "attempt": 1, "backoff_ms": 100, "queue_depth": 2, "in_flight": 2})
		if !bytes.HasPrefix(events.Bytes(), wantRetry) || !slices.Equal(lane.destinations, []string{"retry", "success"}) ||
			len(s.bulk.waiting) != 2 || s.bulk.bytes != 5 || s.bulk.inFlight != 1 || s.bulk.inFlightBytes != 1 ||
			time.Until(s.bulk.retryAt) != 100*time.Millisecond {
			t.Fatalf("first rejection: SDK entries=%v, queue=%v, diagnostics=%q", lane.destinations, s.bulk.snapshot(0), diag.String())
		}
		finish("success", nil) // Still at the rejection instant.
		if !slices.Equal(lane.destinations, []string{"retry", "success", "retry", "follower"}) ||
			!slices.EqualFunc(lane.sent, [][]byte{retry, success, retry, follower}, bytes.Equal) ||
			len(s.bulk.waiting) != 0 || s.bulk.bytes != 0 || s.bulk.inFlight != 2 || s.bulk.inFlightBytes != 5 ||
			!s.bulk.retryAt.IsZero() || s.bulk.backoff != 0 {
			t.Fatalf("overlapping success did not clear backoff and refill in order: %v / %v", lane.destinations, s.bulk.snapshot(0))
		}
		b.takePublished(&events)
		time.Sleep(100*time.Millisecond - time.Nanosecond)
		synctest.Wait()
		if early := b.takePublished(&events); len(early) != 0 {
			t.Fatalf("early wake: %s", early)
		}
		time.Sleep(time.Nanosecond)
		synctest.Wait()
		wantWake, _ := json.Marshal(s.bulk.snapshot(0))
		if !bytes.Equal(events.Bytes(), append(wantWake, '\n')) || len(lane.sent) != 4 {
			t.Fatalf("old deadline: SDK entries=%v, output=%q", lane.destinations, &events)
		}
		finish("retry", nil)
		finish("follower", nil)
		if len(s.bulk.frameToEnqueueMs) != 3 {
			t.Fatalf("three frames should produce three ingress samples despite the retry: %v", s.bulk.frameToEnqueueMs)
		}
		if !slices.Equal(s.bulk.sendDurationMs, []int64{0, 0, 100, 100}) {
			t.Fatalf("expected a separate duration for the rejected attempt and its retry: %v", s.bulk.sendDurationMs)
		}
		var wantEchoes bytes.Buffer
		requireOK(t, writeMessage(&wantEchoes, 2, "success", "", success, 0))
		requireOK(t, writeMessage(&wantEchoes, 2, "retry", "", retry, 0))
		requireOK(t, writeMessage(&wantEchoes, 2, "follower", "", follower, 0))
		if !bytes.Equal(echoes.Bytes(), wantEchoes.Bytes()) || len(lane.sent) != 4 || len(s.bulk.waiting) != 0 ||
			s.bulk.bytes != 0 || s.bulk.inFlight != 0 || s.bulk.inFlightBytes != 0 || diag.Len() != 0 {
			t.Fatalf("wrong echoes or final queue: %x / %v / %q", echoes.Bytes(), s.bulk.snapshot(0), &diag)
		}
	})
}

func TestBulkRetryWakeSurvivesBlockedStdout(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		blocked, resume := make(chan struct{}), make(chan struct{})
		b, lane := newOverlapBulkTest(t, writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"event":"bulk_transient_not_ready"`)) {
				close(blocked)
				<-resume
			}
			return out.Write(p)
		}), &diag)
		defer b.closeSession()
		unblock := sync.OnceFunc(func() { close(resume) })
		defer unblock()
		s := b.current
		retry, held := []byte{0, 13, 255}, []byte{7}
		requireOK(t, b.enqueueBulk(s, "retry", retry))
		requireOK(t, b.enqueueBulk(s, "success", held))
		out.Reset() // Exclude the original slot reservations.
		lane.results["retry"] <- ErrBulkNotReady
		synctest.Wait()
		select {
		case <-blocked:
		default:
			t.Fatal("retry publication did not reach the stdout gate")
		}
		time.Sleep(101 * time.Millisecond) // The writer still owns publication past the 100 ms deadline.
		synctest.Wait()
		if out.Len() != 0 || len(lane.sent) != 2 {
			t.Fatal("a write or SDK entry bypassed the blocked retry publication")
		}
		unblock()
		synctest.Wait()
		if !slices.Equal(lane.destinations, []string{"retry", "success", "retry"}) ||
			!slices.EqualFunc(lane.sent, [][]byte{retry, held, retry}, bytes.Equal) || diag.Len() != 0 {
			t.Fatalf("wrong SDK entries after unblock: %v / %v / %q", lane.destinations, lane.sent, &diag)
		}
		full, err := json.Marshal(s.bulk.snapshot(0))
		requireOK(t, err)
		if n := bytes.Count(out.Bytes(), append(full, '\n')); n != 2 {
			t.Fatalf("got %d full-slot snapshots after unblock, want 2 (retry admission and separate timer wake)", n)
		}
	})
}

func TestBulkOldRetryWakeRespectsExtendedBackoff(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var events, diag bytes.Buffer
		b, lane := newOverlapBulkTest(t, &events, &diag)
		defer b.closeSession()
		s := b.current
		requireOK(t, b.enqueueBulk(s, "retry", []byte{1}))
		requireOK(t, b.enqueueBulk(s, "follower", []byte{2}))
		checkBackoff := func(delay, depth, active int) {
			t.Helper()
			want, err := json.Marshal(record{"event": "bulk_transient_not_ready", "attempt": 1,
				"backoff_ms": delay, "queue_depth": depth, "in_flight": active})
			requireOK(t, err)
			got := b.takePublished(&events)
			if !bytes.HasPrefix(got, append(want, '\n')) {
				t.Fatalf("missing backoff record %s: %s", want, got)
			}
		}
		events.Reset()
		lane.results["retry"] <- ErrBulkNotReady // Wake due at 100 ms.
		synctest.Wait()
		checkBackoff(100, 1, 2)
		time.Sleep(50 * time.Millisecond)
		lane.results["follower"] <- ErrBulkNotReady // Updated hold expires at 250 ms.
		synctest.Wait()
		checkBackoff(200, 2, 1)
		time.Sleep(50 * time.Millisecond)
		synctest.Wait()
		wakes := bytes.Count(events.Bytes(), []byte(`"event":"bulk_queue_state"`))
		if wakes == 0 || bytes.Count(events.Bytes(), []byte(`"transientNotReadyRemainingMs":150`)) != wakes || len(lane.sent) != 2 {
			t.Fatalf("old wake ignored or bypassed the updated hold: %v / %s", lane.destinations, &events)
		}
		t.Logf("at 100 ms: %d queue snapshot(s), 150 ms remaining, no retry entered", wakes)
		time.Sleep(150*time.Millisecond - time.Nanosecond)
		b.checkBulkEntries(t, &lane.recordingLane, 2)
		time.Sleep(time.Nanosecond)
		synctest.Wait()
		if !slices.Equal(lane.destinations, []string{"retry", "follower", "follower", "retry"}) || diag.Len() != 0 {
			t.Fatalf("missing or duplicate retry at updated deadline: %v / %q", lane.destinations, &diag)
		}
	})
}

// Delay the first send before it claims the shared destination, not after.
type contendedBulkLane struct {
	recordingLane
	firstEntered, allowFirst, finish chan struct{}
	claim                            chan byte
}

func (l *contendedBulkLane) BeginSend(dst string, data []byte) (func() error, error) {
	if data[0] == 1 {
		close(l.firstEntered)
		<-l.allowFirst
	}
	select {
	case l.claim <- data[0]:
		return func() error { <-l.finish; return nil }, nil
	default:
		return nil, errors.New("destination already held")
	}
}

func TestBulkSDKEntryFirstPayloadClaimsSharedDestination(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		lane := &contendedBulkLane{firstEntered: make(chan struct{}), allowFirst: make(chan struct{}),
			finish: make(chan struct{}), claim: make(chan byte, 1)}
		var diag bytes.Buffer
		b := newBridge(io.Discard, bufferSink{&diag}, func(id string) Lane {
			if id == "ordered-bulk" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "ordered"}))
		defer b.closeSession()
		requireOK(t, b.enableBulkQueue(b.current, command{}, 2, nil))
		first, second := make(chan error, 1), make(chan error, 1)
		go func() { first <- b.enqueueBulk(b.current, "same", []byte{1}) }()
		<-lane.firstEntered
		go func() { second <- b.enqueueBulk(b.current, "same", []byte{2}) }()
		synctest.Wait()
		if len(first) != 0 || len(second) != 0 {
			t.Error("enqueue returned before the eligible send entered the lane; the next stdin command can overtake it")
		}
		close(lane.allowFirst)
		synctest.Wait() // Both admissions settled; the winning payload is still held.
		if len(first) != 1 || len(second) != 1 {
			t.Error("enqueue waited for completion instead of lane entry")
		}
		close(lane.finish)
		synctest.Wait()
		requireOK(t, <-first)
		requireOK(t, <-second)
		if got := <-lane.claim; got != 1 {
			t.Fatalf("later payload claimed the shared destination: got %d, want 1", got)
		}
		if diag.String() != "Bulk queue send failed: send rejected.\n" || b.current.bulk.inFlight != 0 {
			t.Fatalf("expected one rejected duplicate and a drained queue: %q / %d", diag.String(), b.current.bulk.inFlight)
		}
	})
}

func TestBulkEntryWaitReturnsStdoutFailureForUnstartedReservation(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		lane := &contendedBulkLane{firstEntered: make(chan struct{}), allowFirst: make(chan struct{}),
			finish: make(chan struct{}), claim: make(chan byte, 1)}
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte("break-stdout")) {
				return 0, io.ErrClosedPipe
			}
			return len(p), nil
		}), bufferSink{io.Discard}, func(id string) Lane {
			if id == "ordered-bulk" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "ordered"}))
		defer b.closeSession()
		requireOK(t, b.enableBulkQueue(b.current, command{}, 2, nil))
		first, second := make(chan error, 1), make(chan error, 1)
		go func() { first <- b.enqueueBulk(b.current, "same", []byte{1}) }()
		<-lane.firstEntered
		go func() { second <- b.enqueueBulk(b.current, "same", []byte{2}) }()
		synctest.Wait()
		err := b.emit(record{"event": "break-stdout"})
		synctest.Wait()
		if len(first) != 1 || len(second) != 1 {
			t.Error("entry waiters did not return on stdout failure while BeginSend was still blocked")
		}
		close(lane.allowFirst)
		close(lane.finish)
		synctest.Wait()
		if !errors.Is(err, io.ErrClosedPipe) || len(first) != 1 || len(second) != 1 {
			t.Fatalf("output failure did not release both entry waiters: %v, %d/%d", err, len(first), len(second))
		}
		for _, result := range []error{<-first, <-second} {
			if !errors.Is(result, io.ErrClosedPipe) {
				t.Fatalf("entry waiter lost the stdout error: %v", result)
			}
		}
	})
}

type blockedEntryOnFailureLane struct {
	recordingLane
	entered, stopped chan struct{}
	failed           chan error
}

func (l *blockedEntryOnFailureLane) BeginSend(dst string, payload []byte) (func() error, error) {
	if dst == "first" {
		return func() error {
			<-l.entered
			err := l.message(dst, "", payload)
			l.failed <- err
			return err
		}, nil
	}
	close(l.entered)
	<-l.stopped // Only normal lane retirement interrupts this admission.
	return nil, errors.New("lane closed")
}

func TestRunStdoutFailureInterruptsBlockedBulkEntry(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		in, input := io.Pipe()
		defer input.Close()
		lane := &blockedEntryOnFailureLane{entered: make(chan struct{}), stopped: make(chan struct{}), failed: make(chan error, 1)}
		lane.onClose = sync.OnceFunc(func() { close(lane.stopped) })
		done := make(chan error, 1)
		go func() {
			done <- Run(in, writeFunc(func(p []byte) (int, error) {
				if p[0] == 0 {
					return 0, io.ErrClosedPipe
				}
				return len(p), nil
			}), bufferSink{io.Discard}, func(id string) Lane {
				if id == "ordered-bulk" {
					return lane
				}
				return &recordingLane{}
			})
		}()
		stream := []byte("{\"cmd\":\"connect\",\"identifier\":\"ordered\"}\n{\"cmd\":\"setBulkSendPolicy\",\"mode\":\"fanout\",\"concurrency\":2}\n")
		stream = append(stream, sendFrameTo("first", []byte{1})...)
		_, err := input.Write(append(stream, sendFrameTo("blocked", []byte{2})...))
		requireOK(t, err)
		failed := <-lane.failed
		synctest.Wait()
		select {
		case err = <-done:
		default:
			t.Error("Run could not retire the blocked lane after its other send lost stdout")
			lane.onClose() // Rescue a failed test only; never part of the success path.
			err = <-done
		}
		if err != failed || !errors.Is(err, io.ErrClosedPipe) || lane.closed != 1 {
			t.Fatalf("expected original stdout error and one lane close, got %v / %v / %d", err, failed, lane.closed)
		}
	})
}

// The sampler resets counts on its next tick even if no more frames arrive.
func (b *bridge) bulkCounts() bulkSendCounts {
	b.lockPublication()
	defer b.unlockPublication()
	return b.current.bulk.counts
}

func TestDefaultBulkStartsOnFirstValidFrameAndUnusedReconnectStaysQuiet(t *testing.T) {
	t.Setenv("NLINK_NKN_BULK_SEND_MODE", "")
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		b := newBridge(&out, bufferSink{&diag}, func(string) Lane { return &recordingLane{} })
		defer b.closeSession()
		connect := command{Cmd: "connect", Identifier: "default"}
		requireOK(t, b.connect(connect))
		requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(sendFrameTo(" ", []byte{1})))))
		time.Sleep(2 * bulkSampleWindow)
		synctest.Wait()
		requireOK(t, b.connect(connect))
		time.Sleep(bulkSampleWindow)
		synctest.Wait()
		if b.current.bulk != nil || bytes.Contains(out.Bytes(), []byte("bulk_queue_state")) ||
			bytes.Contains(out.Bytes(), []byte("bridge_bulk_send_summary")) {
			t.Fatalf("unused connection or its replacement reported bulk activity: %s", &out)
		}
		requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(sendFrameTo("first", []byte{2})))))
		synctest.Wait()
		if q := b.current.bulk; q == nil || q.concurrency != 4 || q.selection != nil ||
			b.bulkCounts() != (bulkSendCounts{enqueued: 1, fanout: 1, payloadBytesEnqueued: 1, payloadBytesSent: 1}) {
			t.Fatalf("first valid frame did not use default fanout: %+v", q)
		}
		time.Sleep(bulkSampleWindow)
		synctest.Wait()
		requireOK(t, b.connect(connect))
		time.Sleep(2 * bulkSampleWindow)
		synctest.Wait()
		if b.current.bulk != nil || bytes.Count(out.Bytes(), []byte(`"event":"bridge_bulk_send_summary"`)) != 1 ||
			bytes.Contains(out.Bytes(), []byte("setBulkSendPolicy")) {
			t.Fatalf("unexpected sampler, retirement flush or policy ACK: %s", &out)
		}
	})
}

func TestConnectBulkConcurrencyKeepsUnusedReplacementQuiet(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out bytes.Buffer
		b := newBridge(&out, bufferSink{io.Discard}, func(string) Lane { return &recordingLane{} })
		defer b.closeSession()
		_, err := b.dispatch([]byte(`{"cmd":"connect","identifier":"same","bulkSendConcurrency":2,"BulkSendConcurrency":8}`))
		requireOK(t, err)
		before := out.Len()
		time.Sleep(2 * bulkSampleWindow)
		synctest.Wait()
		if b.current.bulk != nil || out.Len() != before {
			t.Fatal("connect-time override started a queue or sampler before the first frame")
		}
		requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(sendFrameTo("first", []byte{1})))))
		synctest.Wait()
		if q := b.current.bulk; q == nil || q.concurrency != 2 || b.bulkCounts().fanout != 1 {
			t.Fatalf("first bulk frame did not use the exact-key override: %+v", q)
		}
		time.Sleep(bulkSampleWindow)
		synctest.Wait()
		marker := []byte(`"event":"bridge_bulk_send_summary"`)
		if bytes.Count(out.Bytes(), marker) != 1 {
			t.Fatal("expected one sampled window before reconnect")
		}
		_, err = b.dispatch([]byte(`{"cmd":"connect","identifier":"same"}`))
		requireOK(t, err)
		before = out.Len()
		time.Sleep(2 * bulkSampleWindow)
		synctest.Wait()
		if b.current.bulk != nil || b.current.connectBulkSlots != 4 || out.Len() != before || bytes.Count(out.Bytes(), marker) != 1 {
			t.Fatal("plain reconnect inherited the override, flushed an empty window, or emitted while unused")
		}
	})
}

func TestConnectSingleModeIsCapturedWithoutStartingSampler(t *testing.T) {
	checkConnectModeIsCapturedWithoutStartingSampler(t, "single", " SINGLE-CLIENT ")
}

func TestConnectRoundRobinModeIsCapturedWithoutStartingSampler(t *testing.T) {
	checkConnectModeIsCapturedWithoutStartingSampler(t, "round_robin", " ROUND-ROBIN ")
}

func TestConnectRedundant2ModeIsCapturedWithoutStartingSampler(t *testing.T) {
	checkConnectModeIsCapturedWithoutStartingSampler(t, "redundant2", " DUAL-ROUND-ROBIN ")
}

func checkConnectModeIsCapturedWithoutStartingSampler(t *testing.T, mode, alias string) {
	t.Helper()
	const env = "NLINK_NKN_BULK_SEND_MODE"
	t.Setenv(env, mode)
	synctest.Test(t, func(t *testing.T) {
		var out bytes.Buffer
		b := newBridge(&out, bufferSink{io.Discard}, func(string) Lane { return &recordingLane{} })
		defer b.closeSession()
		connect := command{Cmd: "connect", Identifier: "same"}
		requireOK(t, b.connect(connect))
		t.Setenv(env, "") // The first frame must still use the mode selected at connect.
		send := func() {
			requireOK(t, b.readSend(bufio.NewReader(bytes.NewReader(sendFrameTo("peer", []byte{1})))))
			synctest.Wait()
		}
		send()
		counts := b.bulkCounts()
		if q := b.current.bulk; q.selection == nil || q.selection.mode != mode || counts.fallback != 1 || counts.fanout != 1 {
			t.Fatalf("%s on a lane without subclients must fall back once", mode)
		}
		time.Sleep(bulkSampleWindow)
		synctest.Wait()
		t.Setenv(env, alias)
		requireOK(t, b.connect(connect))
		before := out.Len()
		time.Sleep(2 * bulkSampleWindow)
		synctest.Wait()
		if b.current.bulk != nil || out.Len() != before || bytes.Count(out.Bytes(), []byte(`"event":"bridge_bulk_send_summary"`)) != 1 {
			t.Fatalf("unused %s reconnect produced bulk activity or an empty retirement summary", mode)
		}
		if selection := b.current.connectBulkSelection; selection == nil || selection.mode != mode {
			t.Fatalf("replacement did not select %s mode", mode)
		}
		_, err := b.dispatch([]byte(`{"cmd":"setBulkSendPolicy","mode":"fanout","concurrency":1}`))
		requireOK(t, err)
		send()
		counts = b.bulkCounts()
		if q := b.current.bulk; q.selection != nil || counts.fallback != 0 || counts.fanout != 1 || q.concurrency != 1 {
			t.Fatalf("explicit fanout did not replace the initial %s selection", mode)
		}
	})
}

func TestConnectBulkConcurrencyNormalization(t *testing.T) {
	for _, tc := range []struct {
		raw  string
		want int
	}{
		{"", 4}, {"null", 4}, {"0", 1}, {"9", 8}, {"2.9", 2}, {`"\uFEFF+3 slots"`, 3},
		{`"1e2"`, 1}, {`"no slots"`, 4}, {`[7]`, 7}, {`1e400`, 4},
	} {
		got, err := connectBulkSlots(json.RawMessage(tc.raw))
		if err != nil || got != tc.want {
			t.Errorf("connect.bulkSendConcurrency %q: got %d, %v; want %d", tc.raw, got, err, tc.want)
		}
	}
	if _, err := connectBulkSlots(json.RawMessage(`{"toString":null}`)); err == nil {
		t.Error("uncoercible object silently selected a slot count")
	}
}

func TestBulkClearWriteCannotHoldOldSenderOrStartReplacementOnFailure(t *testing.T) {
	checkBulkRetirementWriteFailure(t, []byte(`"clearedSinceLast":1`))
}

func TestBulkReconnectSummaryWriteFailurePreventsReplacement(t *testing.T) {
	checkBulkRetirementWriteFailure(t, []byte(`"event":"bridge_bulk_send_summary"`))
}

func checkBulkRetirementWriteFailure(t *testing.T, failOn []byte) {
	t.Helper()
	synctest.Test(t, func(t *testing.T) {
		var lanes []*gatedMediaLane
		entered, failWrite := make(chan struct{}), make(chan struct{})
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, failOn) {
				close(entered)
				<-failWrite
				return 0, io.ErrClosedPipe
			}
			return len(p), nil
		}), bufferSink{io.Discard}, func(id string) Lane {
			l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
			l.onClose = func() { close(l.stopped) }
			lanes = append(lanes, l)
			return l
		})
		connect := command{Cmd: "connect", ConnectID: "same-id"}
		requireOK(t, b.connect(connect))
		old := b.current
		requireOK(t, b.enableBulkQueue(old, command{Cmd: "setBulkSendPolicy"}, 1, nil))
		requireOK(t, b.enqueueBulk(old, "hold", []byte{1}))
		<-lanes[2].entered
		requireOK(t, b.enqueueBulk(old, "queued", []byte{2}))
		result := make(chan error, 1)
		go func() { result <- b.connect(connect) }()
		<-entered
		joined := make(chan struct{})
		go func() { old.bulk.workers.Wait(); close(joined) }()
		synctest.Wait()
		select {
		case <-joined:
		default:
			t.Error("old sender or sampler still running while the retirement report is blocked")
		}
		for _, lane := range lanes {
			if lane.closed != 1 {
				t.Error("old lane not closed before the clear write")
			}
		}
		close(failWrite)
		if err := <-result; !errors.Is(err, io.ErrClosedPipe) || len(lanes) != 3 || b.current != nil {
			t.Fatalf("failed clear write: err=%v, lanes=%d, replacement=%t", err, len(lanes), b.current != nil)
		}
	})
}

func TestSingleSlotBulkAgeAndRetirement(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out bytes.Buffer
		var lanes []*gatedMediaLane // Same blocking Send/Close contract on the bulk lane.
		b := newBridge(&out, bufferSink{io.Discard}, func(id string) Lane {
			l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
			l.onClose = func() { close(l.stopped) }
			lanes = append(lanes, l)
			return l
		})
		defer b.closeSession()
		connect := command{Cmd: "connect", ConnectID: "same-id"}
		requireOK(t, b.connect(connect))
		policy := []byte(`{"cmd":"setBulkSendPolicy","mode":"fanout","concurrency":1}`)
		_, err := b.dispatch(policy)
		requireOK(t, err)
		old := b.current
		requireOK(t, b.enqueueBulk(old, "hold", nil)) // Zero bytes still occupies the slot.
		<-lanes[2].entered
		time.Sleep(500 * time.Millisecond) // Distinguish the waiting frame's age from the held send's age.
		requireOK(t, b.enqueueBulk(old, "queued", []byte{1}))
		synctest.Wait()
		b.takePublished(&out)

		// No further commands or SDK callbacks. Age alone must publish pressure.
		time.Sleep(1500 * time.Millisecond)
		synctest.Wait()
		var aged, window record
		sample := json.NewDecoder(&out)
		requireOK(t, sample.Decode(&aged))
		if aged["event"] != "bulk_queue_state" || aged["queueDepth"] != float64(1) || aged["queuedBytes"] != float64(1) ||
			aged["inFlight"] != float64(1) || aged["inFlightBytes"] != float64(0) || aged["oldestQueuedAgeMs"] != float64(1500) ||
			aged["congested"] != true || aged["severe"] != true {
			t.Fatalf("wrong age-only observation: %v", aged)
		}
		requireOK(t, sample.Decode(&window))
		if window["event"] != "bridge_bulk_send_summary" || window["send_mode"] != "fanout" ||
			window["effective_concurrency"] != float64(1) || window["oldest_queued_age_ms"] != aged["oldestQueuedAgeMs"] ||
			window["frames_enqueued"] != float64(2) || window["frames_sent"] != float64(0) || sample.Decode(&window) != io.EOF {
			t.Fatalf("unexpected first fanout sample: %v", window)
		}

		for _, unsupported := range []string{`{"cmd":"setBulkSendPolicy","mode":"redundant2","concurrency":9}`,
			`{"cmd":"setBulkSendPolicy","mode":"fanout","concurrency":4}`} {
			_, err := b.dispatch([]byte(unsupported))
			requireOK(t, err)
			var rejected record
			requireOK(t, json.NewDecoder(&out).Decode(&rejected))
			if rejected["event"] != "error" {
				t.Fatalf("unimplemented bulk policy acknowledged: %v", rejected)
			}
		}
		requireOK(t, b.connect(connect))
		dec := json.NewDecoder(&out)
		var cleared, idle, retired, ack record
		requireOK(t, dec.Decode(&cleared))
		requireOK(t, dec.Decode(&idle))
		requireOK(t, dec.Decode(&retired))
		requireOK(t, dec.Decode(&ack))
		// The held zero-byte send settles successfully in Close, after the last tick.
		if retired["event"] != "bridge_bulk_send_summary" || retired["send_mode"] != "fanout" ||
			retired["frames_enqueued"] != float64(0) || retired["frames_sent"] != float64(1) ||
			retired["send_mode_fanout_frames"] != float64(1) || retired["payload_bytes_sent"] != float64(0) {
			t.Fatalf("expected one completed zero-byte fanout at retirement: %v", retired)
		}
		if cleared["event"] != "bulk_queue_state" || cleared["clearedSinceLast"] != float64(1) ||
			cleared["queueDepth"] != float64(0) || cleared["inFlight"] != float64(1) || cleared["inFlightBytes"] != float64(0) ||
			idle["event"] != "bulk_queue_state" || idle["clearedSinceLast"] != float64(0) || idle["inFlight"] != float64(0) ||
			idle["queueDepth"] != float64(0) || idle["severe"] != false ||
			ack["event"] != "ok" || ack["cmd"] != "connect" || dec.Decode(&ack) != io.EOF ||
			!slices.Equal(lanes[2].destinations, []string{"hold"}) {
			t.Fatalf("retiring worker sent queued work or published stale output: %v / %v / %v", cleared, idle, ack)
		}
		time.Sleep(2 * time.Second)
		synctest.Wait()
		if out.Len() != 0 || b.current.bulk != nil {
			t.Fatal("successor inherited the retired sampler or queue")
		}
		_, err = b.dispatch(policy)
		requireOK(t, err)
		requireOK(t, b.enqueueBulk(b.current, "survivor", []byte{42}))
		synctest.Wait()
		if !slices.Equal(lanes[5].destinations, []string{"survivor"}) || !bytes.Contains(out.Bytes(), []byte("survivor")) {
			t.Fatal("fresh bulk queue did not send and publish")
		}
	})
}
