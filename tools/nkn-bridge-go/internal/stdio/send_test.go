package stdio

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"strings"
	"testing"
	"testing/synctest"
	"unicode/utf8"
)

type pendingDirectLane struct {
	recordingLane
	admit     chan struct{}
	result    chan error
	completed bool
	noReply   bool
}

type captureDirectLane struct{ recordingLane }

func (l *captureDirectLane) BeginDirectSend(dst string, data []byte, noReply bool) (func() error, error) {
	l.destinations = append(l.destinations, dst)
	return nil, nil
}

func TestDirectSendDestinationIdentity(t *testing.T) {
	for _, tc := range []struct{ raw, want string }{
		{`"peer\ud800"`, ""}, {`"peer\udc00"`, ""}, {`[["peer\ud800"]]`, ""},
		{`"peer�"`, "peer�"}, {`"peer\ufffd"`, "peer�"}, {`"peer\ud83d\udc1f"`, "peer🐟"},
		{`"peer\\ud800"`, `peer\ud800`}, {`["�",{"\ud800":"\udc00"}]`, "�,[object Object]"},
		{`[1e1000,"\ud800"]`, ""}, {`"\ud83d\udc1f\ufffd"`, "🐟�"},
		{"\"peer\xff\"", ""}, {"[[\"peer\xe2\x82\"]]", ""},
		{"[\"�\",{\"\xff\":\"\xff\"}]", "�,[object Object]"},
	} {
		t.Run(tc.raw, func(t *testing.T) {
			var out, diag bytes.Buffer
			b := newBridge(&out, bufferSink{&diag}, nil)
			lane := &captureDirectLane{}
			b.current = &session{lanes: [3]Lane{lane, &recordingLane{}, &recordingLane{}}}
			_, err := b.dispatch([]byte(`{"cmd":"send","id":"ref","destination":` + tc.raw + `,"payloadBase64":"AQ=="}`))
			requireOK(t, err)
			var reply record
			requireOK(t, json.Unmarshal(out.Bytes(), &reply))
			if reply["cmd"] != "send" || reply["id"] != "ref" {
				t.Fatal(reply)
			}
			if tc.want == "" {
				reason := "destination contains an unpaired surrogate."
				if !utf8.ValidString(tc.raw) {
					reason = "destination contains invalid UTF-8."
				}
				if len(lane.destinations) != 0 || reply["event"] != "error" || reply["reason"] != reason {
					t.Fatalf("unexpected SDK call or rejection: %q / %v", lane.destinations, reply)
				}
			} else if len(lane.destinations) != 1 || lane.destinations[0] != tc.want || reply["event"] != "ok" {
				t.Fatalf("wrong destination or reply: %q / %v", lane.destinations, reply)
			}
		})
	}
}

func (l *pendingDirectLane) BeginDirectSend(dst string, data []byte, noReply bool) (func() error, error) {
	if l.admit != nil {
		<-l.admit
	}
	l.destinations = append(l.destinations, dst)
	l.sent = append(l.sent, bytes.Clone(data))
	l.noReply = noReply
	return func() error {
		err, open := <-l.result
		l.completed = true
		if !open {
			return errors.New("lane closed")
		}
		return err
	}, nil
}

func TestDirectSendEntryBeforeImmediateEOF(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		in, parent := io.Pipe()
		lane := &pendingDirectLane{admit: make(chan struct{}), result: make(chan error)}
		entriesAtClose := -1
		lane.onClose = func() { entriesAtClose = len(lane.destinations); close(lane.result) }
		done := make(chan error, 1)
		go func() {
			done <- Run(in, &out, bufferSink{&diag}, func(id string) Lane {
				if id == "ctl-media" {
					return lane
				}
				return &recordingLane{}
			})
		}()
		_, err := io.WriteString(parent, "{\"cmd\":\"connect\",\"identifier\":\"ctl\"}\n{\"cmd\":\"send\",\"channel\":\"media\",\"destination\":\"peer\",\"payloadBase64\":\"AQ==\",\"id\":7}\n")
		requireOK(t, err)
		requireOK(t, parent.Close())
		synctest.Wait() // Admission has not finished; EOF is already available.
		close(lane.admit)
		requireOK(t, <-done)
		if entriesAtClose != 1 || !lane.completed || strings.Contains(out.String(), "\"id\":7") || strings.Count(out.String(), "\"reason\":\"shutdown\"") != 1 {
			t.Fatalf("SDK entries at closure: %d, completed: %t, output: %s", entriesAtClose, lane.completed, &out)
		}
	})
}

func TestDirectSendBadHeaderDiscardsLookaheadNotLaterInput(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diag bytes.Buffer
		in, parent := io.Pipe()
		defer parent.Close()
		lane := &pendingDirectLane{result: make(chan error, 1)}
		done := make(chan error, 1)
		go func() {
			done <- Run(in, &out, bufferSink{&diag}, func(id string) Lane {
				if id == "ctl-media" {
					return lane
				}
				return &recordingLane{}
			})
		}()
		_, err := io.WriteString(parent, "{\"cmd\":\"connect\",\"identifier\":\"ctl\"}\n{\"cmd\":\"send\",\"channel\":\"media\",\"destination\":\"peer\",\"payloadBase64\":\"AQ==\",\"id\":7}\n")
		requireOK(t, err)
		synctest.Wait()
		header := make([]byte, 16)
		header[1] = 99
		_, err = parent.Write(header)
		requireOK(t, err)
		_, err = io.WriteString(parent, "{\"cmd\":\"ping\",\"id\":\"already-buffered\"}\n")
		requireOK(t, err)
		synctest.Wait()
		lane.result <- nil
		synctest.Wait()
		if !strings.Contains(diag.String(), "Unsupported binary frame protocol: 99") {
			t.Fatal("missing bad-header diagnostic")
		}
		_, err = io.WriteString(parent, "{\"cmd\":\"ping\",\"id\":\"later\"}\n{\"cmd\":\"shutdown\"}\n")
		requireOK(t, err)
		requireOK(t, <-done)
		if strings.Contains(out.String(), "already-buffered") || strings.Count(out.String(), "\"id\":\"later\"") != 1 {
			t.Fatalf("wrong recovery boundary: %s", &out)
		}
	})
}

func TestBadHeaderDiscardsCompletedReadButKeepsItsError(t *testing.T) {
	s := &sendInput{
		pending: make(chan inputChunk, 1),
		queued:  []inputChunk{{data: []byte("discard")}}, size: 7,
	}
	s.pending <- inputChunk{data: []byte("discard too"), err: io.ErrUnexpectedEOF}
	s.discardBuffered(false)
	if n, err := s.Read(make([]byte, 16)); n != 0 || err != io.ErrUnexpectedEOF || s.pending != nil || s.size != 0 {
		t.Fatalf("discard left %d bytes, error %v, pending %t, retained size %d", n, err, s.pending != nil, s.size)
	}
}

func TestDirectSendOversizedJSONDiscardsOnlyBufferedLine(t *testing.T) {
	const tail = `{"cmd":"ping","id":"rejected-tail"}`
	const next = "{\"cmd\":\"ping\",\"id\":\"buffered-next\"}\n"
	for _, tc := range []struct {
		name   string
		chunks []string
	}{
		{"newline-and-next-in-one-chunk", []string{tail, "\n" + next}},
		{"newline-at-chunk-end", []string{tail + "\n", next}},
		{"no-buffered-newline", []string{tail}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var out, diag bytes.Buffer
				in, parent := io.Pipe()
				defer parent.Close()
				lane := &pendingDirectLane{result: make(chan error, 1)}
				done := make(chan error, 1)
				go func() {
					done <- Run(in, &out, bufferSink{&diag}, func(id string) Lane {
						if id == "ctl-media" {
							return lane
						}
						return &recordingLane{}
					})
				}()
				write := func(s string) {
					t.Helper()
					_, err := io.WriteString(parent, s)
					requireOK(t, err)
				}
				write("{\"cmd\":\"connect\",\"identifier\":\"ctl\"}\n{\"cmd\":\"send\",\"channel\":\"media\",\"destination\":\"peer\",\"payloadBase64\":\"AQ==\",\"id\":7}\n")
				synctest.Wait()
				const head = `{"cmd":"ping","id":"oversized"}`
				write(head + strings.Repeat(" ", maxJSONLine-len(head)))
				write(" ") // Cross the limit in a chunk without LF.
				for _, s := range tc.chunks {
					write(s)
				}
				synctest.Wait()
				lane.result <- nil
				synctest.Wait()
				if !strings.Contains(out.String(), `"reason":"line too large"`) {
					t.Fatal("oversize rejection waited for a future write")
				}
				write("{\"cmd\":\"ping\",\"id\":\"later\"}\n{\"cmd\":\"shutdown\"}\n")
				requireOK(t, <-done)
				var pongs []string
				errors := 0
				dec := json.NewDecoder(&out)
				for {
					var r record
					if err := dec.Decode(&r); err == io.EOF {
						break
					} else {
						requireOK(t, err)
					}
					if r["event"] == "error" {
						errors++
						if r["reason"] != "line too large" || r["id"] != "oversized" || r["cmd"] != "ping" {
							t.Fatalf("wrong rejection: %v", r)
						}
					}
					if r["type"] == "pong" {
						pongs = append(pongs, r["id"].(string))
					}
				}
				want := "later"
				if tc.name != "no-buffered-newline" {
					want = "buffered-next,later"
				}
				if errors != 1 || strings.Join(pongs, ",") != want {
					t.Fatalf("got %d errors and pongs %v; want one error and %s", errors, pongs, want)
				}
			})
		})
	}
}

func TestOversizedJSONKeepsSuffixOfCompletedLookahead(t *testing.T) {
	const next = "next\n"
	s := &sendInput{
		source:  io.NopCloser(strings.NewReader("more input")),
		scratch: []byte("discard\n" + next),
		pending: make(chan inputChunk, 1),
	}
	s.pending <- inputChunk{data: s.scratch}
	s.discardBuffered(true)
	if s.size != len(next) {
		t.Fatalf("retained %d bytes, want %d", s.size, len(next))
	}
	// A new watch must not overwrite the suffix of the previous scratch read.
	requireOK(t, s.retain(<-s.watch()))
	got, err := io.ReadAll(s)
	requireOK(t, err)
	if string(got) != next+"more input" {
		t.Fatalf("wrong retained input: %q", got)
	}
}

func TestDirectSendWaitsForSDKOrFatalOutput(t *testing.T) {
	for _, outcome := range []string{"rejection", "stdout-loss", "stdin-eof", "stdin-limit"} {
		t.Run(outcome, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var lines, diag bytes.Buffer
				out := writeFunc(func(p []byte) (int, error) {
					if p[0] == 0 {
						return 0, io.ErrClosedPipe
					}
					return lines.Write(p)
				})
				media := &pendingDirectLane{result: make(chan error, 1)}
				media.onClose = func() { close(media.result) }
				control := &recordingLane{}
				input, parent := io.Pipe()
				defer parent.Close()
				done := make(chan error, 1)
				go func() {
					done <- Run(input, out, bufferSink{&diag}, func(id string) Lane {
						switch id {
						case "ctl":
							return control
						case "ctl-media":
							return media
						default:
							return &recordingLane{}
						}
					})
				}()
				_, err := io.WriteString(parent, "{\"cmd\":\"connect\",\"identifier\":\"ctl\"}\n"+
					"{\"command\":\" send \",\"id\":7,\"destination\":[\" dst \"],\"channel\":\"Media\",\"payloadBase64\":\"-_8\",\"Topic\":{}}\n")
				requireOK(t, err)
				synctest.Wait()
				// Arrives after SDK entry, not in the same buffered stdin read.
				const tail = "{\"cmd\":\"ping\",\"id\":8}\n{\"cmd\":\"shutdown\"}\n"
				_, err = io.WriteString(parent, tail)
				requireOK(t, err)
				synctest.Wait()
				if !media.noReply || len(media.destinations) != 1 || media.destinations[0] != "dst" ||
					!bytes.Equal(media.sent[0], []byte{0xfb, 0xff}) || media.completed ||
					bytes.Count(lines.Bytes(), []byte{'\n'}) != 1 || !strings.Contains(lines.String(), "\"cmd\":\"connect\"") {
					t.Fatal("expected a pending direct media send, only the connect ACK, and no pipelined pong")
				}
				if outcome == "stdout-loss" {
					if err := control.message("peer", "", []byte{1}); !errors.Is(err, io.ErrClosedPipe) {
						t.Fatal(err)
					}
					synctest.Wait()
					select {
					case err := <-done:
						if !errors.Is(err, io.ErrClosedPipe) || media.closed != 1 || !media.completed ||
							bytes.Count(lines.Bytes(), []byte{'\n'}) != 1 {
							t.Fatalf("pending send was not retired cleanly: %v, %s", err, &lines)
						}
					default:
						media.result <- nil // Let a broken implementation unwind.
						t.Fatal("stdout failure did not interrupt the pending direct send")
					}
					return
				}
				if outcome == "stdin-eof" || outcome == "stdin-limit" {
					if outcome == "stdin-eof" {
						requireOK(t, parent.Close())
					} else {
						// The queued ping and shutdown count toward the same byte limit.
						_, err = parent.Write(make([]byte, maxHeldSendInput-len(tail)))
						requireOK(t, err)
						synctest.Wait()
						if media.completed || media.closed != 0 {
							t.Fatal("send was retired at, not above, the lookahead limit")
						}
						_, err = parent.Write([]byte{0})
						requireOK(t, err)
					}
					err := <-done
					if media.closed != 1 || !media.completed || strings.Contains(lines.String(), "\"id\":7") || strings.Contains(lines.String(), "\"type\":\"pong\"") {
						t.Fatal("expected the held send to be joined without ACK or later dispatch")
					}
					if outcome == "stdin-eof" {
						requireOK(t, err)
						if strings.Count(lines.String(), "\"reason\":\"shutdown\"") != 1 {
							t.Fatal("wrong shutdown count")
						}
					} else if err == nil || err.Error() != "stdin backlog exceeded while waiting for send" {
						t.Fatalf("missing bounded-backlog failure: %v", err)
					}
					return
				}
				media.result <- errors.New("private SDK detail")
				requireOK(t, <-done)
				dec := json.NewDecoder(&lines)
				var connect, rejection, pong, end record
				for _, r := range []*record{&connect, &rejection, &pong, &end} {
					requireOK(t, dec.Decode(r))
				}
				if rejection["event"] != "error" || rejection["cmd"] != " send " || rejection["id"] != float64(7) ||
					rejection["reason"] != "send failed." || pong["type"] != "pong" || pong["id"] != float64(8) ||
					end["reason"] != "shutdown" || diag.Len() != 0 {
					t.Fatal("expected one redacted, correlated rejection before the queued pong and shutdown")
				}
			})
		})
	}
}
