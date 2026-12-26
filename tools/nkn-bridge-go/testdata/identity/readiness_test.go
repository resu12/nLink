package identity

import (
	"encoding/json"
	"testing"
	"testing/synctest"
	"time"

	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn/v2/api/common/errcode"
)

func TestSDKOnlyCurrentRegistrationCanSend(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		v, account, _, _ := sdkSendKeys(t)
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgCacheCleanupInterval = -1
		sockets := configureSDKPipes(t, cfg, v.PublicKeyB, 2, nil)
		mc, err := nkn.NewMultiClient(account, "probe", 1, true, cfg)
		if err != nil {
			t.Fatal(err)
		}
		defer mc.Close()
		peers := make(map[string]*websocket.Conn)
		for range 2 {
			ws := <-sockets
			defer ws.Close()
			peers[readRegistration(t, ws)] = ws
		}
		original, sibling := mc.GetClient(-1), mc.GetClient(0)
		if original == nil || sibling == nil || original.IsReady() || sibling.IsReady() {
			t.Fatal("socket setup is not registration")
		}
		reject := func() {
			t.Helper()
			_, err := mc.SendWithClient(-1, nkn.NewStringArray(v.PublicKeyB), []byte{1}, &nkn.MessageConfig{NoReply: true})
			if err != nkn.ErrClientNotReady {
				t.Fatalf("unregistered send error: %v", err)
			}
		}
		reject()
		// Incomplete control records must neither register nor retire the socket.
		for _, partial := range []map[string]any{
			{"Error": 0},
			{"Action": "setClient", "Result": struct{}{}},
			{"Action": "setClient", "Error": nil, "Result": struct{}{}},
			{"Action": "setClient", "Error": errcode.WRONG_NODE},
			{"Action": "setClient", "Error": 0},
			{"Action": "setClient", "Error": 0, "Result": nil},
			{"Action": "authChallenge", "Error": 0},
			{"Action": "updateSigChainBlockHash", "Error": 0},
		} {
			if err := peers[original.Address()].WriteJSON(partial); err != nil {
				t.Fatal(err)
			}
			synctest.Wait()
			if original.IsReady() || original.IsClosed() || len(mc.ReadyChanged) != 0 || len(mc.OnConnect.C) != 0 {
				t.Fatal("incomplete SDK response changed registration")
			}
		}
		reject()
		registered := map[string]any{"Action": "setClient", "Error": 0, "Result": struct{}{}}
		register := func(ws *websocket.Conn) {
			t.Helper()
			if ws == nil || ws.WriteJSON(registered) != nil {
				t.Fatal("registration response failed")
			}
			synctest.Wait()
			if len(mc.ReadyChanged) == 0 || len(mc.OnConnect.C) == 0 {
				t.Fatal("missing registration wakeup")
			}
			<-mc.ReadyChanged
			<-mc.OnConnect.C
		}
		register(peers[sibling.Address()])
		if original.IsReady() || !sibling.IsReady() {
			t.Fatal("sibling readiness leaked to original")
		}
		register(peers[original.Address()])
		original.Reconnect(nil)
		synctest.Wait()
		if original.IsReady() || !sibling.IsReady() || len(mc.ReadyChanged) == 0 {
			t.Fatal("lost the healthy sibling or missed retirement")
		}
		<-mc.ReadyChanged
		if err := peers[original.Address()].WriteJSON(registered); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
		time.Sleep(time.Second)
		synctest.Wait()
		ws := <-sockets
		defer ws.Close()
		if readRegistration(t, ws) != original.Address() || original.IsReady() || len(mc.ReadyChanged) != 0 || len(mc.OnConnect.C) != 0 {
			t.Fatal("retired response registered the replacement")
		}
		reject()
		register(ws)
		time.Sleep(2 * time.Second)
		synctest.Wait()
		if !original.IsReady() || !sibling.IsReady() || len(sockets) != 0 {
			t.Fatal("replacement registration lost or old socket requested another dial")
		}
		out := captureSDKSendLane(mc, ws)
		if _, err := mc.SendWithClient(-1, nkn.NewStringArray(v.PublicKeyB), []byte{2}, &nkn.MessageConfig{NoReply: true}); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
		if len(out.packet) != 1 {
			t.Fatal("expected one successful replacement send")
		}
	})
}

func TestSDKDelayedSendDoesNotCrossSockets(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		v, account, _, _ := sdkSendKeys(t)
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgCacheCleanupInterval = -1
		lookup, release := make(chan struct{}), make(chan struct{})
		sockets := configureSDKPipes(t, cfg, v.PublicKeyB, 1, func(method string, _ json.RawMessage) any {
			if method != "getregistrant" {
				return nil
			}
			close(lookup)
			<-release
			return map[string]string{"registrant": v.PublicKeyB}
		})
		mc, err := nkn.NewMultiClient(account, "probe", 0, true, cfg)
		if err != nil {
			t.Fatal(err)
		}
		defer mc.Close()
		register := func(ws *websocket.Conn) {
			t.Helper()
			if readRegistration(t, ws) != mc.Address() || ws.WriteJSON(map[string]any{"Action": "setClient", "Error": 0, "Result": struct{}{}}) != nil {
				t.Fatal("registration failed")
			}
			synctest.Wait()
			if !mc.GetClient(-1).IsReady() {
				t.Fatal("missing registration")
			}
		}
		first := <-sockets
		defer first.Close()
		register(first)
		send := func(dest string) error {
			_, err := mc.SendWithClient(-1, nkn.NewStringArray(dest), []byte{1}, &nkn.MessageConfig{NoReply: true})
			return err
		}
		result := make(chan error, 1)
		go func() { result <- send("peername") }()
		<-lookup
		mc.GetClient(-1).Reconnect(nil)
		synctest.Wait()
		time.Sleep(time.Second)
		next := <-sockets
		defer next.Close()
		register(next)
		out := captureSDKSendLane(mc, next)
		close(release)
		if err := <-result; err != nkn.ErrClientNotReady {
			t.Fatalf("delayed send error: %v", err)
		}
		synctest.Wait()
		if len(out.packet) != 0 {
			t.Fatal("retired send reached replacement socket")
		}
		if err := send(v.PublicKeyB); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
		if len(out.packet) != 1 {
			t.Fatal("expected one new send after registration")
		}
	})
}
