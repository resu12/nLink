package identity

import (
	"bytes"
	"errors"
	"io"
	"slices"
	"testing"
	"testing/synctest"
	"time"

	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn-sdk-go/payloads"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/sdk"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

func registerSocket(t *testing.T, ws *websocket.Conn) {
	t.Helper()
	if err := ws.WriteJSON(map[string]any{"Action": "setClient", "Error": 0, "Result": struct{}{}}); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
}

func TestAdapterRegistrationAndSelectedSend(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		v, account, pub, priv := sdkSendKeys(t)
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgCacheCleanupInterval = -1
		sockets := configureSDKPipes(t, cfg, v.PublicKeyB, 2, nil)
		c := stdio.LaneConfig{Channel: "bulk", Identifier: "local-bulk", Subclients: 1, RPC: "http://127.0.0.1:1"}
		lane := sdk.NewLane(account, c, cfg)
		var ready []string
		var lost []bool
		if err := lane.Start(func(address string) error {
			ready = append(ready, address)
			return nil
		}, nil, func(closed bool) error {
			lost = append(lost, closed)
			return nil
		}); err != nil {
			t.Fatal(err)
		}
		defer lane.Close()
		addr := c.Identifier + "." + v.PublicKey
		dst := "peer-bulk." + v.PublicKeyB
		peers := make(map[string]*websocket.Conn)
		for range 2 {
			ws := <-sockets
			defer ws.Close()
			peers[readRegistration(t, ws)] = ws
		}
		original, numbered := peers[addr], peers["__0__."+addr]
		if original == nil || numbered == nil || len(ready) != 0 || len(lane.ReadyClientIDs()) != 0 {
			t.Fatal("wrong client addresses or premature readiness")
		}
		if wait, err := lane.BeginSend(dst, []byte{1}); wait != nil || !errors.Is(err, stdio.ErrBulkNotReady) {
			t.Fatal("admitted a send before registration")
		}
		registerSocket(t, numbered)
		if !slices.Equal(ready, []string{addr}) || !slices.Equal(lane.ReadyClientIDs(), []string{"__0__"}) {
			t.Fatal("numbered client alone should make the base address ready")
		}
		registerSocket(t, original)
		ids := lane.ReadyClientIDs()
		slices.Sort(ids)
		if !slices.Equal(ids, []string{"", "__0__"}) || len(ready) != 1 {
			t.Fatal("wrong registered set or repeated lane readiness")
		}

		shared := bytes.Repeat([]byte{7}, 16)
		body := []byte{0, 255, 42}
		if _, err := lane.BeginDirectSend(dst, body, false); err == nil {
			t.Fatal("unexpected reply-waiter admission")
		}
		for _, id := range ids {
			wait, err := lane.BeginSendWithClient(id, dst, body, true, shared)
			if err != nil || wait == nil {
				t.Fatalf("admission: %v", err)
			}
			prefix := ""
			if id != "" {
				prefix = id + "."
			}
			kind, packet, err := peers[prefix+addr].ReadMessage()
			if err != nil || kind != websocket.BinaryMessage || wait() != nil {
				t.Fatal("selected send failed")
			}
			msg := decryptOutbound(t, packet, prefix+dst, pub, priv)
			if !msg.NoReply || !bytes.Equal(msg.MessageId, shared) || !bytes.Equal(msg.Data, body) {
				t.Fatal("selected send lost its ID, bytes or NoReply")
			}
		}
		numbered.Close()
		synctest.Wait()
		if len(lost) != 0 || !slices.Equal(lane.ReadyClientIDs(), []string{""}) {
			t.Fatal("sibling disconnect retired the lane")
		}
		original.Close()
		synctest.Wait()
		if !slices.Equal(lost, []bool{false}) || len(lane.ReadyClientIDs()) != 0 {
			t.Fatal("missing or duplicate lane loss")
		}
		lane.Close()
		time.Sleep(3 * time.Second)
		synctest.Wait()
		if wait, err := lane.BeginSend(dst, body); wait != nil || !errors.Is(err, io.ErrClosedPipe) || len(sockets) != 0 || len(lost) != 1 {
			t.Fatal("retired adapter admitted a send, reconnected or signaled twice")
		}
	})
}

func TestAdapterBoundedReceive(t *testing.T) {
	for _, retire := range []bool{false, true} {
		name := "resume"
		if retire {
			name = "retire"
		}
		t.Run(name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				v, account, pub, priv := sdkSendKeys(t)
				cfg := nkn.GetDefaultClientConfig()
				cfg.MsgCacheCleanupInterval = -1
				cfg.MsgChanLen = 1
				sockets := configureSDKPipes(t, cfg, v.PublicKeyB, 1, nil)
				c := stdio.LaneConfig{Channel: "media", Identifier: "local-media", RPC: "http://127.0.0.1:1"}
				lane := sdk.NewLane(account, c, cfg)
				hold := make(chan struct{})
				initial := time.Now()
				var deliveries []byte
				src := "peer-media." + v.PublicKeyB
				if err := lane.Start(func(string) error { return nil }, func(source, topic string, data []byte, arrived time.Time) (bool, error) {
					if source != src || topic != "" || len(data) != 3 || data[0] != 255 || data[2] != 0 {
						t.Error("wrong SDK handoff")
						return false, nil
					}
					wantArrival := initial
					if data[1] == 66 {
						wantArrival = initial.Add(750 * time.Millisecond)
					}
					if !arrived.Equal(wantArrival) {
						t.Errorf("frame %d: observation moved by %v", data[1], arrived.Sub(wantArrival))
					}
					deliveries = append(deliveries, data[1])
					if data[1] == 0 {
						<-hold
					}
					return true, nil
				}, func(bool) error { t.Error("receive pressure is not a disconnect"); return nil }); err != nil {
					t.Fatal(err)
				}
				ws := <-sockets
				defer ws.Close()
				if readRegistration(t, ws) != c.Identifier+"."+v.PublicKey {
					t.Fatal("wrong registration")
				}
				registerSocket(t, ws)
				inject := func(n byte) {
					t.Helper()
					msg := &payloads.Payload{MessageId: bytes.Repeat([]byte{n + 1}, 8), Data: []byte{255, n, 0}, NoReply: true}
					if err := ws.WriteMessage(websocket.BinaryMessage, encryptedInbound(t, "__0__."+src, msg, pub, priv)); err != nil {
						t.Fatal(err)
					}
					synctest.Wait()
				}
				// One publishing + 64 waiting. The duplicate isn't an overflow.
				inject(0)
				inject(0)
				for k := 1; k <= 65; k++ {
					inject(byte(k))
				}
				if !bytes.Equal(deliveries, []byte{0}) || lane.TakeReceiveDrops() != 1 || lane.TakeReceiveDrops() != 0 {
					t.Fatal("expected a single adapter overflow, with the SDK reader still draining")
				}
				if retire {
					closed := make(chan struct{})
					go func() { lane.Close(); close(closed) }()
					synctest.Wait()
					select {
					case <-closed:
						t.Fatal("Close returned before publisher joined")
					default:
					}
					close(hold)
					<-closed
					if !bytes.Equal(deliveries, []byte{0}) {
						t.Fatal("retired backlog reached publisher")
					}
					return
				}
				time.Sleep(750 * time.Millisecond)
				close(hold)
				synctest.Wait()
				inject(65) // Already accepted by MultiClient, even though the drain dropped it.
				inject(66)
				lane.Close()
				var want []byte
				for k := 0; k <= 64; k++ {
					want = append(want, byte(k))
				}
				if !bytes.Equal(deliveries, append(want, 66)) || lane.TakeReceiveDrops() != 0 {
					t.Fatalf("unexpected ordered deliveries: %v", deliveries)
				}
			})
		})
	}
}

func TestAdapterCloseInterruptsBlockedSend(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		v, account, _, _ := sdkSendKeys(t)
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgCacheCleanupInterval = -1
		sockets := configureSDKPipes(t, cfg, v.PublicKeyB, 1, nil)
		lane := sdk.NewLane(account, stdio.LaneConfig{Channel: "control", RPC: "http://127.0.0.1:1"}, cfg)
		if err := lane.Start(func(string) error { return nil }, nil, func(bool) error { t.Error("owner close is not lane loss"); return nil }); err != nil {
			t.Fatal(err)
		}
		ws := <-sockets
		defer ws.Close()
		readRegistration(t, ws)
		registerSocket(t, ws)
		start := time.Now()
		wait, err := lane.BeginSend(v.PublicKeyB, []byte{0, 255})
		if err != nil || wait == nil {
			t.Fatal("expected admission")
		}
		result := make(chan error, 1)
		go func() { result <- wait() }()
		synctest.Wait()
		if len(result) != 0 {
			t.Fatal("writer was not blocked")
		}
		lane.Close()
		if <-result == nil || time.Since(start) != 0 {
			t.Fatal("shutdown must interrupt the pending write, not wait for a timeout")
		}
	})
}
