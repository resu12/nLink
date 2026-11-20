package stdio

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"slices"
	"testing"
	"testing/synctest"
	"time"
)

func TestBulkHoldBeforePolicyNeverEntersSynchronousSend(t *testing.T) {
	var in, out, diag bytes.Buffer
	in.WriteString("{\"cmd\":\"connect\",\"identifier\":\"direct\"}\n")
	in.Write(sendFrameTo("hold-bulk.fixture", []byte{1}))
	in.Write(sendFrameTo("loopback.fixture", []byte{2}))
	in.WriteString("{\"cmd\":\"ping\",\"id\":7}\n{\"cmd\":\"shutdown\"}\n")
	var bulk recordingLane
	requireOK(t, runBuffered(&in, &out, &diag, func(id string) Lane {
		if id == "direct-bulk" {
			return &bulk
		}
		return &recordingLane{}
	}))
	if !slices.Equal(bulk.destinations, []string{"loopback.fixture"}) || bulk.closed != 1 {
		t.Fatalf("unexpected synchronous sends %v or closes %d", bulk.destinations, bulk.closed)
	}
	if diag.String() != "Binary frame failed: bulk fixture hold requires the one-slot policy.\n" {
		t.Fatalf("unexpected rejection: %q", diag.String())
	}
	dec := json.NewDecoder(&out)
	var connected, pong, shutdown record
	requireOK(t, dec.Decode(&connected))
	requireOK(t, dec.Decode(&pong))
	requireOK(t, dec.Decode(&shutdown))
	if connected["cmd"] != "connect" || pong["type"] != "pong" || pong["id"] != float64(7) ||
		shutdown["reason"] != "shutdown" || dec.Decode(&shutdown) != io.EOF {
		t.Fatalf("expected connect, pong and clean shutdown: %v / %v / %v", connected, pong, shutdown)
	}
}

func TestBulkClearWriteCannotHoldOldSenderOrStartReplacementOnFailure(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var lanes []*gatedMediaLane
		entered, failWrite := make(chan struct{}), make(chan struct{})
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte(`"clearedSinceLast":1`)) {
				close(entered)
				<-failWrite
				return 0, io.ErrClosedPipe
			}
			return len(p), nil
		}), bufferSink{io.Discard}, func(id string) Lane {
			l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
			l.onClose = func() { close(l.stopped) }
			lanes = append(lanes, l)
			return l
		})
		connect := command{Cmd: "connect", ConnectID: "same-id"}
		requireOK(t, b.connect(connect))
		old := b.current
		requireOK(t, b.enableBulkQueue(old, command{Cmd: "setBulkSendPolicy"}))
		requireOK(t, b.enqueueBulk(old, "hold", []byte{1}))
		<-lanes[2].entered
		requireOK(t, b.enqueueBulk(old, "queued", []byte{2}))
		result := make(chan error, 1)
		go func() { result <- b.connect(connect) }()
		<-entered
		joined := make(chan struct{})
		go func() { old.bulk.workers.Wait(); close(joined) }()
		synctest.Wait()
		select {
		case <-joined:
		default:
			t.Error("old sender or sampler still running while the clear report is blocked")
		}
		for _, lane := range lanes {
			if lane.closed != 1 {
				t.Error("old lane not closed before the clear write")
			}
		}
		close(failWrite)
		if err := <-result; !errors.Is(err, io.ErrClosedPipe) || len(lanes) != 3 || b.current != nil {
			t.Fatalf("failed clear write: err=%v, lanes=%d, replacement=%t", err, len(lanes), b.current != nil)
		}
	})
}

func TestSingleSlotBulkAgeAndRetirement(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out bytes.Buffer
		var lanes []*gatedMediaLane // Same blocking Send/Close contract on the bulk lane.
		b := newBridge(&out, bufferSink{io.Discard}, func(id string) Lane {
			l := &gatedMediaLane{recordingLane: recordingLane{id: id}, entered: make(chan struct{}), stopped: make(chan struct{})}
			l.onClose = func() { close(l.stopped) }
			lanes = append(lanes, l)
			return l
		})
		defer b.closeSession()
		connect := command{Cmd: "connect", ConnectID: "same-id"}
		requireOK(t, b.connect(connect))
		policy := []byte(`{"cmd":"setBulkSendPolicy","mode":"fanout","concurrency":1}`)
		_, err := b.dispatch(policy)
		requireOK(t, err)
		old := b.current
		requireOK(t, b.enqueueBulk(old, "hold", nil)) // Zero bytes still occupies the slot.
		<-lanes[2].entered
		requireOK(t, b.enqueueBulk(old, "queued", []byte{1}))
		synctest.Wait()
		out.Reset()

		// No further commands or SDK callbacks. Age alone must publish pressure.
		time.Sleep(2 * time.Second)
		synctest.Wait()
		var aged record
		requireOK(t, json.NewDecoder(&out).Decode(&aged))
		if aged["event"] != "bulk_queue_state" || aged["queueDepth"] != float64(1) || aged["queuedBytes"] != float64(1) ||
			aged["inFlight"] != float64(1) || aged["inFlightBytes"] != float64(0) || aged["oldestQueuedAgeMs"] != float64(2000) ||
			aged["congested"] != true || aged["severe"] != true {
			t.Fatalf("wrong age-only observation: %v", aged)
		}

		for _, unsupported := range []string{`{"cmd":"setBulkSendPolicy","mode":"single","concurrency":1}`,
			`{"cmd":"setBulkSendPolicy","mode":"fanout","concurrency":4}`} {
			_, err := b.dispatch([]byte(unsupported))
			requireOK(t, err)
			var rejected record
			requireOK(t, json.NewDecoder(&out).Decode(&rejected))
			if rejected["event"] != "error" {
				t.Fatalf("unimplemented bulk policy acknowledged: %v", rejected)
			}
		}
		requireOK(t, b.connect(connect))
		dec := json.NewDecoder(&out)
		var cleared, idle, ack record
		requireOK(t, dec.Decode(&cleared))
		requireOK(t, dec.Decode(&idle))
		requireOK(t, dec.Decode(&ack))
		if cleared["event"] != "bulk_queue_state" || cleared["clearedSinceLast"] != float64(1) ||
			cleared["queueDepth"] != float64(0) || cleared["inFlight"] != float64(1) || cleared["inFlightBytes"] != float64(0) ||
			idle["event"] != "bulk_queue_state" || idle["clearedSinceLast"] != float64(0) || idle["inFlight"] != float64(0) ||
			idle["queueDepth"] != float64(0) || idle["severe"] != false ||
			ack["event"] != "ok" || ack["cmd"] != "connect" || dec.Decode(&ack) != io.EOF ||
			!slices.Equal(lanes[2].destinations, []string{"hold"}) {
			t.Fatalf("retiring worker sent queued work or published stale output: %v / %v / %v", cleared, idle, ack)
		}
		time.Sleep(2 * time.Second)
		synctest.Wait()
		if out.Len() != 0 || b.current.bulk != nil {
			t.Fatal("successor inherited the retired sampler or queue")
		}
		_, err = b.dispatch(policy)
		requireOK(t, err)
		requireOK(t, b.enqueueBulk(b.current, "survivor", []byte{42}))
		synctest.Wait()
		if !slices.Equal(lanes[5].destinations, []string{"survivor"}) || !bytes.Contains(out.Bytes(), []byte("survivor")) {
			t.Fatal("fresh bulk queue did not send and publish")
		}
	})
}
