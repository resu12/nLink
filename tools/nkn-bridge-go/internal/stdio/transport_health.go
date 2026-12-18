package stdio

import (
	"bytes"
	"crypto/sha1"
	"encoding/hex"
	"encoding/json"
	"strconv"
	"strings"
	"sync"
	"time"
)

const transportHealthInterval = 2 * time.Second

// Mirror Node's parseRpcCandidates for diagnostics only. No endpoint is contacted.
func configuredRPCs(raw json.RawMessage) []string {
	var seed string
	if json.Unmarshal(raw, &seed) != nil || trimJSWhitespace(seed) == "" {
		return []string{"https://mainnet-rpc-node-0001.nkn.org/mainnet/api/wallet", "http://seed.nkn.org:30003"}
	}
	var candidates []string
	seen := make(map[string]bool)
	for _, field := range strings.FieldsFunc(seed, func(r rune) bool { return r == ';' || r == ',' }) {
		rpc := trimJSWhitespace(field)
		key := jsLowerForASCIIKeywords(rpc)
		if strings.TrimSuffix(key, "/") == "https://seed.nkn.org:30003" {
			rpc = "http://seed.nkn.org:30003"
			key = rpc
		}
		if rpc != "" && !seen[key] {
			seen[key] = true
			candidates = append(candidates, rpc)
		}
	}
	return candidates
}

func defaultSubclients() [3]int { return [3]int{4, 8, 4} }

// Match Node's resolveSubClientTopology without changing connect validation.
func configuredSubclients(fields map[string]json.RawMessage) [3]int {
	counts := defaultSubclients()
	for i, key := range [...]string{"numSubClients", "mediaNumSubClients", "bulkNumSubClients"} {
		raw := fields[key]
		if raw == nil {
			continue
		}
		var value any
		dec := json.NewDecoder(bytes.NewReader(raw))
		dec.UseNumber()
		if dec.Decode(&value) != nil || value == nil {
			continue
		}
		text, err := selectorText(value)
		text = trimJSWhitespace(text)
		if err != nil || text == "" {
			continue
		}
		if n, err := strconv.ParseFloat(decimalIntegerPrefix.FindString(text), 64); err == nil {
			counts[i] = int(max(1, min(n, 16)))
		}
		if i == 0 { // An explicit control value supplies both lane fallbacks.
			counts[1], counts[2] = counts[0], counts[0]
		}
	}
	return counts
}

type transportReceiveCounts struct{ messages, bytes int64 }

type transportHealthWindow struct {
	mu                   sync.Locker
	connectID            string
	selectedRPC          string
	rpcStage             string
	rpcFallbackAttempts  int64
	rpcCursor            int // Per bridge, not reset by reconnect or a summary tick.
	subclients           [3]int
	bulkMode             string
	bulkConcurrency      int
	framesSent           int64
	received             [len(channels)]transportReceiveCounts
	lastReceived         [len(channels)]time.Time // Process-wide; not cleared with the window's counts.
	ready                [len(channels)]int
	readyAt              time.Time // First ready event of the current session, not the first ready lane.
	disconnects          int64
	lastDisconnectReason string // Persists across sampling windows, like Node.
	sdkErrorOwner        *session
	connectFailed        int64
	wsErrors             int64
}

func newTransportHealthWindow() *transportHealthWindow {
	return &transportHealthWindow{mu: new(sync.Mutex), subclients: defaultSubclients(), bulkMode: "fanout", bulkConcurrency: defaultFanoutSlots}
}

// Node rotates only multi-candidate lists, after connect validation succeeds.
func (w *transportHealthWindow) selectInitialRPCLocked(candidates []string) {
	if len(candidates) == 0 {
		return
	}
	w.selectedRPC = candidates[w.rpcCursor%len(candidates)]
	w.rpcStage = "initial"
	if len(candidates) > 1 {
		w.rpcCursor = (w.rpcCursor + 1) % len(candidates)
	}
}

// Copy only the installed policy values; sampling never creates a queue or touches its rotation.
func (w *transportHealthWindow) observeBulkPolicy(selection *bulkSelection, slots int) {
	w.mu.Lock()
	defer w.mu.Unlock()
	w.setBulkPolicyLocked(selection, slots)
}

func (w *transportHealthWindow) setBulkPolicyLocked(selection *bulkSelection, slots int) {
	w.bulkMode = "fanout"
	if selection != nil {
		w.bulkMode = selection.mode
	}
	w.bulkConcurrency = slots
}

func (w *transportHealthWindow) retireSession(s *session) {
	w.mu.Lock()
	defer w.mu.Unlock()
	clear(w.ready[:])
	w.readyAt = time.Time{}
	w.sdkErrorOwner = nil
	w.subclients = defaultSubclients()
	if s != nil {
		w.setBulkPolicyLocked(s.connectBulkSelection, defaultFanoutSlots)
	}
}

// Optional fixture callbacks; neither an SDK error string nor a failed send is a disconnect signal.
func (w *transportHealthWindow) bindSDKErrors(s *session, lane Lane) {
	source, ok := lane.(interface {
		SetSDKErrorHandlers(connectFailed, wsError func())
	})
	if !ok {
		return
	}
	w.mu.Lock()
	w.sdkErrorOwner = s
	w.mu.Unlock()
	count := func(counter *int64) {
		w.mu.Lock()
		if w.sdkErrorOwner == s && !s.control.interrupting.Load() {
			(*counter)++
		}
		w.mu.Unlock()
	}
	source.SetSDKErrorHandlers(func() { count(&w.connectFailed) }, func() { count(&w.wsErrors) })
}

// Called under publication after a current-session transition; the ticker never needs that lock to sample.
func (w *transportHealthWindow) observeReadiness(s *session) {
	w.mu.Lock()
	defer w.mu.Unlock()
	clear(w.ready[:])
	for i, address := range s.addresses {
		if address != "" {
			w.ready[i] = 1
		}
	}
	if s.readyEmitted && w.readyAt.IsZero() {
		w.readyAt = time.Now()
	}
}

func (w *transportHealthWindow) observeLaneLoss(lane int, reason string) {
	w.mu.Lock()
	w.ready[lane] = 0
	if lane == 0 { // Only the control lane reports a session disconnect.
		w.disconnects++
		w.lastDisconnectReason = reason
	}
	w.mu.Unlock()
}

func (w *transportHealthWindow) receive(lane, payloadBytes int, arrived time.Time) {
	w.mu.Lock()
	w.received[lane].messages++
	w.received[lane].bytes += int64(payloadBytes)
	if arrived.After(w.lastReceived[lane]) { // Concurrent callbacks may acquire publication out of arrival order.
		w.lastReceived[lane] = arrived
	}
	w.mu.Unlock()
}

// Node's diagnostic label, not an authentication or ownership check.
func healthKey(value string) string {
	normalized := trimJSWhitespace(value)
	if normalized == "" {
		return "(none)"
	}
	sum := sha1.Sum([]byte(normalized))
	return hex.EncodeToString(sum[:4])
}

func (w *transportHealthWindow) take() record {
	w.mu.Lock()
	nowMs := time.Now().UnixMilli()
	connectID, rpc := w.connectID, w.selectedRPC
	rpcStage, fallbackAttempts := w.rpcStage, w.rpcFallbackAttempts
	w.rpcFallbackAttempts = 0
	subclients := w.subclients
	bulkMode, bulkConcurrency := w.bulkMode, w.bulkConcurrency
	sent, received, last := w.framesSent, w.received, w.lastReceived
	ready, readyAt := w.ready, w.readyAt
	disconnects, reason := w.disconnects, w.lastDisconnectReason
	connectFailed, wsErrors := w.connectFailed, w.wsErrors
	w.connectFailed, w.wsErrors = 0, 0
	w.disconnects = 0
	w.framesSent = 0
	clear(w.received[:])
	w.mu.Unlock()

	emitted, readyAge := 0, int64(-1)
	if ready == [3]int{1, 1, 1} && !readyAt.IsZero() {
		emitted, readyAge = 1, max(0, nowMs-readyAt.UnixMilli())
	}
	if reason == "" {
		reason = "(none)"
	}
	if connectID == "" {
		connectID = "(none)"
	}
	rpcKey := healthKey(rpc)
	if rpc == "" {
		rpc, rpcStage = "(none)", "none"
	}
	r := record{"event": "bridge_transport_health_summary", "sample_window_ms": transportHealthInterval.Milliseconds(),
		"connect_id": connectID, "connect_key": healthKey(connectID),
		"selected_rpc": rpc, "selected_rpc_key": rpcKey, "selected_rpc_stage": rpcStage,
		"bulk_send_mode": bulkMode, "bulk_send_concurrency": bulkConcurrency,
		"frames_sent_since_last": sent, "ready_emitted": emitted, "client_ready_age_ms": readyAge,
		"disconnect_count_since_last": disconnects, "latest_disconnect_reason": reason,
		"connect_failed_count_since_last": connectFailed, "ws_error_count_since_last": wsErrors,
		"rpc_fallback_attempt_count_since_last": fallbackAttempts}
	var total transportReceiveCounts
	for i, lane := range channels {
		r[lane+"_subclients"] = subclients[i]
		r[lane+"_ready"] = ready[i]
		r[lane+"_messages_received_since_last"] = received[i].messages
		r[lane+"_bytes_received_since_last"] = received[i].bytes
		age := int64(-1)
		if !last[i].IsZero() {
			age = max(0, nowMs-last[i].UnixMilli())
		}
		r[lane+"_last_received_age_ms"] = age
		total.messages += received[i].messages
		total.bytes += received[i].bytes
	}
	r["total_messages_received_since_last"] = total.messages
	r["total_bytes_received_since_last"] = total.bytes
	return r
}
