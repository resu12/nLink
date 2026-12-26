// Package stdio implements the regular bridge protocol.
package stdio

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"regexp"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// MessageCallback reports whether an incoming message was written to stdout.
// A retired session's callback returns (false, nil); this is not a send receipt.
type MessageCallback func(source, topic string, data []byte, arrived time.Time) (published bool, err error)

// LaneConfig belongs to one RPC attempt, not the lifetime of the process.
type LaneConfig struct {
	Channel, Identifier string
	Subclients          int
	RPC                 string
	TLS                 bool
}

// An identity is bound once per connect. The factory must consume the seed
// synchronously; fallback attempts keep the factory, never the seed input.
type LaneFactory func(LaneConfig) Lane
type BindIdentity func(seed []byte) (LaneFactory, error)

// Publish timestamps an immediate callback. A buffered SDK reader passes
// the original observation directly instead, before waiting for stdout.
func (m MessageCallback) Publish(source, topic string, data []byte) (bool, error) {
	return m(source, topic, data, time.Now())
}

// Observe ignores retired messages but preserves publication errors.
func (m MessageCallback) Observe(source, topic string, data []byte) error {
	_, err := m.Publish(source, topic, data)
	return err
}

// Lanes may call back synchronously or from another goroutine. On queued lanes,
// Close must interrupt pending sends and reject sends after closure.
type Lane interface {
	Start(ready func(address string) error, message MessageCallback, disconnected func(closed bool) error) error
	Subscribe(topic string) error
	// BeginSend performs the actual lane admission before returning. A nil wait
	// means the send completed inline; otherwise wait finishes that same send.
	BeginSend(destination string, data []byte) (wait func() error, err error)
	Close()
}

// Publisher is an optional control-lane capability. Publish returns the SDK
// outcome, not proof that a subscriber received the payload.
type Publisher interface {
	Publish(topic string, payload []byte, txPool bool) error
}

func awaitSend(wait func() error, err error) error {
	if err != nil || wait == nil {
		return err
	}
	return wait()
}

var channels = [...]string{"control", "media", "bulk"}

type session struct {
	lanes                [3]Lane
	controlIdentifier    string
	addresses            [3]string
	readyEmitted         bool
	superseded           bool // Under publication, before the next RPC attempt is announced.
	control              controlQueue
	media                mediaQueue
	connectBulkSlots     int // Initial limit for this connection, not a request to start the queue.
	connectBulkSelection *bulkSelection
	bulk                 *bulkQueue // Created on a valid binary bulk frame or an explicit policy command.
}

type bridge struct {
	// Hold through an entire record or a change of owner, never across lane methods or stdin reads.
	publication          chan struct{}
	out                  protocolOutput
	diagnosticMu         sync.Mutex
	diagnostics          io.WriteCloser
	diagnosticsAbandoned atomic.Bool
	losses               chan string // Only current callbacks enqueue, under publication.
	lossesDone           chan struct{}
	newLane              func(identifier string) Lane
	identityLanes        BindIdentity
	sdkName              string // Empty only for the offline fixtures.
	input                *sendInput
	current              *session // Only the command loop replaces it; callbacks check it under publication.
	rpcCursor            int      // Rotate at RPC selection, before SDK identity validation.
	controlWindow        controlSendWindow
	mediaWindow          mediaSendWindow
	transportHealth      *transportHealthWindow // Only the opt-in fixture emits a partial transport-health summary.
}

func (b *bridge) recordTransportFrameSent() {
	if w := b.transportHealth; w != nil {
		w.mu.Lock()
		w.framesSent++
		w.mu.Unlock()
	}
}

// Writes are serialized by publication. The command reader can check failure
// without waiting for a healthy but backpressured stdout.
type protocolOutput struct {
	writer         io.Writer
	firstErr       atomic.Value
	failed         chan struct{}
	interruptInput io.Closer
}

func (o *protocolOutput) failure() error {
	err, _ := o.firstErr.Load().(error)
	return err
}

func (o *protocolOutput) Write(p []byte) (int, error) {
	if err := o.failure(); err != nil {
		return 0, err
	}
	n, err := o.writer.Write(p)
	if n != len(p) && err == nil {
		err = io.ErrShortWrite
	}
	if err != nil {
		err = fmt.Errorf("write bridge stdout: %w", err)
		o.firstErr.Store(err)
		close(o.failed) // Wake command handlers that are waiting outside a stdin read.
		if o.interruptInput != nil {
			_ = o.interruptInput.Close()
		}
	}
	return n, err
}

func newBridge(out io.Writer, diagnostics io.WriteCloser, newLane func(string) Lane) *bridge {
	return &bridge{publication: make(chan struct{}, 1), out: protocolOutput{writer: out, failed: make(chan struct{})}, diagnostics: diagnostics, newLane: newLane,
		controlWindow: controlSendWindow{ingressNow: time.Now}}
}

func (b *bridge) lockPublication()   { b.publication <- struct{}{} }
func (b *bridge) unlockPublication() { <-b.publication }

type command struct {
	Cmd                          any             `json:"-"` // Reply label; never used to select an operation.
	ID                           json.RawMessage `json:"-"`
	Identifier, ConnectID, Topic string
	Protocol                     json.RawMessage
	lanes                        LaneFactory
	bulkSendConcurrency          json.RawMessage // connect only; read by exact JSON key.
	healthConnectID              string          // Exact connectId for diagnostics; ConnectID retains legacy ready-event semantics.
	subclients                   [3]int
	rpcs                         []string
	rpcPreflight                 record // Opt-in connect progress, independent of health summaries.
	fallbackDelay                time.Duration
	seedHex, seedBase64          json.RawMessage
}

type record = map[string]any

const maxJSONLine = 256 * 1024

// Node's oversize diagnostic inspects at most 4096 UTF-16 code units, not
// a complete JSON object. Numeric request IDs are strings in this error only.
var (
	previewID  = regexp.MustCompile(`"id"\s*:\s*(?:"([^"]*)"|(-?[0-9]+))`)
	previewCmd = regexp.MustCompile(`"(?:cmd|command)"\s*:\s*"([^"]*)"`)
)

func oversizedLineError(prefix []byte) record {
	units := 0
	for i, r := range string(prefix) {
		if units >= 4096 {
			prefix = prefix[:i]
			break
		}
		units++
		if r > 0xffff {
			units++
		}
	}
	id, cmd := "", "<unknown>"
	if m := previewID.FindSubmatch(prefix); m != nil {
		id = string(m[1])
		if m[2] != nil {
			id = string(m[2])
		}
	}
	if m := previewCmd.FindSubmatch(prefix); m != nil && len(m[1]) != 0 {
		cmd = string(m[1])
	}
	return record{"event": "error", "id": id, "cmd": cmd, "reason": "line too large"}
}

// Inspect each available chunk before asking the pipe for more. With LF we
// know the record boundary. Without LF, crossing the limit discards the
// entire currently buffered fragment and reports immediately (as Node does).
func (b *bridge) readCommand(r *bufio.Reader) (bool, error) {
	var line []byte
	for {
		if _, err := r.Peek(1); err != nil {
			return false, err
		}
		chunk, _ := r.Peek(r.Buffered())
		end := bytes.IndexByte(chunk, '\n')
		terminated := end >= 0
		if !terminated {
			end = len(chunk)
		}
		left := maxJSONLine - len(line)
		consume := end
		if terminated {
			consume++
		}
		line = append(line, chunk[:min(end, left)]...)
		_, _ = r.Discard(consume)
		if end > left {
			if !terminated {
				b.input.discardBuffered(true) // LF may be in a later, already buffered chunk.
			}
			return false, b.emit(oversizedLineError(line))
		}
		if terminated {
			return b.dispatch(bytes.TrimSpace(line))
		}
	}
}

func (b *bridge) emitLocked(r record) error { return json.NewEncoder(&b.out).Encode(r) }

func (b *bridge) emit(r record) error {
	b.lockPublication()
	defer b.unlockPublication()
	return b.emitLocked(r)
}

// DiagnosticWriteTimeout bounds stderr backpressure, not protocol writes.
const DiagnosticWriteTimeout = 250 * time.Millisecond

func (b *bridge) abandonDiagnostics() {
	if b.diagnosticsAbandoned.CompareAndSwap(false, true) {
		_ = b.diagnostics.Close() // Interrupt the writer without acquiring diagnosticMu.
	}
}

func (b *bridge) writeDiagnostic(format string, args ...any) error {
	b.diagnosticMu.Lock()
	defer b.diagnosticMu.Unlock()
	if b.diagnosticsAbandoned.Load() {
		return nil
	}
	_, err := fmt.Fprintf(b.diagnostics, format, args...)
	return err
}

// A command rejection is reported synchronously on a healthy pipe. The same
// deadline covers both a previous loss notice holding the lock and our own I/O.
func (b *bridge) diagnostic(format string, args ...any) error {
	if b.diagnosticsAbandoned.Load() {
		return nil
	}
	closed := make(chan struct{})
	timer := time.AfterFunc(DiagnosticWriteTimeout, func() {
		b.abandonDiagnostics()
		close(closed)
	})
	err := b.writeDiagnostic(format, args...)
	if !timer.Stop() {
		<-closed
		return nil // The pipe was deliberately abandoned; the command was still rejected.
	}
	return err
}

// Loss of an optional lane is informational. Never stall an inline callback
// or start one goroutine per event if the parent stops draining stderr.
func (b *bridge) queueLossLocked(lane, reason string) {
	if b.diagnosticsAbandoned.Load() {
		return
	}
	if b.losses == nil {
		b.losses = make(chan string, 16)
		b.lossesDone = make(chan struct{})
		go func() {
			defer close(b.lossesDone)
			for line := range b.losses {
				_ = b.writeDiagnostic("%s", line)
			}
		}()
	}
	select {
	case b.losses <- fmt.Sprintf("Ignoring %s disconnect while control channel remains authoritative (%s)\n", lane, reason):
	default: // Drop excess optional observations, never protocol records.
	}
}

// Called only after the last session is retired: no callback can enqueue again.
func (b *bridge) finishLosses() {
	if b.losses == nil {
		return
	}
	close(b.losses)
	select {
	case <-b.lossesDone:
	case <-time.After(DiagnosticWriteTimeout):
		b.abandonDiagnostics()
		<-b.lossesDone
	}
}

func (b *bridge) reportReceiveDrops(s *session) {
	if s == nil {
		return
	}
	for i, lane := range s.lanes {
		if counter, ok := lane.(interface{ TakeReceiveDrops() uint64 }); ok {
			if dropped := counter.TakeReceiveDrops(); dropped != 0 {
				_ = b.diagnostic("SDK receive adapter drops: lane=%s count=%d\n", channels[i], dropped)
			}
		}
	}
}

func (b *bridge) closeSession() error {
	s := b.current
	if b.input != nil && b.input.rpcFallback != nil {
		b.input.rpcFallback.timer.Stop()
		b.input.rpcFallback = nil
	}
	if s != nil && (!s.control.retireAdmissions(&b.controlWindow) || s.control.completing.Load() != 0) {
		// A stuck entry or its returned wait can own publication until Close.
		// Interrupt outside publication; do not grant the replacement ownership yet.
		s.control.interrupting.Store(true)
		s.lanes[0].Close()
		s.control.admission <- struct{}{}
		<-s.control.admission
	}
	b.lockPublication()
	b.current = nil // Invalidate remaining lanes before Close: they can still call back.
	if w := b.transportHealth; w != nil {
		w.retireSession(s)
	}
	var retirement, bulkRetirement record
	if s != nil && s.bulk != nil {
		q := s.bulk
		close(q.stop)
		cleared := len(q.waiting)
		q.counts.clears += cleared
		q.waiting, q.bytes = nil, 0
		q.retryAt = time.Time{}
		bulkRetirement = q.retirementSnapshot(cleared)
	}
	mediaDropped := 0
	if s != nil && len(s.media.waiting) > 0 {
		// Snapshot before Close: only waiting frames are drops; the send is still in flight.
		q := &s.media
		mediaDropped = len(q.waiting)
		q.waiting, q.bytes, q.catchUp = nil, 0, false
		retirement = q.snapshot(mediaDropped)
	}
	b.mediaWindow.observeQueue(&mediaQueue{}, mediaDropped, -1, -1) // Retirement restores normal even with no waiting frames.
	b.unlockPublication()
	if s != nil {
		for i, lane := range s.lanes {
			if i != 0 || !s.control.interrupting.Load() {
				lane.Close()
			}
		}
		s.control.worker.Wait()
		s.media.worker.Wait()
		if s.bulk != nil {
			s.bulk.workers.Wait()
		}
		b.reportReceiveDrops(s)
	}
	if retirement != nil {
		// Backpressure can delay the replacement ACK, but must not delay lane cleanup.
		if err := b.emit(retirement); err != nil {
			return err
		}
	}
	if bulkRetirement != nil {
		if err := b.emit(bulkRetirement); err != nil {
			return err
		}
		if q := s.bulk; q.inFlight != 0 {
			// All old senders have exited. Do not count the waiting frames twice.
			q.inFlight, q.inFlightBytes = 0, 0
			return b.emit(q.retirementSnapshot(0))
		}
	}
	return nil
}

// A forced Close may call back inline while the SDK entry it is interrupting
// still owns publication. Those callbacks must not wait for that entry.
func (b *bridge) lockSessionPublication(s *session) bool {
	if s.control.interrupting.Load() {
		return false
	}
	b.lockPublication()
	if b.current != s || s.superseded || s.control.interrupting.Load() {
		b.unlockPublication()
		return false
	}
	return true
}

func (b *bridge) connect(c command) error {
	return b.startAttempt(c, 0)
}

func (b *bridge) emitRPCProgressLocked(c command, attempt int) error {
	if c.rpcPreflight == nil {
		return nil
	}
	if attempt == 0 {
		c.rpcPreflight["ts"] = time.Now().UnixMilli()
		if err := b.emitLocked(c.rpcPreflight); err != nil {
			return err
		}
	}
	if len(c.rpcs) != 0 {
		return b.emitLocked(c.rpcProgress("rpc_selected", attempt))
	}
	return nil
}

func (b *bridge) startAttempt(c command, attempt int) error {
	retired := b.current
	// Node announces a retry before retiring the old clients. Even a failed
	// progress write must still close the lanes to unblock a pending JSON send.
	var progressErr error
	if attempt > 0 && c.rpcPreflight != nil {
		progressErr = b.emit(c.rpcProgress("rpc_fallback_attempt", attempt))
	}
	if err := b.closeSession(); err != nil {
		return err
	}
	if progressErr != nil {
		return progressErr
	}
	if retired != nil && retired.bulk != nil && retired.bulk.counts != (bulkSendCounts{}) {
		if err := b.emit(retired.bulk.takeSendSummary()); err != nil {
			return err
		}
	}
	rejectBeforeRPC := func(reason string) error {
		// Node labels the attempt but keeps the last RPC until another is selected.
		if w := b.transportHealth; w != nil {
			w.mu.Lock()
			w.connectID = c.healthConnectID
			w.mu.Unlock()
		}
		return b.emit(record{"event": "error", "id": c.ID, "cmd": c.Cmd, "reason": reason})
	}
	bindIdentity := attempt == 0 && b.identityLanes != nil
	var seed []byte
	var seedReason string
	if bindIdentity {
		seed, seedReason = decodeSeed(c.seedHex, c.seedBase64)
		c.seedHex, c.seedBase64 = nil, nil // A retry only needs the bound lane factory.
		if seedReason != "" && seedReason != badSeedSize {
			return rejectBeforeRPC(seedReason)
		}
		defer clear(seed) // Also wipe on topology or progress failure.
	}
	slots, err := connectBulkSlots(c.bulkSendConcurrency)
	if err != nil {
		return rejectBeforeRPC(err.Error())
	}
	// Match Node's rotated list: try plain then TLS on each RPC. Replacements
	// keep this connect's order and do not consume the next connect's turn.
	if n := len(c.rpcs); attempt == 0 && n > 1 {
		first := b.rpcCursor % n
		b.rpcCursor = (first + 1) % n
		if first != 0 {
			c.rpcs = slices.Concat(c.rpcs[first:], c.rpcs[:first])
		}
	}
	rpc, stage, tls := c.rpcCandidate(attempt)
	if bindIdentity {
		// Node selects and announces the RPC before the SDK validates seed size.
		b.lockPublication()
		if w := b.transportHealth; w != nil {
			w.mu.Lock()
			w.setAttemptLocked(c.healthConnectID, rpc, stage)
			w.mu.Unlock()
		}
		err = b.emitRPCProgressLocked(c, attempt)
		b.unlockPublication()
		if err != nil {
			return err
		}
		if seedReason == "" {
			lanes, bindErr := b.identityLanes(seed)
			clear(seed)
			if bindErr == nil && lanes != nil {
				c.lanes = lanes
			} else if len(seed) != 0 && len(seed) != 32 {
				seedReason = badSeedSize
			} else {
				seedReason = "identity setup failed"
			}
		}
		if seedReason != "" {
			return b.emit(record{"event": "error", "id": c.ID, "cmd": c.Cmd, "reason": seedReason})
		}
	}
	base := trimJSWhitespace(c.Identifier)
	s := &session{controlIdentifier: base, connectBulkSlots: slots}
	for i, name := range channels {
		id := base
		if i != 0 {
			if id == "" {
				id = "nlink"
			}
			if strings.HasSuffix(strings.ToLower(id), "-"+name) {
				id += "-" + name + "-client"
			} else {
				id += "-" + name
			}
		}
		if c.lanes != nil {
			s.lanes[i] = c.lanes(LaneConfig{Channel: name, Identifier: id, Subclients: c.subclients[i], RPC: rpc, TLS: tls})
		} else {
			s.lanes[i] = b.newLane(id)
		}
	}
	sender, _ := s.lanes[2].(bulkSubclientSender)
	mode := jsLowerForASCIIKeywords(trimJSWhitespace(os.Getenv("NLINK_NKN_BULK_SEND_MODE")))
	switch strings.ReplaceAll(mode, "-", "_") {
	case "single", "single_client", "singleclient":
		s.connectBulkSelection = &bulkSelection{mode: "single", sender: sender}
	case "round_robin", "roundrobin":
		s.connectBulkSelection = &bulkSelection{mode: "round_robin", sender: sender}
	case "redundant2", "redundant_2", "dual", "dual_round_robin":
		s.connectBulkSelection = &bulkSelection{mode: "redundant2", sender: sender}
	}
	b.lockPublication()
	b.current = s
	if w := b.transportHealth; w != nil {
		w.mu.Lock()
		if !bindIdentity {
			w.setAttemptLocked(c.healthConnectID, rpc, stage)
		}
		if attempt > 0 {
			w.rpcFallbackAttempts++
		}
		if c.subclients != [3]int{} {
			w.subclients = c.subclients
		}
		w.setBulkPolicyLocked(s.connectBulkSelection, s.connectBulkSlots)
		w.mu.Unlock()
	}
	// Fixture Start can synchronously publish ready on the last lane.
	if !bindIdentity {
		err = b.emitRPCProgressLocked(c, attempt)
	}
	if err == nil && attempt == 0 {
		err = b.emitLocked(ack(c))
	}
	b.unlockPublication()
	if err != nil {
		return err
	}
	for i, lane := range s.lanes {
		if b.sdkName == "" && c.fallbackDelay > 0 {
			client, ok := lane.(interface{ SetFixtureRPC(string, bool) })
			if !ok {
				return errors.New("fallback fixture requires RPC-aware lanes")
			}
			client.SetFixtureRPC(rpc, tls)
		}
		if w := b.transportHealth; w != nil {
			w.bindSDKErrors(s, lane)
		}
		err := lane.Start(func(address string) error {
			if address == "" || !b.lockSessionPublication(s) {
				return nil
			}
			defer b.unlockPublication()
			s.addresses[i] = address
			firstReady := !s.readyEmitted && !slices.Contains(s.addresses[:], "")
			if firstReady {
				s.readyEmitted = true
			}
			if w := b.transportHealth; w != nil {
				w.observeReadiness(s)
			}
			if !firstReady {
				return nil
			}
			r := record{"event": "ready", "protocol": 2, "channels": channels,
				"address": s.addresses[0], "controlAddress": s.addresses[0],
				"mediaAddress": s.addresses[1], "bulkAddress": s.addresses[2]}
			if c.ConnectID != "" {
				r["connectId"] = c.ConnectID
			}
			if err := b.emitLocked(r); err != nil {
				return err
			}
			// A same-process reconnect must clear the adapter's old backpressure
			// before it will submit the first media frame to this session.
			return b.mediaStateLocked(&s.media, 0)
		}, func(source, topic string, data []byte, arrived time.Time) (bool, error) {
			directMedia := i == 1 && topic == ""
			if !b.lockSessionPublication(s) {
				return false, nil
			}
			defer b.unlockPublication()
			if w := b.transportHealth; w != nil {
				w.receive(i, len(data), arrived)
			}
			var observed int64
			if directMedia {
				observed = arrived.UnixMilli()
			}
			err := writeMessage(&b.out, byte(i), source, topic, data, observed)
			return err == nil, err
		}, func(closed bool) error {
			if !b.lockSessionPublication(s) {
				return nil
			}
			defer b.unlockPublication()
			s.addresses[i] = ""
			reason := "Disconnected"
			if closed {
				reason = "Closed"
			}
			if w := b.transportHealth; w != nil {
				w.observeLaneLoss(i, reason)
			}
			if i != 0 {
				b.queueLossLocked(channels[i], reason)
				return nil
			}
			return b.emitLocked(record{"event": "disconnected", "reason": reason})
		})
		if err != nil {
			return err
		}
	}
	if c.fallbackDelay > 0 && attempt+1 < 2*len(c.rpcs) && b.input != nil {
		// Only the command loop may replace the session, never a timer goroutine.
		b.input.rpcFallback = &rpcFallback{time.NewTimer(c.fallbackDelay), func() error {
			b.lockPublication()
			if b.current != s || s.readyEmitted {
				b.unlockPublication()
				return nil
			}
			s.superseded = true
			b.unlockPublication()
			return b.startAttempt(c, attempt+1)
		}}
	}
	return nil
}

func ack(c command) record { return record{"event": "ok", "id": c.ID, "cmd": c.Cmd} }

// UnsubscribeRejection is a lane-approved public reason, not a raw SDK error.
type UnsubscribeRejection string

func (e UnsubscribeRejection) Error() string { return string(e) }

func jsLowerForASCIIKeywords(text string) string {
	// JavaScript lowercases İ to i + combining dot; Go's simple lowercase would
	// turn it into plain i and falsely match the ASCII subscription phrases.
	return strings.ToLower(strings.ReplaceAll(text, "\u0130", "i\u0307"))
}

func benignUnsubscribeError(err error) bool {
	msg := jsLowerForASCIIKeywords(err.Error())
	return strings.Contains(msg, "duplicate subscription exist in block") ||
		strings.Contains(msg, "subscription does not exist") ||
		(strings.Contains(msg, "subscription") && strings.Contains(msg, "doesn't exist")) ||
		strings.Contains(msg, "no subscription")
}

func (b *bridge) dispatch(line []byte) (stop bool, err error) {
	if err := b.out.failure(); err != nil {
		return false, err
	}
	invalidJSON := func() error {
		return b.emit(record{"event": "error", "id": nil, "cmd": nil, "reason": "Invalid JSON"})
	}
	var fields map[string]json.RawMessage
	if err := json.Unmarshal(line, &fields); err != nil {
		return false, invalidJSON()
	}
	operation, label, selectionErr := selectCommand(fields)
	c := command{Cmd: label, ID: fields["id"]}
	reject := func(reason string) error {
		return b.emit(record{"event": "error", "id": c.ID, "cmd": c.Cmd, "reason": reason})
	}
	if selectionErr != nil {
		return false, reject(selectionErr.Error())
	}
	if operation == "" {
		return false, reject("Missing cmd.")
	}
	// The SDK must not bind an identity or sign a subscription selected by
	// Go's case-insensitive field matching. Keep legacy fixture transcripts.
	if b.sdkName != "" {
		c.Protocol = fields["protocol"]
		if operation == "connect" {
			_ = json.Unmarshal(fields["identifier"], &c.Identifier)
			_ = json.Unmarshal(fields["connectId"], &c.ConnectID)
		} else if operation == "subscribe" || operation == "unsubscribe" {
			_ = json.Unmarshal(fields["topic"], &c.Topic)
		}
	} else if operation != "publish" && operation != "send" && json.Unmarshal(line, &c) != nil {
		return false, invalidJSON()
	}
	switch operation {
	case "hello":
		if string(c.Protocol) != "2" {
			return false, reject("Unsupported protocol: " + string(c.Protocol))
		}
		name := b.sdkName
		if name == "" {
			name = "go-stdio-fixture"
		}
		return false, b.emit(record{"event": "hello_ok", "id": c.ID, "protocol": 2, "channels": channels, "sdk": name})
	case "ping":
		return false, b.emit(record{"type": "pong", "id": c.ID, "ts": time.Now().UnixMilli()})
	case "connect":
		if b.identityLanes != nil {
			c.seedHex, c.seedBase64 = fields["seedHex"], fields["seedBase64"]
		}
		c.bulkSendConcurrency = fields["bulkSendConcurrency"]
		var tlsOnly, unready string
		if b.sdkName == "" {
			tlsOnly = os.Getenv("NLINK_FIXTURE_TLS_ONLY_RPC")
			unready = os.Getenv("NLINK_FIXTURE_UNREADY_RPC")
		}
		preflight, _ := truthyJSONValue(fields["preflightRpcEnabled"])
		if b.transportHealth != nil || preflight != nil {
			if raw := fields["connectId"]; raw != nil {
				_ = json.Unmarshal(raw, &c.healthConnectID)
			}
		}
		if preflight != nil {
			var id any
			if c.healthConnectID != "" {
				id = c.healthConnectID
			}
			c.rpcPreflight = record{"event": "rpc_preflight", "connectId": id,
				"timeoutMs":   preflightNumber(fields["preflightTimeoutMs"]),
				"concurrency": preflightNumber(fields["preflightConcurrency"]),
				"cacheTtlMs":  preflightNumber(fields["preflightCacheTtlMs"])}
		}
		if b.sdkName != "" || b.transportHealth != nil {
			c.subclients = configuredSubclients(fields)
		}
		if b.identityLanes != nil || b.transportHealth != nil || preflight != nil || tlsOnly != "" || unready != "" {
			c.rpcs = configuredRPCs(fields["seedRpc"])
		}
		if b.sdkName != "" || (tlsOnly != "" && len(c.rpcs) == 1 && c.rpcs[0] == tlsOnly) ||
			(unready != "" && len(c.rpcs) == 2 && c.rpcs[0] == unready) {
			delay := 12000.0
			if preflight != nil {
				delay = rpcNumber(fields["preflightTimeoutMs"], delay)
			}
			delay = rpcNumber(fields["fallbackDelayMs"], delay)
			c.fallbackDelay = time.Duration(max(1000, min(delay, 12000))) * time.Millisecond
		}
		return false, b.connect(c)
	case "setBulkSendPolicy":
		var mode string
		var concurrency int
		if json.Unmarshal(fields["mode"], &mode) != nil || json.Unmarshal(fields["concurrency"], &concurrency) != nil {
			return false, reject("Unsupported bulk send policy.")
		}
		fanout := mode == "fanout" && (b.sdkName != "" || concurrency <= 2)
		roundRobin := mode == "round_robin" && (b.sdkName != "" || concurrency >= 4)
		selected := mode == "single" || mode == "redundant2"
		if concurrency < 1 || concurrency > maxBulkSlots || (!fanout && !roundRobin && !selected) {
			return false, reject("Unsupported bulk send policy.")
		}
		if b.current == nil {
			return false, reject("Not connected.")
		}
		var selection *bulkSelection
		if roundRobin || selected {
			sender, ok := b.current.lanes[2].(bulkSubclientSender)
			if !ok && roundRobin {
				return false, reject("Bulk lane does not expose ready subclients.")
			}
			selection = &bulkSelection{mode: mode, sender: sender}
		}
		return false, b.enableBulkQueue(b.current, c, concurrency, selection)
	case "setScreenSharePolicy":
		var policy struct {
			Mode        string
			Generation  *int64
			FlushQueued bool
		}
		if err := json.Unmarshal(line, &policy); err != nil {
			return false, reject("Invalid screen share policy.")
		}
		return false, b.setMediaPolicy(c, strings.EqualFold(strings.TrimSpace(policy.Mode), "catch_up_only"), policy.Generation, policy.FlushQueued)
	case "send":
		return false, b.directSend(c, fields, reject)
	case "publish":
		var topic string
		if raw := fields["topic"]; raw != nil && json.Unmarshal(raw, &topic) != nil {
			return false, invalidJSON()
		}
		topic = trimJSWhitespace(topic)
		if topic == "" {
			return false, reject("topic is required.")
		}
		payload, reason := decodeBase64Payload(fields["payloadBase64"])
		if reason != "" {
			return false, reject(reason)
		}
		if b.current == nil {
			return false, reject("Not connected.")
		}
		lane, ok := b.current.lanes[0].(Publisher)
		if !ok {
			return false, reject("Client method not available: publish")
		}
		if err := lane.Publish(topic, payload, true); err != nil {
			return false, reject("publish failed.")
		}
		return false, b.emit(ack(c))
	case "subscribe", "unsubscribe":
		topic := trimJSWhitespace(c.Topic)
		if topic == "" {
			return false, reject("topic is required.")
		}
		if b.current == nil {
			return false, reject("Not connected.")
		}
		if operation == "subscribe" {
			if err := b.current.lanes[0].Subscribe(topic); err != nil {
				return false, reject("subscribe failed.")
			}
		} else {
			lane, ok := b.current.lanes[0].(interface {
				Unsubscribe(topic, identifier string) error
			})
			if !ok {
				return false, reject("unsubscribe is not supported by this SDK client type.")
			}
			if err := lane.Unsubscribe(topic, b.current.controlIdentifier); err != nil && !benignUnsubscribeError(err) {
				var public UnsubscribeRejection
				if errors.As(err, &public) && public != "" {
					return false, reject(string(public))
				}
				return false, reject("unsubscribe failed.")
			}
		}
		return false, b.emit(ack(c))
	case "shutdown":
		return true, nil
	default:
		return false, reject("Unsupported cmd: " + operation)
	}
}

// Run owns the child pipes. Closing stdin or stderr must interrupt a blocked
// Read or Write, respectively. An incomplete final record is not a command.
func Run(in io.ReadCloser, out io.Writer, diagnostics io.WriteCloser, newLane func(string) Lane) error {
	return newBridge(out, diagnostics, newLane).run(in)
}

// RunIdentityFixture binds all three offline lanes to the seed of each connect.
// The factory must consume the seed synchronously and retain only public identity.
func RunIdentityFixture(in io.ReadCloser, out io.Writer, diagnostics io.WriteCloser, lanes func([]byte) (func(string) Lane, error)) error {
	b := newBridge(out, diagnostics, nil)
	b.identityLanes = func(seed []byte) (LaneFactory, error) {
		makeLane, err := lanes(seed)
		if err != nil {
			return nil, err
		}
		return func(c LaneConfig) Lane { return makeLane(c.Identifier) }, nil
	}
	return b.run(in)
}

// RunSDK uses only the supplied SDK, never the offline fixture controls.
func RunSDK(in io.ReadCloser, out io.Writer, diagnostics io.WriteCloser, name string, bind BindIdentity) error {
	if name == "" || bind == nil {
		return errors.New("missing SDK")
	}
	b := newBridge(out, diagnostics, nil)
	b.sdkName, b.identityLanes = name, bind
	return b.run(in)
}

func (b *bridge) run(in io.ReadCloser) (runErr error) {
	b.out.interruptInput = in
	b.input = &sendInput{source: in}
	stopControlSummaries := b.startControlSummaryMonitor()
	stopMediaSummaries := b.startSummaryMonitor(mediaSampleWindow, b.mediaWindow.take)
	var stopTransportHealth func()
	if b.sdkName == "" && os.Getenv("NLINK_FIXTURE_TRANSPORT_HEALTH") == "1" {
		b.transportHealth = newTransportHealthWindow()
		stopTransportHealth = b.startSummaryMonitor(transportHealthInterval, b.transportHealth.take)
	}
	defer b.input.join()
	defer func() {
		b.closeSession()
		stopControlSummaries()
		stopMediaSummaries()
		if stopTransportHealth != nil {
			stopTransportHealth()
		}
		b.finishLosses()
		if err := b.out.failure(); err != nil {
			runErr = err // Preserve the stdout cause, not an interrupted stdin read.
		}
	}()
	r := bufio.NewReaderSize(b.input, stdinChunkSize)
	for {
		first, err := r.Peek(1)
		if outputErr := b.out.failure(); outputErr != nil {
			return outputErr // A callback may have lost stdout while the command loop was reading.
		}
		if err == io.EOF {
			break
		}
		if err != nil {
			return err
		}
		switch first[0] {
		case 0:
			if err := b.readSend(r); err != nil {
				if err == io.EOF || err == io.ErrUnexpectedEOF {
					break
				}
				return err
			}
			continue
		case ' ', '\r', '\n', '\t':
			_, _ = r.Discard(1)
			continue
		default:
			stop, err := b.readCommand(r)
			if err == io.EOF {
				break
			}
			if err != nil {
				return err
			}
			if !stop {
				continue
			}
		}
		break
	}
	if err := b.closeSession(); err != nil {
		return err
	}
	stopControlSummaries() // No periodic record after the terminal disconnected event.
	return b.emit(record{"event": "disconnected", "reason": "shutdown"})
}
