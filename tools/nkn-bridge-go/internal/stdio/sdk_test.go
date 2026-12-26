package stdio

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"slices"
	"sync"
	"testing"
	"testing/synctest"
	"time"
)

type countingReceiveLane struct {
	recordingLane
	drops uint64
}

func (l *countingReceiveLane) TakeReceiveDrops() uint64 {
	n := l.drops
	l.drops = 0
	return n
}

func TestSDKReceiveDropsAreDiagnosticOnly(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out, diagnostics bytes.Buffer
		b := newBridge(&out, bufferSink{&diagnostics}, nil)
		b.sdkName = "test-sdk"
		media := &countingReceiveLane{drops: 2}
		control := new(countingReceiveLane)
		b.current = &session{lanes: [3]Lane{control, media, new(recordingLane)}}
		stop := b.startControlSummaryMonitor()
		defer stop()
		time.Sleep(2 * controlSampleWindow)
		synctest.Wait()
		if got := diagnostics.String(); got != "SDK receive adapter drops: lane=media count=2\n" {
			t.Fatalf("unexpected diagnostics over two windows: %q", got)
		}
		control.drops = 1
		requireOK(t, b.closeSession())
		if diagnostics.String() != "SDK receive adapter drops: lane=media count=2\nSDK receive adapter drops: lane=control count=1\n" {
			t.Fatal("retirement lost or repeated drops")
		}
		if bytes.Count(out.Bytes(), []byte{'\n'}) != 2 || bytes.Count(out.Bytes(), []byte("bridge_control_send_summary")) != 2 {
			t.Fatalf("unexpected protocol output: %s", &out)
		}
	})
}

func TestSDKFallbackOwnsReadinessBeforeProgressWrite(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var out bytes.Buffer
		gate := make(chan struct{})
		b := newBridge(writeFunc(func(p []byte) (int, error) {
			if bytes.Contains(p, []byte("rpc_fallback_attempt")) {
				<-gate
			}
			return out.Write(p)
		}), bufferSink{io.Discard}, nil)
		b.sdkName, b.input = "test-sdk", &sendInput{}
		var lanes []*recordingLane
		b.identityLanes = func([]byte) (LaneFactory, error) {
			return func(c LaneConfig) Lane {
				l := new(recordingLane)
				lanes = append(lanes, l)
				return l
			}, nil
		}
		defer b.closeSession()
		requireOK(t, b.connect(command{rpcs: []string{"a"}, fallbackDelay: time.Second, rpcPreflight: record{"event": "rpc_preflight"}}))
		requireOK(t, lanes[0].ready("a"))
		requireOK(t, lanes[1].ready("a"))
		done := make(chan error, 2)
		go func() { done <- b.input.startRPCFallback() }()
		synctest.Wait()
		go func() { done <- lanes[2].ready("late") }()
		synctest.Wait()
		close(gate)
		requireOK(t, <-done)
		requireOK(t, <-done)
		for _, l := range lanes[3:] {
			requireOK(t, l.ready("b"))
		}
		if len(lanes) != 6 || bytes.Contains(out.Bytes(), []byte("late")) || bytes.Count(out.Bytes(), []byte(`"event":"ready"`)) != 1 {
			t.Fatalf("late ready crossed the retry decision: %s", &out)
		}
	})
}

func TestSDKAttemptsUseBoundIdentityAndActualTopology(t *testing.T) {
	t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", "1")
	t.Setenv("NLINK_FIXTURE_UNREADY_RPC", "rpc-a")
	synctest.Test(t, func(t *testing.T) {
		reader, input := io.Pipe()
		var out, diagnostics bytes.Buffer
		var attempts sync.Mutex // Order each snapshot before the next timer-driven factory call.
		var configs []LaneConfig
		var lanes []*heldSubclients
		var seeds [][]byte
		bind := func(seed []byte) (LaneFactory, error) {
			seeds = append(seeds, seed) // Check the caller clears it before Start.
			if len(seed) != 32 || !bytes.Equal(seed, bytes.Repeat([]byte{byte(len(seeds))}, 32)) {
				return nil, errors.New("wrong seed")
			}
			return func(c LaneConfig) Lane {
				attempts.Lock()
				defer attempts.Unlock()
				configs = append(configs, c)
				l := new(heldSubclients)
				lanes = append(lanes, l)
				return l
			}, nil
		}
		done := make(chan error, 1)
		go func() { done <- RunSDK(reader, &out, bufferSink{&diagnostics}, "test-sdk", bind) }()
		defer func() {
			input.Close()
			requireOK(t, <-done)
		}()
		send := func(line string) {
			_, err := io.WriteString(input, line+"\n")
			requireOK(t, err)
			synctest.Wait()
		}
		send(`{"cmd":"hello","protocol":2}`)
		send(`{"cmd":"connect","id":1,"identifier":" p ","Identifier":"wrong","connectId":"first","ConnectID":"wrong","seedBase64":"AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=","seedRpc":"rpc-a;rpc-b","numSubClients":2,"bulkNumSubClients":3,"fallbackDelayMs":1000,"preflightRpcEnabled":true}`)
		check := func(attempt int, rpc string, tls bool, counts [3]int) {
			t.Helper()
			attempts.Lock()
			defer attempts.Unlock()
			if len(configs) != 3*(attempt+1) {
				t.Fatalf("attempt %d: %d lanes", attempt, len(configs))
			}
			for i, name := range channels {
				want := LaneConfig{name, []string{"p", "p-media", "p-bulk"}[i], counts[i], rpc, tls}
				if got := configs[3*attempt+i]; got != want {
					t.Fatalf("lane %d: got %+v, want %+v", i, got, want)
				}
			}
			for i, l := range lanes[:3*attempt] {
				if l.closed != 1 {
					t.Fatalf("old lane %d closed %d times", i, l.closed)
				}
			}
		}
		custom := [3]int{2, 2, 3}
		check(0, "rpc-a", false, custom)
		advance := func(d time.Duration) { time.Sleep(d); synctest.Wait() }
		advance(time.Second)
		check(1, "rpc-a", true, custom)
		advance(time.Second)
		check(2, "rpc-b", false, custom)
		if len(seeds) != 1 || !bytes.Equal(seeds[0], make([]byte, 32)) {
			t.Fatal("retry rebound the seed or retained the decoded bytes")
		}
		for _, l := range lanes[:6] {
			requireOK(t, l.ready("stale"))
			requireOK(t, l.disconnected(true))
		}
		for _, l := range lanes[6:] {
			requireOK(t, l.ready("current"))
		}
		advance(2 * time.Second)
		check(2, "rpc-b", false, custom)
		send(`{"cmd":"setBulkSendPolicy","mode":"round_robin","concurrency":2}`)
		send(`{"cmd":"setBulkSendPolicy","mode":"fanout","concurrency":4}`)
		send(`{"cmd":"connect","id":2,"identifier":"p","seedHex":"0202020202020202020202020202020202020202020202020202020202020202","seedRpc":"rpc-a;rpc-b"}`)
		check(3, "rpc-b", false, [3]int{4, 8, 4})
		send(`{"cmd":"connect","id":3,"seedHex":"secret!"}`)
		advance(13 * time.Second)
		if len(lanes) != 12 || len(seeds) != 2 || !bytes.Equal(seeds[1], make([]byte, 32)) ||
			diagnostics.Len() != 0 || bytes.Contains(out.Bytes(), []byte("secret!")) {
			t.Fatal("rejected reconnect leaked input, selected a stale identity or retried")
		}
		for _, l := range lanes {
			if l.closed != 1 {
				t.Fatal("lane not retired exactly once")
			}
		}
		var events []string
		dec := json.NewDecoder(&out)
		for dec.More() {
			var r record
			requireOK(t, dec.Decode(&r))
			switch r["event"] {
			case "hello_ok":
				if r["sdk"] != "test-sdk" {
					t.Fatal("wrong SDK label")
				}
			case "ready":
				if r["connectId"] != "first" || r["bulkAddress"] != "current" {
					t.Fatal("wrong ready identity")
				}
			case "ok", "rpc_selected", "rpc_fallback_attempt", "rpc_preflight", "error":
			case "screen_share_queue_state", "bulk_queue_state", "bridge_control_send_summary", "bridge_media_send_summary":
				continue
			default:
				t.Fatalf("unexpected event %v", r["event"])
			}
			events = append(events, r["event"].(string))
		}
		want := []string{"hello_ok", "rpc_preflight", "rpc_selected", "ok", "rpc_fallback_attempt", "rpc_selected",
			"rpc_fallback_attempt", "rpc_selected", "ready", "ok", "ok", "ok", "error"}
		if !slices.Equal(events, want) {
			t.Fatalf("got %v, want %v", events, want)
		}
	})
}
