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

// All three real SDK lanes share the command reader and stdout of one bridge.
type sdkSession struct {
	lanes [3]*sdkPeer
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
		final := s.event(t, "bulk_queue_state")
		if final["clearedSinceLast"] != 0.0 || final["queueDepth"] != 0.0 || final["inFlight"] != 0.0 {
			t.Error("shutdown did not retire an idle bulk lane")
		}
		if s.event(t, "disconnected")["reason"] != "shutdown" || s.out.Len() != 0 {
			t.Error("expected a single shutdown disconnect")
		}
		for _, lane := range s.lanes {
			if lane.queue != nil || lane.overflow.count != 0 || len(lane.sends.packet) != 0 {
				t.Errorf("lane %d retained a drain, dropped a frame or sent an extra packet", lane.channel)
			}
		}
	})
	if err := json.NewEncoder(input).Encode(map[string]string{
		"cmd": "connect", "id": base, "connectId": base, "identifier": base,
	}); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	ack := s.event(t, "ok")
	ready := s.event(t, "ready")
	if ack["id"] != base || ack["cmd"] != "connect" || ready["connectId"] != base || ready["address"] != s.lanes[0].addr ||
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
	synctest.Test(t, func(t *testing.T) {
		v := readIdentityVectors(t)
		sends := readSendVectors(t)
		var a, b sdkSession
		for i := range a.lanes {
			a.lanes[i], b.lanes[i] = openSDKPair(t, i, false)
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
				frame, sent := tx.routedPacket(t, rx, wire[i])
				checkRetryDelivery(t, rx.drainLane, frame, tx.addr, sent, &to.out, drainFrame(i, tx.addr, sent.Data))
			}
		}
		burst(&a, &b, 'A')
		burst(&b, &a, 'B')
	})
}
