package stdio

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"os"
	"strconv"
	"strings"
	"sync"
	"testing"
	"testing/iotest"
	"testing/synctest"
	"time"
)

type recordingLane struct {
	id           string
	ready        func(string) error
	message      func(string, string, []byte) error
	disconnected func(bool) error
	closed       int
	onClose      func()
	sent         [][]byte
	destinations []string
}

func (l *recordingLane) Start(r func(string) error, m MessageCallback, d func(bool) error) error {
	l.ready, l.message, l.disconnected = r, m.Observe, d
	return nil
}
func (l *recordingLane) Close() {
	l.closed++
	if l.onClose != nil {
		l.onClose()
	}
}
func (l *recordingLane) Subscribe(string) error { return nil }
func (l *recordingLane) BeginSend(dst string, data []byte) (func() error, error) {
	l.destinations = append(l.destinations, dst)
	l.sent = append(l.sent, bytes.Clone(data))
	return nil, nil
}

func requireOK(t *testing.T, err error) {
	t.Helper()
	if err != nil {
		t.Fatal(err)
	}
}

// synctest.Wait observes completed writes, but sleeping until the next timer
// does not order our reads or Reset before its write. Use the publisher's gate.
func (b *bridge) takePublished(out *bytes.Buffer) []byte {
	b.lockPublication()
	defer b.unlockPublication()
	p := bytes.Clone(out.Bytes())
	out.Reset()
	return p
}

// Run owns its bridge, so observe its timer-driven summaries at the writer.
type summaryRecorder struct {
	event   string // Empty: keep every record and reject non-JSON output.
	mu      sync.Mutex
	records []record
}

func (s *summaryRecorder) Write(p []byte) (int, error) {
	if s.event == "" || (len(p) > 0 && p[0] == '{') {
		var r record
		if err := json.Unmarshal(p, &r); err != nil {
			return 0, err
		}
		if s.event == "" || r["event"] == s.event {
			s.mu.Lock()
			s.records = append(s.records, r)
			s.mu.Unlock()
		}
	}
	return len(p), nil
}

func (s *summaryRecorder) take() []record {
	s.mu.Lock()
	defer s.mu.Unlock()
	records := s.records
	s.records = nil
	return records
}

func (s *summaryRecorder) checkCount(t *testing.T, want int) record {
	t.Helper()
	s.mu.Lock()
	defer s.mu.Unlock()
	if len(s.records) != want {
		t.Fatalf("want %d %s records, got %v", want, s.event, s.records)
	}
	if want == 0 {
		return nil
	}
	return s.records[want-1]
}

func TestNumericSelectorLabelDoesNotRewriteEscapesOrRequestID(t *testing.T) {
	var out, diagnostics bytes.Buffer
	b := newBridge(&out, bufferSink{&diagnostics}, nil)
	_, err := b.dispatch([]byte(`{"cmd":{"nested":["\ud841",9007199254740993]},"id":9007199254740993}`))
	requireOK(t, err)
	var reply map[string]json.RawMessage
	requireOK(t, json.Unmarshal(out.Bytes(), &reply))
	if string(reply["cmd"]) != `{"nested":["\ud841",9007199254740992]}` || string(reply["id"]) != "9007199254740993" {
		t.Fatalf("wrong reply label or correlation ID: %s", out.Bytes())
	}
}

func TestReadinessBelongsToThreeLanesOfCurrentAttempt(t *testing.T) {
	var out, diagnostics bytes.Buffer
	var lanes []*recordingLane
	b := newBridge(&out, bufferSink{&diagnostics}, func(id string) Lane {
		l := &recordingLane{id: id}
		lanes = append(lanes, l)
		return l
	})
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
		requireOK(t, old.disconnected(true))
	}
	requireOK(t, lanes[5].ready("b"))
	requireOK(t, lanes[5].disconnected(false))
	requireOK(t, lanes[3].ready("c"))
	requireOK(t, lanes[3].ready("c"))
	requireOK(t, lanes[4].ready("m"))
	requireOK(t, lanes[4].ready("m"))
	if b.current.readyEmitted {
		t.Fatal("emitted ready using the disconnected bulk lane")
	}
	requireOK(t, lanes[5].ready("b2"))
	requireOK(t, lanes[4].disconnected(true))
	requireOK(t, lanes[4].ready("m2")) // Rejoining must not emit another ready for the same attempt.
	b.closeSession()
	b.finishLosses()
	if got := diagnostics.String(); got != "Ignoring bulk disconnect while control channel remains authoritative (Disconnected)\nIgnoring media disconnect while control channel remains authoritative (Closed)\n" {
		t.Fatalf("unexpected disconnect diagnostics: %q", got)
	}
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
		ready["mediaAddress"] != "m" || ready["bulkAddress"] != "b2" {
		t.Fatalf("wrong ready: %v", ready)
	}
	var state map[string]any
	requireOK(t, dec.Decode(&state))
	if state["event"] != "screen_share_queue_state" || state["mode"] != "normal" ||
		state["queueDepth"] != float64(0) || state["inFlight"] != false || state["severe"] != false {
		t.Fatalf("wrong queue state after ready: %v", state)
	}
	if err := dec.Decode(&ready); err != io.EOF {
		t.Fatalf("unexpected extra output: %v, %v", ready, err)
	}
}

func sendFrame(payload []byte) []byte {
	return sendFrameTo("peer", payload)
}

// Pause a bulk callback after the consumer can see seven bytes of its header.
// The test inspects the buffer only at synchronization barriers.
type splitOutput struct {
	bytes.Buffer
	entered, resume chan struct{}
}

func (w *splitOutput) Write(p []byte) (int, error) {
	if len(p) >= 16 && p[0] == 0 && p[3] == 2 {
		w.Buffer.Write(p[:7])
		close(w.entered)
		<-w.resume
		w.Buffer.Write(p[7:])
		return len(p), nil
	}
	return w.Buffer.Write(p)
}

func TestCallbackPublicationDuringOverlap(t *testing.T) {
	for _, next := range []string{"media", "ping", "replace"} {
		t.Run(next, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				out := &splitOutput{entered: make(chan struct{}), resume: make(chan struct{})}
				var diag bytes.Buffer
				var lanes []*recordingLane
				b := newBridge(out, bufferSink{&diag}, func(id string) Lane {
					l := &recordingLane{id: id}
					lanes = append(lanes, l)
					return l
				})
				c := command{Cmd: "connect", ID: json.RawMessage(`"attempt-1"`), ConnectID: "same"}
				requireOK(t, b.connect(c))
				out.Reset()
				payload := []byte{0xff, 0, '\n', 4}
				first := sendFrameTo("old", payload)
				first[2] = 2 // Expected bulk MESSAGE, not a SEND.
				firstDone, nextDone := make(chan error, 1), make(chan error, 1)
				old := lanes[0]
				var closeErr error
				old.onClose = func() {
					closeErr = errors.Join(old.ready("closing"), old.message("closing", "", payload), old.disconnected(true))
				}
				go func() { firstDone <- lanes[2].message("old", "", payload) }()
				<-out.entered
				observed := time.Now().UnixMilli()
				go func() {
					switch next {
					case "media":
						nextDone <- lanes[1].message("media", "", payload)
					case "ping":
						_, err := b.dispatch([]byte(`{"cmd":"ping","id":"interleaved"}`))
						nextDone <- err
					case "replace":
						c.ID = json.RawMessage(`"attempt-2"`)
						nextDone <- b.connect(c)
					}
				}()
				synctest.Wait()
				var retiredDone chan error
				if next == "replace" {
					// Replacement is already waiting; these callbacks arrive before the original write finishes.
					retiredDone = make(chan error, 1)
					go func() {
						retiredDone <- errors.Join(old.message("queued-old", "", payload), old.disconnected(false))
					}()
					synctest.Wait()
				}
				if !bytes.Equal(out.Bytes(), first[:7]) || old.closed != 0 {
					t.Errorf("%s wrote or retired the owner during its incomplete frame", next)
				}
				time.Sleep(time.Second) // Virtual time: the waiting media callback has already arrived.
				close(out.resume)
				requireOK(t, <-firstDone)
				requireOK(t, <-nextDone)
				if retiredDone != nil {
					requireOK(t, <-retiredDone)
				}
				requireOK(t, closeErr)
				if !bytes.HasPrefix(out.Bytes(), first) {
					t.Fatal("first binary record was split or altered")
				}
				tail := out.Bytes()[len(first):]
				switch next {
				case "media":
					secondary := "ver=4;b=" + strconv.FormatInt(observed, 10)
					want := sendFrameTo("media"+secondary, payload)
					want[2], want[3] = 2, 1
					binary.LittleEndian.PutUint16(want[6:], 5)
					binary.LittleEndian.PutUint16(want[8:], uint16(len(secondary)))
					if !bytes.Equal(tail, want) {
						t.Fatal("wrong media frame, callback timestamp, or extra output")
					}
				case "ping", "replace":
					var r map[string]any
					requireOK(t, json.Unmarshal(tail, &r)) // Exactly one JSON record after the complete frame.
					if next == "ping" {
						if r["type"] != "pong" || r["id"] != "interleaved" {
							t.Fatal(r)
						}
						return
					}
					if r["event"] != "ok" || r["cmd"] != "connect" || r["id"] != "attempt-2" || old.closed != 1 {
						t.Fatal(r)
					}
					out.Reset()
					requireOK(t, old.message("late", "", payload))
					requireOK(t, old.disconnected(false))
					requireOK(t, lanes[1].disconnected(false))
					requireOK(t, lanes[3].message("new", "", payload))
					want := sendFrameTo("new", payload)
					want[2], want[3] = 2, 0
					if !bytes.Equal(out.Bytes(), want) || diag.Len() != 0 {
						t.Fatal("replacement output was lost or contaminated")
					}
				}
			})
		})
	}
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
	requireOK(t, runBuffered(&in, &out, &diag, func(id string) Lane {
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
	requireOK(t, runBuffered(&in, &out, &diagnostics, func(id string) Lane {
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
		requireOK(t, runBuffered(bytes.NewReader(partial), &out, &diagnostics, nil))
		if strings.TrimSpace(out.String()) != `{"event":"disconnected","reason":"shutdown"}` || diagnostics.Len() != 0 {
			t.Fatalf("partial input dispatched: %s / %s", out.String(), diagnostics.String())
		}
	}
}

// Command replies can now be interleaved with default bulk queue telemetry.
// Never skip a command ACK, error, pong, or disconnect.
func nextDefaultBulkReply(t *testing.T, dec *json.Decoder) map[string]any {
	t.Helper()
	for {
		var r map[string]any
		requireOK(t, dec.Decode(&r))
		switch r["event"] {
		case "bulk_queue_state":
			if r["configuredConcurrency"] != float64(4) || r["effectiveConcurrency"] != float64(4) {
				t.Fatalf("unexpected default queue state: %v", r)
			}
		case "bridge_bulk_send_summary":
			if r["send_mode"] != "fanout" || r["configured_concurrency"] != float64(4) {
				t.Fatalf("unexpected default queue summary: %v", r)
			}
		default:
			return r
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
			requireOK(t, runBuffered(input, &out, &diag, func(id string) Lane {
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
			ack, pong, end := nextDefaultBulkReply(t, dec), nextDefaultBulkReply(t, dec), nextDefaultBulkReply(t, dec)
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
	requireOK(t, runBuffered(io.MultiReader(bytes.NewReader(first), strings.NewReader("{\"cmd\":\"ping\",\"id\":\"next\"}\n")), &out, &diag, nil))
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
			requireOK(t, runBuffered(input, &out, &diag, nil))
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

type writeFunc func([]byte) (int, error)

func (f writeFunc) Write(p []byte) (int, error) { return f(p) }

type bufferSink struct{ io.Writer }

func (bufferSink) Close() error { return nil }

func runBuffered(in io.Reader, out, diag io.Writer, lane func(string) Lane) error {
	return Run(io.NopCloser(in), out, bufferSink{diag}, lane)
}

// A cancelled read is allowed to return bytes already in flight.
type inputWithTail struct {
	io.ReadCloser
	tail []byte
}

func (in *inputWithTail) Read(p []byte) (int, error) {
	n, err := in.ReadCloser.Read(p)
	if n == 0 && err != nil && len(in.tail) > 0 {
		n = copy(p, in.tail)
		in.tail = in.tail[n:]
		return n, nil
	}
	return n, err
}

func TestAsyncStdoutFailureWakesInput(t *testing.T) {
	frame := sendFrame([]byte{1, 2, 3})
	for _, tc := range []struct {
		name         string
		prefix, tail []byte
	}{
		{"idle", nil, nil},
		{"partial-send", frame[:len(frame)-1], nil},
		{"send-completes-on-interrupt", frame[:len(frame)-1], frame[len(frame)-1:]},
		{"connect-completes-on-interrupt", []byte(`{"cmd":"connect"}`), []byte{'\n'}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				r, input := io.Pipe()
				defer input.Close()
				in := &inputWithTail{r, tc.tail}
				var lanes []*recordingLane
				writes := 0
				out := writeFunc(func(p []byte) (int, error) {
					writes++
					if p[0] == 0 {
						return 7, io.ErrClosedPipe
					}
					return len(p), nil
				})
				done := make(chan error, 1)
				go func() {
					done <- Run(in, out, bufferSink{io.Discard}, func(string) Lane {
						l := &recordingLane{}
						lanes = append(lanes, l)
						return l
					})
				}()
				_, err := input.Write(append([]byte("{\"cmd\":\"connect\"}\n"), tc.prefix...))
				requireOK(t, err)
				synctest.Wait()
				if len(lanes) != 3 {
					t.Fatal("connect did not start its three lanes")
				}
				failed := lanes[1].message("peer", "", []byte{1})
				if !errors.Is(failed, io.ErrClosedPipe) {
					t.Fatal(failed)
				}
				synctest.Wait()
				select {
				case err = <-done:
				default:
					t.Error("Run did not return while the parent kept stdin open")
					input.Close()
					err = <-done
				}
				if err != failed || writes != 2 || len(lanes) != 3 {
					t.Errorf("wanted original callback error, 2 writes and 3 lanes; got %v, %d, %d", err, writes, len(lanes))
				}
				for _, l := range lanes {
					if l.closed != 1 || len(l.sent) != 0 {
						t.Fatalf("closed=%d sent=%d", l.closed, len(l.sent))
					}
				}
			})
		})
	}
}

// Exercise the same OS pipe Close used for the child process, not only io.Pipe.
func TestAsyncStdoutFailureClosesOSInputPipe(t *testing.T) {
	in, input, err := os.Pipe()
	requireOK(t, err)
	defer input.Close()
	defer in.Close()
	staged := make(chan func(string, string, []byte) error, 1)
	done := make(chan error, 1)
	go func() {
		done <- Run(in, writeFunc(func(p []byte) (int, error) {
			if p[0] == 0 {
				return 7, io.ErrClosedPipe
			}
			return len(p), nil
		}), bufferSink{io.Discard}, func(string) Lane { return &callbackLane{staged: staged} })
	}()
	_, err = io.WriteString(input, "{\"cmd\":\"connect\"}\n")
	requireOK(t, err)
	var message func(string, string, []byte) error
	for range 3 {
		message = <-staged
	}
	failed := make(chan error, 1)
	go func() { failed <- message("peer", "", []byte{1}) }()
	select {
	case err := <-done:
		if !errors.Is(err, io.ErrClosedPipe) || err != <-failed {
			t.Fatal("original stdout failure not returned")
		}
	case <-time.After(5 * time.Second):
		input.Close() // Rescue a broken implementation, not a prerequisite for success.
		t.Fatal("still blocked with parent stdin open")
	}
}

type callbackLane struct {
	recordingLane
	staged chan<- func(string, string, []byte) error
}

func (l *callbackLane) Start(_ func(string) error, m MessageCallback, _ func(bool) error) error {
	l.staged <- m.Observe
	return nil
}

func TestBlockedOptionalDiagnosticAllowsPongAndReplacement(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		entered, resume := make(chan struct{}), make(chan struct{})
		var lanes []*recordingLane
		b := newBridge(&out, bufferSink{writeFunc(func(p []byte) (int, error) {
			close(entered)
			<-resume
			return diag.Write(p)
		})}, func(string) Lane {
			l := &recordingLane{}
			lanes = append(lanes, l)
			return l
		})
		requireOK(t, b.connect(command{Cmd: "connect"}))
		out.Reset()
		loss := make(chan error, 1)
		go func() { loss <- lanes[1].disconnected(false) }()
		<-entered
		done := make(chan error, 1)
		go func() {
			_, err := b.dispatch([]byte(`{"cmd":"ping","id":"p"}`))
			if err == nil {
				err = b.connect(command{Cmd: "connect", ID: json.RawMessage(`"new"`)})
			}
			done <- err
		}()
		synctest.Wait()
		select {
		case err := <-done:
			requireOK(t, err)
			if !strings.Contains(out.String(), `"type":"pong"`) || !strings.Contains(out.String(), `"id":"new"`) || lanes[0].closed != 1 {
				t.Errorf("missing pong or replacement while stderr was blocked: %q", out.String())
			}
		default:
			t.Error("blocked stderr stalled protocol publication or replacement")
		}
		close(resume)
		requireOK(t, <-loss)
		b.closeSession()
		b.finishLosses()
		if diag.String() != "Ignoring media disconnect while control channel remains authoritative (Disconnected)\n" {
			t.Fatalf("lost or altered diagnostic: %q", diag.String())
		}
	})
}

type loopbackLane struct{ recordingLane }

func (l *loopbackLane) BeginSend(dst string, p []byte) (func() error, error) {
	return nil, l.message(dst, "", p)
}
func (l *loopbackLane) Subscribe(topic string) error { return l.message("peer", topic, []byte{1}) }

func TestLoopbackPartialStdoutIsTerminal(t *testing.T) {
	for _, via := range []string{"send", "subscribe"} {
		t.Run(via, func(t *testing.T) {
			var in, diag bytes.Buffer
			in.WriteString("{\"cmd\":\"connect\"}\n")
			if via == "send" {
				in.Write(sendFrame([]byte{1}))
			} else {
				in.WriteString("{\"cmd\":\"subscribe\",\"topic\":\"t\"}\n")
			}
			in.WriteString("{\"cmd\":\"ping\"}\n{\"cmd\":\"shutdown\"}\n")
			failed, laterWrites := false, 0
			out := writeFunc(func(p []byte) (int, error) {
				if failed {
					laterWrites++
				} else if p[0] == 0 {
					failed = true
					return 7, io.ErrClosedPipe
				}
				return len(p), nil
			})
			var lanes []*loopbackLane
			err := runBuffered(&in, out, &diag, func(string) Lane {
				l := &loopbackLane{}
				lanes = append(lanes, l)
				return l
			})
			if !failed || !errors.Is(err, io.ErrClosedPipe) || laterWrites != 0 || diag.Len() != 0 {
				t.Fatalf("failed=%t run error=%v subsequent writes=%d diagnostics=%q", failed, err, laterWrites, diag.String())
			}
			for _, l := range lanes {
				if l.closed != 1 {
					t.Fatal("lane not closed exactly once")
				}
			}
		})
	}
}

func TestShortJSONWriteStopsLaterCallbackAndReply(t *testing.T) {
	writes := 0
	var lanes []*recordingLane
	b := newBridge(writeFunc(func(p []byte) (int, error) {
		writes++
		if writes == 2 { // First connect ACK succeeds; the next record is torn.
			return 3, nil
		}
		return len(p), nil
	}), bufferSink{io.Discard}, func(string) Lane {
		l := &recordingLane{}
		lanes = append(lanes, l)
		return l
	})
	requireOK(t, b.connect(command{Cmd: "connect"}))
	_, first := b.dispatch([]byte(`{"cmd":"ping"}`))
	second := lanes[0].message("peer", "", []byte{1})
	_, third := b.dispatch([]byte(`{"cmd":"ping"}`))
	if !errors.Is(first, io.ErrShortWrite) || second != first || third != first || writes != 2 {
		t.Fatalf("errors=%v/%v/%v underlying writes=%d", first, second, third, writes)
	}
}

func TestNonPublishCommandsKeepLegacyTopicValidation(t *testing.T) {
	var out, diag bytes.Buffer
	input := strings.NewReader(`{"cmd":"ping","id":1,"Topic":{},"topic":"later string"}` + "\n" +
		`{"cmd":"subscribe","id":2,"Topic":"legacy alias"}` + "\n")
	requireOK(t, runBuffered(input, &out, &diag, nil))
	dec := json.NewDecoder(&out)
	var invalid, subscribe record
	requireOK(t, dec.Decode(&invalid))
	requireOK(t, dec.Decode(&subscribe))
	if invalid["event"] != "error" || invalid["reason"] != "Invalid JSON" || invalid["cmd"] != nil || invalid["id"] != nil {
		t.Fatalf("invalid legacy topic was not rejected: %v", invalid)
	}
	if subscribe["event"] != "error" || subscribe["reason"] != "Not connected." || subscribe["cmd"] != "subscribe" || subscribe["id"] != float64(2) {
		t.Fatalf("legacy topic alias was not recognized: %v", subscribe)
	}
}

func TestPublishBase64UsesJSCodeUnitsAndJSONEscapes(t *testing.T) {
	for _, tc := range []struct{ raw, want string }{
		{`"𠑑=="`, "\x01"},                    // Literal scalar: low bytes of D841 DC51 are 'A' 'Q'.
		{`"\ud841\udc51=="`, "\x01"},         // Same scalar escaped.
		{`"\ud841Q=="`, "\x01"},              // Lone high surrogate: 'A'.
		{`"\udc51Q=="`, "A"},                 // Lone low surrogate: 'Q'.
		{`"Q\u013dQ=="`, ""},                 // Low byte '=' stops before the second sextet.
		{`"\/w=="`, "\xff"},                  // Escaped slash is an alphabet digit.
		{`"\\u0041Q=="`, "\xbb\x4d\x38\xd5"}, // Literal backslash does not introduce a Unicode escape.
	} {
		payload, reason := decodeBase64Payload(json.RawMessage(tc.raw))
		if reason != "" || payload == nil || string(payload) != tc.want {
			t.Errorf("%s: got %x / %q, want %x", tc.raw, payload, reason, tc.want)
		}
	}
	for _, raw := range []string{"", "null", "123", "[]", `""`} {
		if data, reason := decodeBase64Payload(json.RawMessage(raw)); data != nil || reason != "payloadBase64 is required." {
			t.Errorf("%q: accepted empty or non-string publish payload", raw)
		}
	}
}

type blockedPublishLane struct {
	recordingLane
	entered bool
	result  chan error
}

func (l *blockedPublishLane) Publish(string, []byte, bool) error {
	l.entered = true
	return <-l.result
}

func TestPublishWaitsForControlResultBeforeReplyAndPipelinedPing(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		lane := &blockedPublishLane{result: make(chan error, 1)}
		input := strings.NewReader("{\"cmd\":\"connect\",\"identifier\":\"ctl\"}\n" +
			"{\"cmd\":\"publish\",\"topic\":\"topic\",\"payloadBase64\":\"AA==\",\"id\":7}\n{\"cmd\":\"ping\",\"id\":8}\n")
		done := make(chan error, 1)
		go func() {
			done <- runBuffered(input, &out, &diag, func(id string) Lane {
				if id == "ctl" {
					return lane
				}
				return &recordingLane{}
			})
		}()
		synctest.Wait()
		if !lane.entered || bytes.Count(out.Bytes(), []byte{'\n'}) != 1 || !bytes.Contains(out.Bytes(), []byte(`"cmd":"connect"`)) {
			t.Error("expected only the connect reply while the control publish was pending")
		}
		lane.result <- errors.New("private SDK failure")
		requireOK(t, <-done)
		dec := json.NewDecoder(&out)
		var connect, rejection, pong, end record
		for _, r := range []*record{&connect, &rejection, &pong, &end} {
			requireOK(t, dec.Decode(r))
		}
		if rejection["event"] != "error" || rejection["cmd"] != "publish" || rejection["id"] != float64(7) ||
			rejection["reason"] != "publish failed." || pong["type"] != "pong" || pong["id"] != float64(8) ||
			end["reason"] != "shutdown" || diag.Len() != 0 {
			t.Fatal("expected redacted publish rejection, queued pong and shutdown in order with no diagnostics")
		}
	})
}

type blockedUnsubscribeLane struct {
	recordingLane
	calls  chan [2]string
	result chan error
}

func (l *blockedUnsubscribeLane) Unsubscribe(topic, identifier string) error {
	l.calls <- [2]string{topic, identifier}
	return <-l.result
}

func TestUnsubscribeWaitsForReplacementControlLaneAndRedactsPrivateFailure(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		lane := &blockedUnsubscribeLane{calls: make(chan [2]string, 1), result: make(chan error, 1)}
		in := strings.NewReader("{\"cmd\":\"connect\",\"identifier\":\"old\"}\n" +
			"{\"cmd\":\"connect\",\"identifier\":\" new \"}\n{\"cmd\":\"unsubscribe\",\"topic\":\" target \",\"id\":7}\n" +
			"{\"cmd\":\"ping\",\"id\":8}\n")
		done := make(chan error, 1)
		go func() {
			done <- runBuffered(in, &out, &diag, func(id string) Lane {
				if id == "new" {
					return lane
				}
				return &recordingLane{}
			})
		}()
		synctest.Wait()
		if len(lane.calls) != 1 || <-lane.calls != [2]string{"target", "new"} ||
			bytes.Count(out.Bytes(), []byte{'\n'}) != 2 || len(done) != 0 {
			t.Error("unsubscribe did not remain pending on the replacement control lane before the pipelined ping")
		}
		lane.result <- errors.New("private SDK detail")
		requireOK(t, <-done)
		dec := json.NewDecoder(&out)
		var first, second, rejection, pong, end record
		for _, r := range []*record{&first, &second, &rejection, &pong, &end} {
			requireOK(t, dec.Decode(r))
		}
		if rejection["event"] != "error" || rejection["cmd"] != "unsubscribe" || rejection["id"] != float64(7) ||
			rejection["reason"] != "unsubscribe failed." || pong["type"] != "pong" || pong["id"] != float64(8) ||
			end["reason"] != "shutdown" || diag.Len() != 0 {
			t.Fatalf("unexpected unsubscribe result or diagnostics: %v / %v / %v / %q", rejection, pong, end, &diag)
		}
	})
}

type rejectingLane struct{ recordingLane }

func (*rejectingLane) Subscribe(string) error { return errors.New("private SDK detail") }
func (*rejectingLane) BeginSend(string, []byte) (func() error, error) {
	return nil, errors.New("private SDK detail")
}

func TestLaneRejectionLeavesCommandLoopAlive(t *testing.T) {
	var in, out, diag bytes.Buffer
	in.WriteString("{\"cmd\":\"connect\"}\n{\"cmd\":\"subscribe\",\"topic\":\"test\",\"id\":7}\n")
	in.Write(sendFrame([]byte{1}))
	in.WriteString("{\"cmd\":\"ping\",\"id\":8}\n")
	requireOK(t, runBuffered(&in, &out, &diag, func(string) Lane { return &rejectingLane{} }))
	dec := json.NewDecoder(&out)
	ack, failure := nextDefaultBulkReply(t, dec), nextDefaultBulkReply(t, dec)
	pong, end := nextDefaultBulkReply(t, dec), nextDefaultBulkReply(t, dec)
	if ack["event"] != "ok" || failure["event"] != "error" || failure["cmd"] != "subscribe" || failure["id"] != 7.0 ||
		pong["type"] != "pong" || pong["id"] != 8.0 || end["reason"] != "shutdown" ||
		diag.String() != "Bulk queue send failed: send rejected.\n" || failure["reason"] != "subscribe failed." || dec.Decode(&end) != io.EOF {
		t.Fatalf("unexpected rejection sequence: %v %v %v %v / %s", ack, failure, pong, end, &diag)
	}
}
