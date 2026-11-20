package stdio

import (
	"bufio"
	"bytes"
	"errors"
	"io"
	"slices"
	"sync"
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
	for _, position := range []string{"head", "follower", "publishing-head", "publishing-wait"} {
		t.Run(position, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				var output, diag bytes.Buffer
				blocked := "blocked"
				if position == "publishing-wait" {
					blocked = "blocked-wait"
				}
				old := &closeOnlyControlLane{headDone: make(chan struct{}), entered: make(chan struct{}), stopped: make(chan struct{}), publishing: position == "publishing-head" || position == "publishing-wait"}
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
					if position == "publishing-wait" {
						// Exercise completion, not the existing stuck-BeginSend interrupt.
						select {
						case b.current.control.admission <- struct{}{}:
							<-b.current.control.admission
						default:
							done <- errors.New("returned wait still owns admission")
							return
						}
					}
					if err := send("must-not-send", []byte{3}); err != nil {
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
				if !slices.Equal(old.destinations, want) || old.closed != 1 || diag.Len() != 0 {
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

		// Hold the real admission boundary, settle the head, and let the worker pop its follower.
		old.control.admission <- struct{}{}
		close(lanes[0].stopped)
		synctest.Wait()
		if !old.control.active || len(old.control.waiting) != 0 || !slices.Equal(lanes[0].destinations, []string{"hold"}) {
			t.Fatal("the queued frame did not reach the gap between dequeue and SDK entry")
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
