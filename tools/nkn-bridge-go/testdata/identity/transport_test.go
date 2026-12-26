package identity

import (
	"bufio"
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"net/http"
	"testing"
	"testing/synctest"

	nkn "github.com/nknorg/nkn-sdk-go"
)

// net.Pipe only. Fail after seeing the protocol on the wire, before the
// client could register. synctest also requires all SDK workers to exit.
func TestSDKWebSocketBootstrap(t *testing.T) {
	for _, secure := range []bool{false, true} {
		t.Run(map[bool]string{false: "ws", true: "wss"}[secure], func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				v, account, _, _ := sdkSendKeys(t)
				cfg := nkn.GetDefaultClientConfig()
				cfg.WSS = secure
				cfg.ConnectRetries = 1
				cfg.MsgCacheCleanupInterval = -1
				cfg.SeedRPCServerAddr = nkn.NewStringArray("http://127.0.0.1:1")
				var lookups, handshakes []string
				cfg.HttpDialContext = func(context.Context, string, string) (net.Conn, error) {
					client, server := net.Pipe()
					go func() {
						defer server.Close()
						req, err := http.ReadRequest(bufio.NewReader(server))
						if err != nil {
							t.Error(err)
							return
						}
						defer req.Body.Close()
						var call struct {
							Method string
							Params struct{ Address string }
						}
						if json.NewDecoder(req.Body).Decode(&call) != nil || call.Params.Address != "probe."+v.PublicKey {
							t.Error("wrong SDK route lookup")
							return
						}
						lookups = append(lookups, call.Method)
						fmt.Fprintf(server, "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"+`{"result":{"addr":"127.0.0.1:2","pubkey":"%s"}}`, v.PublicKeyB)
					}()
					return client, nil
				}
				cfg.WsDialContext = func(_ context.Context, _, addr string) (net.Conn, error) {
					if addr != "127.0.0.1:2" {
						t.Error("wrong WebSocket endpoint")
					}
					client, server := net.Pipe()
					go func() {
						defer server.Close()
						if secure {
							conn := tls.Server(server, &tls.Config{GetCertificate: func(*tls.ClientHelloInfo) (*tls.Certificate, error) {
								handshakes = append(handshakes, "TLS")
								return nil, errors.New("stop before registration")
							}})
							if conn.Handshake() == nil {
								t.Error("unexpected TLS success")
							}
							return
						}
						req, err := http.ReadRequest(bufio.NewReader(server))
						if err == nil && req.Header.Get("Upgrade") == "websocket" {
							handshakes = append(handshakes, "WS")
						}
					}()
					return client, nil
				}
				if c, err := nkn.NewMultiClient(account, "probe", 0, true, cfg); err == nil || c != nil {
					t.Fatal("failed handshake produced a client")
				}
				synctest.Wait()
				method, handshake := "getwsaddr", "WS"
				if secure {
					method, handshake = "getwssaddr", "TLS"
				}
				if len(lookups) != 1 || lookups[0] != method || len(handshakes) != 1 || handshakes[0] != handshake {
					t.Fatalf("lookups %v, handshakes %v", lookups, handshakes)
				}
			})
		})
	}
}
