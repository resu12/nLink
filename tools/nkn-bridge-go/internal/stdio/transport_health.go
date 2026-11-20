package stdio

import (
	"sync"
	"time"
)

const transportHealthInterval = 2 * time.Second

type transportReceiveCounts struct{ messages, bytes int64 }

type transportHealthWindow struct {
	mu                   sync.Mutex
	framesSent           int64
	received             [len(channels)]transportReceiveCounts
	lastReceived         [len(channels)]time.Time // Process-wide; not cleared with the window's counts.
	ready                [len(channels)]int
	readyAt              time.Time // First ready event of the current session, not the first ready lane.
	disconnects          int64
	lastDisconnectReason string // Persists across sampling windows, like Node.
}

// Called under publication after a current-session transition; the ticker never needs that lock to sample.
func (w *transportHealthWindow) observeReadiness(s *session) {
	w.mu.Lock()
	defer w.mu.Unlock()
	clear(w.ready[:])
	if s == nil {
		w.readyAt = time.Time{}
		return
	}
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

func (w *transportHealthWindow) take() record {
	w.mu.Lock()
	nowMs := time.Now().UnixMilli()
	sent, received, last := w.framesSent, w.received, w.lastReceived
	ready, readyAt := w.ready, w.readyAt
	disconnects, reason := w.disconnects, w.lastDisconnectReason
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
	r := record{"event": "bridge_transport_health_summary", "sample_window_ms": transportHealthInterval.Milliseconds(),
		"frames_sent_since_last": sent, "ready_emitted": emitted, "client_ready_age_ms": readyAge,
		"disconnect_count_since_last": disconnects, "latest_disconnect_reason": reason}
	var total transportReceiveCounts
	for i, lane := range channels {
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
