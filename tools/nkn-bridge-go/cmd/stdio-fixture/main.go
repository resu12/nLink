// stdio-fixture is a test peer, not a deployable NKN bridge.
package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strings"
	"sync/atomic"
	"time"

	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

type fixtureLane struct {
	id                 string
	rpc                string
	tls                bool
	message            stdio.MessageCallback
	disconnected       func(bool) error
	stopped            chan struct{}
	heldLane           string
	gates              map[string]chan func() error
	fanout             *fixtureFanoutGate
	transientAttempted atomic.Bool
	sequenceEntries    atomic.Uint64
}

// connect constructs control, media, bulk in that order. Give each triplet
// separate media/bulk gates; only that connection's control can release them.
func newFixtureLanes() func(string) stdio.Lane {
	next := 0
	var gates map[string]chan func() error
	var control *fixtureLane
	return func(id string) stdio.Lane {
		l := &fixtureLane{id: id, stopped: make(chan struct{})}
		switch next {
		case 0:
			control = l
			gates = make(map[string]chan func() error)
			for _, key := range []string{"control", "media", "bulk", "bulk-1", "bulk-2", "bulk-3", "bulk-4"} {
				gates[key] = make(chan func() error, 1)
			}
		case 1:
			l.heldLane = "media"
		case 2:
			l.heldLane = "bulk"
		}
		l.gates = gates
		next = (next + 1) % 3
		if l.heldLane == "bulk" && id == "round-robin-fixture-bulk" {
			l.fanout = &fixtureFanoutGate{admission: make(chan struct{}, 1)}
			control.fanout = l.fanout
			return &roundRobinLane{fixtureLane: l}
		}
		if id == "no-unsubscribe-fixture" && l.heldLane == "" {
			return struct {
				stdio.Lane
				stdio.Publisher
				stdio.DirectSender
			}{l, l, l} // Hide only unsubscribe, as in the Node fixture.
		}
		return l
	}
}

// Only the opt-in RPC fixtures supply bootstrap options. No network client is opened.
func (l *fixtureLane) SetFixtureRPC(rpc string, tls bool) {
	l.rpc, l.tls = rpc, tls
}

func (l *fixtureLane) Start(ready func(string) error, message stdio.MessageCallback, disconnected func(bool) error) error {
	l.message, l.disconnected = message, disconnected
	if l.rpc != "" && (l.rpc == os.Getenv("NLINK_FIXTURE_UNREADY_RPC") ||
		(!l.tls && l.rpc == os.Getenv("NLINK_FIXTURE_TLS_ONLY_RPC"))) {
		return nil
	}
	return ready(l.id + ".fixture")
}

func (l *fixtureLane) SetSDKErrorHandlers(connectFailed, wsError func()) {
	if os.Getenv("NLINK_FIXTURE_HEALTH_SDK_ERRORS") != "1" {
		return
	}
	observe := wsError // One WS error on each of media and bulk.
	if l.heldLane == "" {
		observe = connectFailed
	}
	time.AfterFunc(time.Second, func() {
		select {
		case <-l.stopped:
		default:
			observe()
		}
	})
}

func (l *fixtureLane) receive(source, topic string, data []byte) error {
	return l.message.Observe(source, topic, data)
}

type fixtureFanoutGate struct {
	admission         chan struct{} // Serialize marker publication and admission with control release.
	pending           chan struct{}
	notReadyAttempted bool
}

func (g *fixtureFanoutGate) lock()   { g.admission <- struct{}{} }
func (g *fixtureFanoutGate) unlock() { <-g.admission }

type roundRobinLane struct{ *fixtureLane }

func (l *roundRobinLane) ReadyClientIDs() []string { return []string{"sub-2", "", "sub-10"} }

func (l *roundRobinLane) publishCall(source string, args []byte) error {
	published, err := l.message.Publish(source, "", args)
	if err == nil && !published {
		return errors.New("fixture lane closed")
	}
	return err
}

func rejectAllSubclients(dst string) bool {
	return dst == "rr-reject-all.fixture" || dst == "rr-fanout-refused.fixture" || dst == "rr-fanout-not-ready-once.fixture"
}

func (l *roundRobinLane) BeginSendWithClient(id, dst string, data []byte, noReply bool, messageID []byte) (func() error, error) {
	select {
	case <-l.stopped:
		return nil, errors.New("fixture lane closed")
	default:
	}
	options := map[string]any{"noReply": noReply}
	if messageID != nil {
		options["messageId"] = messageID
	}
	args, err := json.Marshal([]any{id, dst, data != nil, data, options})
	if err != nil {
		return nil, err
	}
	if err := l.publishCall("bulk-subclient-call.fixture", args); err != nil {
		return nil, err
	}
	if rejectAllSubclients(dst) || (dst == "rr-reject-original.fixture" && id == "") {
		return func() error { return errors.New("fixture subclient refused") }, nil
	}
	return nil, nil
}

func (l *roundRobinLane) BeginDirectSend(dst string, data []byte, noReply bool) (func() error, error) {
	if !rejectAllSubclients(dst) && dst != "rr-reject-original.fixture" {
		return l.fixtureLane.BeginDirectSend(dst, data, noReply)
	}
	select {
	case <-l.stopped:
		return nil, errors.New("fixture lane closed")
	default:
	}
	args, err := json.Marshal([]any{dst, data != nil, data, map[string]bool{"noReply": noReply}})
	if err != nil {
		return nil, err
	}
	refused := dst == "rr-fanout-refused.fixture"
	if !refused && dst != "rr-fanout-not-ready-once.fixture" {
		return nil, l.publishCall("bulk-fanout-call.fixture", args)
	}
	g := l.fanout
	g.lock()
	defer g.unlock()
	// Reconnect may have retired this lane while the call waited for admission.
	select {
	case <-l.stopped:
		return nil, errors.New("fixture lane closed")
	default:
	}
	if err := l.publishCall("bulk-fanout-call.fixture", args); err != nil {
		return nil, err
	}
	if !refused && g.notReadyAttempted {
		return nil, nil
	}
	if g.pending != nil {
		return nil, errors.New("fanout gate already occupied")
	}
	released := make(chan struct{})
	g.pending = released
	reject := stdio.ErrBulkNotReady
	if refused {
		reject = errors.New("Fixture fanout refused.")
	} else {
		g.notReadyAttempted = true
	}
	return func() error {
		select {
		case <-released:
			return reject
		case <-l.stopped:
			select {
			case <-released:
				return reject
			default:
				return errors.New("fixture lane closed")
			}
		}
	}, nil
}

func (l *fixtureLane) Subscribe(topic string) error {
	// Same SDK stimulus as tests/nLink.SmokeTests.Core/Fixtures/bridge-receive-sdk.cjs.
	return l.receive("sender.fixture", topic, []byte{0, 10, 13, 128, 255})
}

func (l *fixtureLane) Publish(topic string, payload []byte, txPool bool) error {
	args, err := json.Marshal([]any{topic, payload != nil, map[string]bool{"txPool": txPool}})
	if err != nil {
		return err
	}
	if err := l.receive("publish-enter.fixture", "", args); err != nil {
		return err
	}
	if topic == "publish-reject.fixture" {
		if err := l.receive("publish-reject.fixture", "", payload); err != nil {
			return err
		}
		return errors.New("Fixture publish refused.")
	}
	return l.receive("publish-return.fixture", "", payload)
}

func (l *fixtureLane) BeginDirectSend(dst string, data []byte, noReply bool) (func() error, error) {
	if dst != "json-send.fixture" && dst != "json-send-reject.fixture" {
		return l.BeginSend(dst, data)
	}
	select {
	case <-l.stopped:
		return nil, errors.New("fixture lane closed")
	default:
	}
	args, err := json.Marshal([]any{dst, data != nil, map[string]bool{"noReply": noReply}})
	if err != nil {
		return nil, err
	}
	if err := l.receive("json-send-enter.fixture", "", args); err != nil {
		return nil, err
	}
	return func() error {
		select {
		case <-l.stopped:
			return errors.New("fixture lane closed")
		default:
		}
		if dst == "json-send-reject.fixture" {
			if err := l.receive("json-send-rejected.fixture", "", data); err != nil {
				return err
			}
			return errors.New("Fixture send refused.")
		}
		return l.receive("json-send-return.fixture", "", data)
	}, nil
}

func (l *fixtureLane) Unsubscribe(topic, identifier string) error {
	args, err := json.Marshal([]string{topic, identifier})
	if err != nil {
		return err
	}
	if err := l.receive("unsubscribe-enter.fixture", "", args); err != nil {
		return err
	}
	reason, rejected := strings.CutPrefix(topic, "reject:")
	if !rejected || reason == "" {
		return l.receive("unsubscribe-return.fixture", "", args)
	}
	if err := l.receive("unsubscribe-reject.fixture", "", args); err != nil {
		return err
	}
	switch reason {
	case "Duplicate subscription", "SDK refused the operation":
		return stdio.UnsubscribeRejection(reason) // Fixed public test stimuli only.
	default:
		return errors.New(reason)
	}
}

func (l *fixtureLane) BeginSend(destination string, data []byte) (func() error, error) {
	select {
	case <-l.stopped:
		return nil, errors.New("fixture lane closed")
	default:
	}
	if destination == "release-bulk-fanout.fixture" && l.fanout != nil {
		if l.heldLane != "" {
			return nil, errors.New("wrong fixture lane")
		}
		g := l.fanout
		g.lock()
		defer g.unlock()
		if g.pending == nil {
			return nil, errors.New("no held fixture send")
		}
		close(g.pending)
		g.pending = nil
		return nil, nil
	}
	name, fixture := strings.CutSuffix(destination, ".fixture")
	action, key, _ := strings.Cut(name, "-")
	gate := l.gates[key]
	switch {
	case fixture && action == "hold" && gate != nil:
		lane, _, _ := strings.Cut(key, "-")
		if lane == "control" {
			lane = "" // The unsuffixed fixture lane is control.
		}
		if lane != l.heldLane {
			return nil, errors.New("wrong fixture lane")
		}
		entered, published := make(chan struct{}), make(chan error, 1)
		var entryErr error
		release := func() error {
			// Media entry can overlap a control release; never echo ahead of the marker.
			select {
			case <-entered:
			case <-l.stopped:
				return errors.New("fixture lane closed")
			}
			if entryErr != nil {
				return entryErr
			}
			select {
			case <-l.stopped:
				return errors.New("fixture lane closed")
			default:
			}
			// The Node fixture echoes inline on release, before the next command.
			err := l.receive(destination, "", data)
			published <- err
			return err
		}
		select {
		case gate <- release:
		default:
			return nil, errors.New("fixture gate unavailable")
		}
		entryErr = l.receive("entered-"+key+".fixture", "", data)
		close(entered)
		if entryErr != nil {
			return nil, entryErr
		}
		return func() error {
			select {
			case err := <-published:
				return err
			case <-l.stopped:
			}
			// Retirement cannot undo an echo already published by release.
			select {
			case err := <-published:
				return err
			default:
				return errors.New("fixture lane closed")
			}
		}, nil
	case fixture && action == "release" && gate != nil:
		releaser := ""
		if key == "control" {
			releaser = "media" // Independent of the control FIFO under test.
		}
		if l.heldLane != releaser {
			return nil, errors.New("wrong fixture lane")
		}
		select {
		case release := <-gate:
			return nil, release()
		default:
			return nil, errors.New("no held fixture send")
		}
	}
	if destination == "disconnect.fixture" || destination == "close.fixture" {
		return nil, l.disconnected(destination == "close.fixture")
	}
	if destination == "topic-loopback.fixture" {
		return nil, l.receive(destination, "ver=4;b=123", data)
	}
	if l.heldLane == "bulk" && destination == "transient-always.fixture" {
		if err := l.receive("attempted-exhaustion.fixture", "", data); err != nil {
			return nil, err
		}
		return nil, stdio.ErrBulkNotReady
	}
	if l.heldLane == "bulk" && (destination == "transient-once.fixture" || destination == "transient-sequence.fixture") {
		var notReady bool
		if destination == "transient-once.fixture" {
			notReady = !l.transientAttempted.Swap(true)
		} else {
			n := l.sequenceEntries.Add(1)
			notReady = n == 1 || n == 2 || n == 4
		}
		if notReady {
			if err := l.receive("attempted-transient.fixture", "", data); err != nil {
				return nil, err
			}
			return nil, stdio.ErrBulkNotReady
		}
		return nil, l.receive(destination, "", data)
	}
	if destination != "loopback.fixture" {
		return nil, errors.New("offline fixture has no outbound peer")
	}
	return nil, l.receive(destination, "", data)
}
func (l *fixtureLane) Close() { close(l.stopped) }

func main() {
	if err := stdio.Run(os.Stdin, os.Stdout, os.Stderr, newFixtureLanes()); err != nil {
		printed := make(chan struct{})
		go func() {
			fmt.Fprintln(os.Stderr, err)
			close(printed)
		}()
		select {
		case <-printed:
		case <-time.After(stdio.DiagnosticWriteTimeout):
			// stderr is best-effort; exit also retires the blocked writer.
		}
		os.Exit(1)
	}
}
