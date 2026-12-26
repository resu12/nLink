package identity

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"io"
	"slices"
	"testing"
	"testing/synctest"

	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

// Retain the callbacks handed to each lane so the test can release them late.
type sessionLane struct {
	*sdkPeer
	ready   func(string) error
	publish stdio.MessageCallback
}

func (l *sessionLane) Start(ready func(string) error, publish stdio.MessageCallback, disconnected func(bool) error) error {
	l.ready, l.publish = ready, publish
	return l.drainLane.Start(ready, publish, disconnected)
}

func (l *sessionLane) releaseLateCallbacks(t *testing.T, source string) {
	t.Helper()
	if err := l.disconnected(true); err != nil {
		t.Fatal(err)
	}
	if err := l.ready(l.addr); err != nil {
		t.Fatal(err)
	}
	if ok, err := l.publish.Publish(source, "", []byte("late")); ok || err != nil {
		t.Fatalf("retired lane %d published or failed", l.channel)
	}
}

type sessionLanes [3]*sessionLane

func newSessionLanes(t *testing.T) (a, b sessionLanes) {
	t.Helper()
	for i := range a {
		tx, rx := openSDKPair(t, i, false)
		a[i], b[i] = &sessionLane{sdkPeer: tx}, &sessionLane{sdkPeer: rx}
	}
	return a, b
}

func (lanes sessionLanes) checkRetired(t *testing.T) {
	t.Helper()
	for _, lane := range lanes {
		if !lane.mc.IsClosed() || !lane.mc.GetDefaultClient().IsClosed() {
			t.Errorf("lane %d retained an SDK client", lane.channel)
		}
		if lane.queue != nil || lane.overflow.count != 0 || len(lane.sends.packet) != 0 {
			t.Errorf("lane %d retained a drain, dropped a frame or sent an extra packet", lane.channel)
		}
	}
}

// All three real SDK lanes share the command reader and stdout of one bridge.
type sdkSession struct {
	lanes sessionLanes
	input *io.PipeWriter
	out   heldStdout
}

func (s *sdkSession) event(t *testing.T, names ...string) map[string]any {
	t.Helper()
	line, err := s.out.ReadBytes('\n')
	var record map[string]any
	if err != nil || json.Unmarshal(line, &record) != nil {
		t.Fatalf("missing or malformed output, expected %v", names)
	}
	if name, ok := record["event"].(string); !ok || !slices.Contains(names, name) {
		t.Fatalf("expected %v, got %q", names, name)
	}
	return record
}

func (s *sdkSession) start(t *testing.T, base, key string) {
	t.Helper()
	reader, input := io.Pipe()
	s.input = input
	done := make(chan error, 1)
	var diag diagnostics
	go func() {
		done <- stdio.Run(reader, &s.out, &diag, func(id string) stdio.Lane {
			for _, lane := range s.lanes {
				if lane.addr == id+"."+key {
					return lane
				}
			}
			return nil
		})
	}()
	t.Cleanup(func() {
		input.Close()
		if err := <-done; err != nil || diag.Len() != 0 {
			t.Error("session failed or emitted unexpected diagnostics")
			return
		}
		if t.Failed() {
			return
		}
		s.checkRetirement(t)
		if s.event(t, "disconnected")["reason"] != "shutdown" || s.out.Len() != 0 {
			t.Error("expected a single shutdown disconnect")
		}
		s.lanes.checkRetired(t)
	})
	s.connect(t, base, false)
}

func (s *sdkSession) checkRetirement(t *testing.T) {
	t.Helper()
	final := s.event(t, "bulk_queue_state")
	if final["clearedSinceLast"] != 0.0 || final["queueDepth"] != 0.0 || final["inFlight"] != 0.0 {
		t.Error("expected retirement of an idle bulk lane")
	}
}

func (s *sdkSession) connect(t *testing.T, base string, reconnect bool) {
	t.Helper()
	// Deliberately reuse the connect ID and the addresses across generations.
	id := base
	if reconnect {
		id = "next-" + base
	}
	if err := json.NewEncoder(s.input).Encode(map[string]string{
		"cmd": "connect", "id": id, "connectId": base, "identifier": base,
	}); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	if reconnect {
		s.checkRetirement(t)
		summary := s.event(t, "bridge_bulk_send_summary")
		if summary["frames_enqueued"] != 1.0 || summary["frames_sent"] != 1.0 ||
			summary["queue_clears"] != 0.0 || summary["send_failures"] != 0.0 {
			t.Fatal("wrong retired bulk send counts")
		}
	}
	ack := s.event(t, "ok")
	ready := s.event(t, "ready")
	if ack["id"] != id || ack["cmd"] != "connect" || ready["connectId"] != base || ready["address"] != s.lanes[0].addr ||
		ready["controlAddress"] != s.lanes[0].addr || ready["mediaAddress"] != s.lanes[1].addr ||
		ready["bulkAddress"] != s.lanes[2].addr {
		t.Fatal("wrong connection or lane addresses")
	}
	s.event(t, "screen_share_queue_state")
	if s.out.Len() != 0 {
		t.Fatal("extra output at ready")
	}
}

func TestSDKJoinedSession(t *testing.T) {
	testJoinedSession(t, false)
}

func TestSDKJoinedReconnect(t *testing.T) {
	testJoinedSession(t, true)
}

func testJoinedSession(t *testing.T, reconnect bool) {
	synctest.Test(t, func(t *testing.T) {
		v := readIdentityVectors(t)
		sends := readSendVectors(t)
		var a, b sdkSession
		a.lanes, b.lanes = newSessionLanes(t)
		var nextA, nextB sessionLanes
		if reconnect {
			nextA, nextB = newSessionLanes(t)
		}
		a.start(t, sends[0].Sender, v.PublicKey)
		b.start(t, sends[0].Recipient, v.PublicKeyB)

		burst := func(from, to *sdkSession, tag byte) {
			t.Helper()
			var wire [3][]byte
			var input bytes.Buffer
			for i, send := range sends {
				data, err := hex.DecodeString(send.Hex)
				if err != nil {
					t.Fatal(err)
				}
				wire[i] = sdkSendFrame(i, to.lanes[i].addr, append(data, tag))
				input.Write(wire[i])
			}
			if _, err := from.input.Write(input.Bytes()); err != nil {
				t.Fatal(err)
			}
			synctest.Wait()
			var media, bulk map[string]any
			for from.out.Len() > 0 {
				r := from.event(t, "screen_share_queue_state", "bulk_queue_state")
				if r["event"] == "screen_share_queue_state" {
					if r["droppedSinceLast"] != 0.0 {
						t.Fatal("unexpected media drop")
					}
					media = r
				} else {
					if r["clearedSinceLast"] != 0.0 {
						t.Fatal("unexpected bulk clear")
					}
					bulk = r
				}
			}
			if media["queueDepth"] != 0.0 || media["queuedBytes"] != 0.0 || media["inFlight"] != false ||
				bulk["queueDepth"] != 0.0 || bulk["queuedBytes"] != 0.0 || bulk["inFlight"] != 0.0 || bulk["inFlightBytes"] != 0.0 {
				t.Fatal("expected drained media and bulk queues")
			}
			// All three packets must exist before the first delivery.
			for _, lane := range from.lanes {
				if len(lane.sends.packet) != 1 {
					t.Fatalf("lane %d: missing or duplicate SDK send", lane.channel)
				}
			}
			for _, i := range []int{2, 0, 1} {
				tx, rx := from.lanes[i], to.lanes[i]
				frame, sent := tx.routedPacket(t, rx.sdkPeer, wire[i])
				checkRetryDelivery(t, rx.drainLane, frame, tx.addr, sent, &to.out, drainFrame(i, tx.addr, sent.Data))
			}
		}
		burst(&a, &b, 'A')
		burst(&b, &a, 'B')
		if !reconnect {
			return
		}
		oldA, oldB := a.lanes, b.lanes
		a.lanes, b.lanes = nextA, nextB
		a.connect(t, sends[0].Sender, true)
		b.connect(t, sends[0].Recipient, true)
		oldA.checkRetired(t)
		oldB.checkRetired(t)
		for i := range oldA {
			oldA[i].releaseLateCallbacks(t, oldB[i].addr)
			oldB[i].releaseLateCallbacks(t, oldA[i].addr)
		}
		synctest.Wait()
		if a.out.Len() != 0 || b.out.Len() != 0 {
			t.Fatal("late callbacks produced bridge output")
		}
		burst(&a, &b, 'C')
		burst(&b, &a, 'D')
	})
}
