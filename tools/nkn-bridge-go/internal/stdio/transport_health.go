package stdio

import (
	"sync"
	"time"
)

const transportHealthInterval = 2 * time.Second

type transportReceiveCounts struct{ messages, bytes int64 }

type transportHealthWindow struct {
	mu           sync.Mutex
	framesSent   int64
	received     [len(channels)]transportReceiveCounts
	lastReceived [len(channels)]time.Time // Process-wide; not cleared with the window's counts.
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
	w.framesSent = 0
	clear(w.received[:])
	w.mu.Unlock()

	r := record{"event": "bridge_transport_health_summary", "sample_window_ms": transportHealthInterval.Milliseconds(),
		"frames_sent_since_last": sent}
	var total transportReceiveCounts
	for i, lane := range channels {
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
