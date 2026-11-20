package stdio

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"strings"
	"testing"
	"testing/iotest"
)

type recordingLane struct {
	id           string
	ready        func(string) error
	message      func(string, string, []byte) error
	closed       int
	sent         [][]byte
	destinations []string
}

func (l *recordingLane) Start(r func(string) error, m func(string, string, []byte) error) error {
	l.ready, l.message = r, m
	return nil
}
func (l *recordingLane) Close()                 { l.closed++ }
func (l *recordingLane) Subscribe(string) error { return nil }
func (l *recordingLane) Send(dst string, data []byte) error {
	l.destinations = append(l.destinations, dst)
	l.sent = append(l.sent, bytes.Clone(data))
	return nil
}

func requireOK(t *testing.T, err error) {
	t.Helper()
	if err != nil {
		t.Fatal(err)
	}
}

func TestReadinessBelongsToThreeLanesOfCurrentAttempt(t *testing.T) {
	var out bytes.Buffer
	var lanes []*recordingLane
	b := bridge{out: &out, newLane: func(id string) Lane {
		l := &recordingLane{id: id}
		lanes = append(lanes, l)
		return l
	}}
	c := command{Cmd: "connect", ID: json.RawMessage("12345678901234567890"), Identifier: "alpha", ConnectID: "same-id"}
	requireOK(t, b.connect(c))
	requireOK(t, lanes[0].ready("old-control"))
	c.Identifier = "beta"
	requireOK(t, b.connect(c))
	for _, old := range lanes[:3] {
		if old.closed != 1 {
			t.Fatalf("%s closed %d times", old.id, old.closed)
		}
		requireOK(t, old.ready("stale"))
		requireOK(t, old.message("stale", "topic", []byte{1}))
	}
	requireOK(t, lanes[5].ready("b"))
	requireOK(t, lanes[3].ready("c"))
	requireOK(t, lanes[3].ready("c"))
	requireOK(t, lanes[4].ready("m"))
	requireOK(t, lanes[4].ready("m"))
	dec := json.NewDecoder(&out)
	for range 2 {
		var r map[string]json.RawMessage
		requireOK(t, dec.Decode(&r))
		if string(r["event"]) != `"ok"` || string(r["id"]) != string(c.ID) {
			t.Fatalf("unexpected acknowledgment: %s", r)
		}
	}
	var ready map[string]any
	requireOK(t, dec.Decode(&ready))
	if ready["event"] != "ready" || ready["connectId"] != "same-id" || ready["controlAddress"] != "c" ||
		ready["mediaAddress"] != "m" || ready["bulkAddress"] != "b" {
		t.Fatalf("wrong ready: %v", ready)
	}
	if err := dec.Decode(&ready); err != io.EOF {
		t.Fatalf("unexpected extra output: %v, %v", ready, err)
	}
}

func sendFrame(payload []byte) []byte {
	return sendFrameTo("peer", payload)
}

func sendFrameTo(destination string, payload []byte) []byte {
	h := make([]byte, 16)
	h[1], h[2], h[3] = 2, 1, 2
	binary.LittleEndian.PutUint16(h[6:], uint16(len(destination)))
	binary.LittleEndian.PutUint32(h[10:], uint32(len(payload)))
	return append(append(h, destination...), payload...)
}

func TestBinarySendUsesNodeDestinationWhitespace(t *testing.T) {
	var in, out, diag bytes.Buffer
	in.WriteString("{\"cmd\":\"connect\",\"identifier\":\"trim\"}\n")
	for _, dst := range []string{"\ufeff\t peer \u00a0", "\t\ufeff\n", "\u0085peer\u0085"} {
		in.Write(sendFrameTo(dst, []byte{1}))
	}
	var bulk recordingLane
	requireOK(t, Run(&in, &out, &diag, func(id string) Lane {
		if id == "trim-bulk" {
			return &bulk
		}
		return &recordingLane{}
	}))
	// JS trim removes BOM but not NEXT LINE. An all-whitespace address never reaches the lane.
	if len(bulk.destinations) != 2 || bulk.destinations[0] != "peer" || bulk.destinations[1] != "\u0085peer\u0085" {
		t.Fatalf("unexpected destinations: %q", bulk.destinations)
	}
	if !strings.Contains(diag.String(), "binary send destination is required") {
		t.Fatalf("missing rejection: %q", &diag)
	}
}

func TestBinarySendBoundaryPreservesNextCommandAndDestination(t *testing.T) {
	var in, out, diagnostics bytes.Buffer
	in.WriteString("{\"cmd\":\"connect\",\"identifier\":\"boundary\"}\n")
	payload := bytes.Repeat([]byte{0x00, 0x0a, 0x80, 0xff}, 16384)
	in.Write(sendFrame(payload))
	in.Write(sendFrame(append(bytes.Clone(payload), 1)))
	in.WriteString("{\"cmd\":\"ping\",\"id\":\"after\"}\n")
	var lanes []*recordingLane
	requireOK(t, Run(&in, &out, &diagnostics, func(id string) Lane {
		l := &recordingLane{id: id}
		lanes = append(lanes, l)
		return l
	}))
	if len(lanes) != 3 || len(lanes[0].sent) != 0 || len(lanes[1].sent) != 0 || len(lanes[2].sent) != 1 ||
		lanes[2].destinations[0] != "peer" || !bytes.Equal(lanes[2].sent[0], payload) {
		t.Fatal("bulk send lost, altered, duplicated or misrouted")
	}
	if !strings.Contains(diagnostics.String(), "binary send payload too large") || !strings.Contains(out.String(), `"type":"pong"`) {
		t.Fatalf("oversize rejection/next ping missing: %s / %s", diagnostics.String(), out.String())
	}
}

func TestPartialEOFDoesNotDispatch(t *testing.T) {
	frame := sendFrame([]byte{1, 2, 3})
	for _, partial := range [][]byte{[]byte(`{"cmd":"ping"}`), frame[:1], frame[:15], frame[:len(frame)-1]} {
		var out, diagnostics bytes.Buffer
		requireOK(t, Run(bytes.NewReader(partial), &out, &diagnostics, nil))
		if strings.TrimSpace(out.String()) != `{"event":"disconnected","reason":"shutdown"}` || diagnostics.Len() != 0 {
			t.Fatalf("partial input dispatched: %s / %s", out.String(), diagnostics.String())
		}
	}
}

func TestMixedFramesWithKnownReadBoundaries(t *testing.T) {
	var stream bytes.Buffer
	stream.WriteString("{\"cmd\":\"connect\",\"identifier\":\"split\"}\n")
	first, second := []byte{0xff, 0, 10}, []byte{13, 0x80}
	stream.Write(sendFrame(first))
	stream.WriteString("{\"cmd\":\"ping\",\"id\":\"part-🐟\"}\n")
	stream.Write(sendFrame(second))
	stream.Write(sendFrame([]byte{99})[:15]) // EOF must not undo completed sends or dispatch this header.

	for _, name := range []string{"single-read", "one-byte-reads"} {
		t.Run(name, func(t *testing.T) {
			var input io.Reader = bytes.NewReader(stream.Bytes())
			if name == "one-byte-reads" {
				input = iotest.OneByteReader(input)
			}
			var bulk recordingLane
			var out, diag bytes.Buffer
			requireOK(t, Run(input, &out, &diag, func(id string) Lane {
				if id == "split-bulk" {
					return &bulk
				}
				return &recordingLane{}
			}))
			if len(bulk.sent) != 2 || !bytes.Equal(first, bulk.sent[0]) || !bytes.Equal(second, bulk.sent[1]) ||
				bulk.destinations[0] != "peer" || bulk.destinations[1] != "peer" || diag.Len() != 0 {
				t.Fatalf("unexpected sends %x, destinations %v, diagnostics %q", bulk.sent, bulk.destinations, &diag)
			}
			dec := json.NewDecoder(&out)
			var ack, pong, end map[string]any
			for _, record := range []*map[string]any{&ack, &pong, &end} {
				requireOK(t, dec.Decode(record))
			}
			if ack["event"] != "ok" || pong["type"] != "pong" || pong["id"] != "part-🐟" ||
				end["event"] != "disconnected" || end["reason"] != "shutdown" || dec.Decode(&end) != io.EOF {
				t.Fatalf("unexpected replies %v / %v / %v", ack, pong, end)
			}
		})
	}
}

// Reader boundaries are explicit here; OS pipe write sizes are not a protocol guarantee.
func TestInvalidHeaderDropsOnlyBufferedInput(t *testing.T) {
	header := make([]byte, 16)
	header[1] = 99
	binary.LittleEndian.PutUint32(header[10:], 1<<30) // The version is invalid; never drain this length.
	first := append(header, []byte("{\"cmd\":\"ping\",\"id\":\"discarded\"}\n")...)
	var out, diag bytes.Buffer
	requireOK(t, Run(io.MultiReader(bytes.NewReader(first), strings.NewReader("{\"cmd\":\"ping\",\"id\":\"next\"}\n")), &out, &diag, nil))
	if !strings.Contains(diag.String(), "Unsupported binary frame protocol: 99") ||
		strings.Contains(out.String(), "discarded") || !strings.Contains(out.String(), `"id":"next"`) {
		t.Fatalf("unexpected recovery: %s / %s", &out, &diag)
	}
}

func TestJSONLimitKeepsOnlyTheNextRecord(t *testing.T) {
	const maxLine = 256 * 1024
	for _, tc := range []struct {
		name, prefix, terminator, wantID, wantCmd string
		size                                      int
	}{
		{"at-limit", `{"cmd":"ping","id":"exact"}`, "\n", "", "", maxLine},
		{"unterminated", `{"command":"ping","id":-42,`, "", "-42", "ping", maxLine + 1},
		{"terminated", `{"id":"named","cmd":"ping",`, "\n", "named", "ping", maxLine + 1},
		{"outside-preview", strings.Repeat("x", 4096) + `"id":"later","cmd":"ping"`, "", "", "<unknown>", maxLine + 1},
	} {
		t.Run(tc.name, func(t *testing.T) {
			line := tc.prefix + strings.Repeat(" ", tc.size-len(tc.prefix)) + tc.terminator
			const next = "{\"cmd\":\"ping\",\"id\":\"next\"}\n"
			var input io.Reader = io.MultiReader(strings.NewReader(line), strings.NewReader(next))
			if tc.terminator != "" {
				input = strings.NewReader(line + next)
			}
			var out, diag bytes.Buffer
			requireOK(t, Run(input, &out, &diag, nil))
			dec := json.NewDecoder(&out)
			var first, pong, end map[string]any
			requireOK(t, dec.Decode(&first))
			if tc.size == maxLine {
				if first["type"] != "pong" || first["id"] != "exact" {
					t.Fatal(first)
				}
			} else if first["event"] != "error" || first["reason"] != "line too large" || first["id"] != tc.wantID || first["cmd"] != tc.wantCmd {
				t.Fatal(first)
			}
			requireOK(t, dec.Decode(&pong))
			requireOK(t, dec.Decode(&end))
			if pong["type"] != "pong" || pong["id"] != "next" || end["event"] != "disconnected" || diag.Len() != 0 {
				t.Fatalf("unexpected recovery: %v / %v / %s", pong, end, &diag)
			}
			if err := dec.Decode(&end); err != io.EOF {
				t.Fatalf("extra record: %v", end)
			}
		})
	}
}

type rejectingLane struct{ recordingLane }

func (*rejectingLane) Subscribe(string) error    { return errors.New("private SDK detail") }
func (*rejectingLane) Send(string, []byte) error { return errors.New("private SDK detail") }

func TestLaneRejectionLeavesCommandLoopAlive(t *testing.T) {
	var in, out, diag bytes.Buffer
	in.WriteString("{\"cmd\":\"connect\"}\n{\"cmd\":\"subscribe\",\"topic\":\"test\",\"id\":7}\n")
	in.Write(sendFrame([]byte{1}))
	in.WriteString("{\"cmd\":\"ping\",\"id\":8}\n")
	requireOK(t, Run(&in, &out, &diag, func(string) Lane { return &rejectingLane{} }))
	dec := json.NewDecoder(&out)
	var ack, failure, pong, end map[string]any
	for _, r := range []*map[string]any{&ack, &failure, &pong, &end} {
		requireOK(t, dec.Decode(r))
	}
	if ack["event"] != "ok" || failure["event"] != "error" || failure["cmd"] != "subscribe" || failure["id"] != 7.0 ||
		pong["type"] != "pong" || pong["id"] != 8.0 || end["reason"] != "shutdown" ||
		diag.String() != "Binary frame failed: send rejected.\n" || failure["reason"] != "subscribe failed." {
		t.Fatalf("unexpected rejection sequence: %v %v %v %v / %s", ack, failure, pong, end, &diag)
	}
}
