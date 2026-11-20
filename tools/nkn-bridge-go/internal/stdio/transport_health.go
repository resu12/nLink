package stdio

import (
	"sync"
	"time"
)

const transportHealthInterval = 2 * time.Second

type transportReceiveCounts struct{ messages, bytes int64 }

type transportHealthWindow struct {
	mu         sync.Mutex
	framesSent int64
	received   [len(channels)]transportReceiveCounts
}

func (w *transportHealthWindow) receive(lane, payloadBytes int) {
	w.mu.Lock()
	w.received[lane].messages++
	w.received[lane].bytes += int64(payloadBytes)
	w.mu.Unlock()
}

func (w *transportHealthWindow) take() record {
	w.mu.Lock()
	sent, received := w.framesSent, w.received
	w.framesSent = 0
	clear(w.received[:])
	w.mu.Unlock()

	r := record{"event": "bridge_transport_health_summary", "sample_window_ms": transportHealthInterval.Milliseconds(),
		"frames_sent_since_last": sent}
	var total transportReceiveCounts
	for i, lane := range channels {
		r[lane+"_messages_received_since_last"] = received[i].messages
		r[lane+"_bytes_received_since_last"] = received[i].bytes
		total.messages += received[i].messages
		total.bytes += received[i].bytes
	}
	r["total_messages_received_since_last"] = total.messages
	r["total_bytes_received_since_last"] = total.bytes
	return r
}
