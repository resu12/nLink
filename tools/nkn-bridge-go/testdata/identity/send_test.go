package identity

import (
	"bufio"
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"reflect"
	"slices"
	"strings"
	"testing"
	"testing/synctest"
	"time"

	"github.com/golang/protobuf/proto"
	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn-sdk-go/payloads"
	"github.com/nknorg/nkn/v2/crypto/ed25519"
	"github.com/nknorg/nkn/v2/pb"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/sdk"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
	"golang.org/x/crypto/nacl/box"
)

// Both SDK dial hooks terminate at net.Pipe. No listener, DNS or network.
type upgradePipe struct {
	*httptest.ResponseRecorder
	conn net.Conn
	buf  *bufio.ReadWriter
}

func (p upgradePipe) Hijack() (net.Conn, *bufio.ReadWriter, error) {
	return p.conn, p.buf, nil
}

type sdkSendLane struct {
	identityLane
	client *nkn.MultiClient
	packet chan []byte
}

// Binary BeginSend has no options parameter. This offline SDK adapter uses
// Node's no-reply policy and lets the SDK choose the ID on each call.
func (l *sdkSendLane) BeginSend(dst string, data []byte) (func() error, error) {
	return l.BeginDirectSend(dst, data, true)
}

func (l *sdkSendLane) BeginDirectSend(dst string, data []byte, noReply bool) (func() error, error) {
	if !noReply {
		return nil, errors.New("bridge omitted noReply")
	}
	return nil, sdk.Send(l.client, nkn.NewStringArray(dst), data)
}

func openSDKPipes(t *testing.T, cfg *nkn.ClientConfig, account *nkn.Account, id, nodeKey string, subClients int) (*nkn.MultiClient, []*websocket.Conn) {
	t.Helper()
	return openSDKPipesWithSubscribers(t, cfg, account, id, nodeKey, subClients, nil)
}

func configureSDKPipes(t *testing.T, cfg *nkn.ClientConfig, nodeKey string, count int,
	lookup func(string, json.RawMessage) any) <-chan *websocket.Conn {
	t.Helper()
	cfg.SeedRPCServerAddr = nkn.NewStringArray("http://127.0.0.1:1")
	cfg.ConnectRetries, cfg.RPCConcurrency = 1, 1
	cfg.HttpDialContext = func(context.Context, string, string) (net.Conn, error) {
		client, server := net.Pipe()
		go func() {
			defer server.Close()
			req, err := http.ReadRequest(bufio.NewReader(server))
			if err != nil {
				return
			}
			defer req.Body.Close()
			var rpc struct {
				Method string
				Params json.RawMessage
			}
			if json.NewDecoder(req.Body).Decode(&rpc) != nil {
				return
			}
			if rpc.Method != "getwsaddr" && lookup != nil {
				result := lookup(rpc.Method, rpc.Params)
				fmt.Fprint(server, "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n")
				if result == nil {
					fmt.Fprint(server, `{"error":{"code":1,"message":"fixture page limit"}}`)
					return
				}
				json.NewEncoder(server).Encode(map[string]any{"result": result})
				return
			}
			if rpc.Method != "getwsaddr" {
				return
			}
			fmt.Fprintf(server, "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"+`{"result":{"addr":"127.0.0.1:2","pubkey":"%s"}}`, nodeKey)
		}()
		return client, nil
	}
	sockets := make(chan *websocket.Conn, count)
	cfg.WsDialContext = func(context.Context, string, string) (net.Conn, error) {
		client, server := net.Pipe()
		go func() {
			buf := bufio.NewReadWriter(bufio.NewReader(server), bufio.NewWriter(server))
			req, err := http.ReadRequest(buf.Reader)
			if err != nil {
				server.Close()
				return
			}
			ws, err := (&websocket.Upgrader{}).Upgrade(upgradePipe{httptest.NewRecorder(), server, buf}, req, nil)
			if err != nil {
				server.Close()
				return
			}
			sockets <- ws
		}()
		return client, nil
	}
	return sockets
}

func openSDKPipesWithSubscribers(t *testing.T, cfg *nkn.ClientConfig, account *nkn.Account, id, nodeKey string, subClients int,
	subscribers func(json.RawMessage) any) (*nkn.MultiClient, []*websocket.Conn) {
	t.Helper()
	count := max(1, subClients)
	sockets := configureSDKPipes(t, cfg, nodeKey, count, func(method string, params json.RawMessage) any {
		if method == "getsubscribers" && subscribers != nil {
			return subscribers(params)
		}
		return nil
	})
	// Either the unprefixed original alone, or only numbered subclients.
	mc, err := nkn.NewMultiClient(account, id, subClients, subClients == 0, cfg)
	if err != nil {
		t.Fatal(err)
	}
	pipes := make([]*websocket.Conn, count)
	addresses := []string{mc.Address()}
	if subClients > 0 {
		addresses = make([]string, subClients)
		for i := range addresses {
			addresses[i] = fmt.Sprintf("__%d__.%s", i, mc.Address())
		}
	}
	t.Cleanup(func() {
		mc.Close()
		for _, client := range mc.GetClients() {
			client.Close()
		}
		for _, ws := range pipes {
			if ws != nil {
				ws.Close()
			}
		}
	})
	for range count {
		ws := <-sockets
		// Subclients can dial in either order. Bind each socket by its registration.
		slot := slices.Index(addresses, readRegistration(t, ws))
		if slot < 0 || pipes[slot] != nil {
			t.Fatal("unexpected or repeated SDK address")
		}
		pipes[slot] = ws
		if err := ws.WriteJSON(map[string]any{"Action": "setClient", "Error": 0, "Result": struct{}{}}); err != nil {
			t.Fatal(err)
		}
		select {
		case <-mc.OnConnect.C:
		case <-time.After(2 * time.Second):
			t.Fatal("offline SDK did not become ready")
		}
	}
	return mc, pipes
}

func readRegistration(t *testing.T, ws *websocket.Conn) string {
	t.Helper()
	challenge := make([]byte, 32)
	rand.Read(challenge)
	if err := ws.WriteJSON(map[string]any{"Action": "authChallenge", "Error": 0, "Challenge": hex.EncodeToString(challenge)}); err != nil {
		t.Fatal(err)
	}
	var hello struct{ Action, Addr, ClientSalt, Signature string }
	if err := ws.ReadJSON(&hello); err != nil || hello.Action != "setClient" {
		t.Fatal("invalid SDK registration")
	}
	key, keyErr := hex.DecodeString(hello.Addr[strings.LastIndexByte(hello.Addr, '.')+1:])
	salt, saltErr := hex.DecodeString(hello.ClientSalt)
	signature, sigErr := hex.DecodeString(hello.Signature)
	if keyErr != nil || saltErr != nil || len(salt) != 32 || sigErr != nil {
		t.Fatal("invalid SDK registration fields")
	}
	digest := sha256.Sum256(append(challenge, salt...))
	if err := ed25519.Verify(key, digest[:], signature); err != nil {
		t.Fatal("registration did not authenticate the address on this socket")
	}
	return hello.Addr
}

func newSendLane(t *testing.T, account *nkn.Account, id, nodeKey string) *sdkSendLane {
	t.Helper()
	cfg := nkn.GetDefaultClientConfig()
	cfg.MsgCacheCleanupInterval = -1 // No background janitor outliving the synctest.
	mc, pipes := openSDKPipes(t, cfg, account, id, nodeKey, 0)
	return captureSDKSendLane(mc, pipes[0])
}

func captureSDKSendLane(mc *nkn.MultiClient, ws *websocket.Conn) *sdkSendLane {
	lane := &sdkSendLane{identityLane{mc.Address()}, mc, make(chan []byte, 2)}
	go func() {
		defer close(lane.packet)
		for {
			kind, data, err := ws.ReadMessage()
			if err != nil || kind != websocket.BinaryMessage {
				return
			}
			lane.packet <- data
		}
	}()
	return lane
}

type sendVector struct{ Channel, Sender, Recipient, Hex string }

func readSendVectors(t *testing.T) []sendVector {
	t.Helper()
	var sends []sendVector
	raw, err := os.ReadFile("send-vectors.json")
	if err != nil || json.Unmarshal(raw, &sends) != nil || len(sends) != 3 ||
		sends[0].Channel != "control" || sends[1].Channel != "media" || sends[2].Channel != "bulk" {
		t.Fatal("invalid send vectors")
	}
	return sends
}

func sdkSendKeys(t *testing.T) (identityVectors, *nkn.Account, *[32]byte, *[32]byte) {
	t.Helper()
	v := readIdentityVectors(t)
	a, b := identitySeeds()
	sender, err := nkn.NewAccount(a)
	if err != nil || hex.EncodeToString(sender.PubKey()) != v.PublicKey {
		t.Fatal("invalid synthetic sender")
	}
	receiver, err := nkn.NewAccount(b)
	if err != nil || hex.EncodeToString(receiver.PubKey()) != v.PublicKeyB {
		t.Fatal("invalid synthetic recipient")
	}
	pub, ok := ed25519.PublicKeyToCurve25519PublicKey((*[32]byte)(sender.PubKey()))
	if !ok {
		t.Fatal("invalid sender public key")
	}
	priv := ed25519.PrivateKeyToCurve25519PrivateKey((*[64]byte)(receiver.PrivKey()))
	return v, sender, pub, priv
}

func (lane *sdkSendLane) checkSend(t *testing.T, send sendVector, destination string, pub, priv *[32]byte) []byte {
	t.Helper()
	// v1.4.8 registers waiters before writing. Inspect the idle original
	// client's cache after success, with no inbound response or expiry.
	cache := reflect.ValueOf(lane.client.GetDefaultClient()).Elem().FieldByName("responseChannels")
	if cache.Elem().FieldByName("items").Len() != 0 {
		t.Fatalf("%s registered a reply waiter", send.Channel)
	}
	payload := decryptOutbound(t, <-lane.packet, destination, pub, priv)
	if payload.Type != payloads.PayloadType_BINARY ||
		!payload.NoReply || hex.EncodeToString(payload.Data) != send.Hex {
		t.Fatalf("%s: invalid decrypted payload or missing NoReply", send.Channel)
	}
	return payload.MessageId
}

func TestSDKSendParity(t *testing.T) {
	v, sender, pub, priv := sdkSendKeys(t)
	sends := readSendVectors(t)

	lanes := make(map[string]*sdkSendLane)
	var input, out bytes.Buffer
	var diag diagnostics
	input.WriteString("{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n")
	for _, send := range sends {
		lanes[send.Sender] = newSendLane(t, sender, send.Sender, v.PublicKeyB)
		data, err := hex.DecodeString(send.Hex)
		if err != nil {
			t.Fatal(err)
		}
		if err := json.NewEncoder(&input).Encode(map[string]any{
			"cmd": "send", "id": send.Channel, "channel": send.Channel,
			"destination": send.Recipient + "." + v.PublicKeyB, "payloadBase64": data,
		}); err != nil {
			t.Fatal(err)
		}
	}
	input.WriteString("{\"cmd\":\"shutdown\"}\n")
	if err := stdio.Run(io.NopCloser(&input), &out, &diag, func(id string) stdio.Lane { return lanes[id] }); err != nil {
		t.Fatal(err)
	}
	var acks []string
	dec := json.NewDecoder(&out)
	for {
		var r struct{ Event, Cmd, ID string }
		if err := dec.Decode(&r); err == io.EOF {
			break
		} else if err != nil || r.Event == "error" {
			t.Fatal("unexpected bridge error or malformed response")
		}
		if r.Event == "ok" && r.Cmd == "send" {
			acks = append(acks, r.ID)
		}
	}
	if !slices.Equal(acks, []string{"control", "media", "bulk"}) {
		t.Fatal("expected exactly one send ACK per lane")
	}
	for _, send := range sends {
		lanes[send.Sender].checkSend(t, send, send.Recipient+"."+v.PublicKeyB, pub, priv)
	}
	t.Log("Go: control/media/bulk encrypted, exact destinations and bytes, noReply=true, no waiters; wire NoReply=true/true/true")
}

func sdkSendFrame(channel int, dst string, data []byte) []byte {
	frame := make([]byte, 16)
	frame[1], frame[2], frame[3] = 2, 1, byte(channel) // Protocol v2, send.
	binary.LittleEndian.PutUint16(frame[6:], uint16(len(dst)))
	binary.LittleEndian.PutUint32(frame[10:], uint32(len(data)))
	return append(append(frame, dst...), data...)
}

func TestSDKSendControlRetry(t *testing.T) {
	v, sender, pub, priv := sdkSendKeys(t)
	control := readSendVectors(t)[0]
	dst := control.Recipient + "." + v.PublicKeyB
	data, err := hex.DecodeString(control.Hex)
	if err != nil {
		t.Fatal(err)
	}
	frame := sdkSendFrame(0, dst, data)

	synctest.Test(t, func(t *testing.T) {
		lane := newSendLane(t, sender, control.Sender, v.PublicKeyB)
		reader, input := io.Pipe()
		defer input.Close()
		var diag diagnostics
		done := make(chan error, 1)
		go func() {
			done <- stdio.Run(reader, io.Discard, &diag, func(id string) stdio.Lane {
				if id == control.Sender {
					return lane
				}
				return identityLane{id + "." + v.PublicKey}
			})
		}()
		if _, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n"); err != nil {
			t.Fatal(err)
		}
		var ids [2][]byte
		for i := range ids {
			if _, err := input.Write(frame); err != nil {
				t.Fatal(err)
			}
			synctest.Wait()
			if len(lane.packet) != 1 || diag.Len() != 0 {
				t.Fatalf("attempt %d: expected one SDK packet and no diagnostics", i+1)
			}
			ids[i] = lane.checkSend(t, control, dst, pub, priv)
			if len(ids[i]) != nkn.MessageIDSize {
				t.Fatalf("attempt %d: missing or invalid SDK ID", i+1)
			}
		}
		if bytes.Equal(ids[0], ids[1]) {
			t.Fatal("identical control frames reused an SDK message ID")
		}
		input.Close()
		if err := <-done; err != nil || len(lane.packet) != 0 || diag.Len() != 0 {
			t.Fatal("unexpected bridge error or additional send at shutdown")
		}
		t.Log("Go: identical binary control frames, two distinct SDK IDs, encrypted, exact destination and bytes, noReply=true, no waiters; wire NoReply=true/true")
	})
}

func outboundEnvelope(t *testing.T, data []byte, destination string) []byte {
	t.Helper()
	var frame pb.ClientMessage
	var outbound pb.OutboundMessage
	if proto.Unmarshal(data, &frame) != nil || frame.MessageType != pb.ClientMessageType_OUTBOUND_MESSAGE ||
		proto.Unmarshal(frame.Message, &outbound) != nil || len(outbound.Payloads) != 1 ||
		!slices.Equal(outbound.Dests, []string{destination}) {
		t.Fatal("wrong destination or frame")
	}
	return outbound.Payloads[0]
}

func decryptOutbound(t *testing.T, data []byte, destination string, pub, priv *[32]byte) *payloads.Payload {
	t.Helper()
	return decryptEnvelope(t, outboundEnvelope(t, data, destination), pub, priv)
}

func decryptEnvelope(t *testing.T, data []byte, pub, priv *[32]byte) *payloads.Payload {
	t.Helper()
	var envelope payloads.Message
	if proto.Unmarshal(data, &envelope) != nil || !envelope.Encrypted || len(envelope.Nonce) != 24 {
		t.Fatal("expected encrypted envelope")
	}
	clear, ok := box.Open(nil, envelope.Payload, (*[24]byte)(envelope.Nonce), pub, priv)
	var payload payloads.Payload
	if !ok || proto.Unmarshal(clear, &payload) != nil {
		t.Fatal("invalid encrypted payload")
	}
	return &payload
}
