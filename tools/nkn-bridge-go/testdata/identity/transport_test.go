package identity

import (
	"bufio"
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"

	nkn "github.com/nknorg/nkn-sdk-go"
)

func TestSDKCompletedDiscoveryReleasesRPC(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		cfg := nkn.GetDefaultClientConfig()
		cfg.SeedRPCServerAddr = nkn.NewStringArray("http://127.0.0.1:1")
		dial, server := net.Pipe()
		defer server.Close()
		cfg.HttpDialContext = func(context.Context, string, string) (net.Conn, error) { return dial, nil }
		closed := make(chan error, 1)
		go func() {
			r := bufio.NewReader(server)
			req, err := http.ReadRequest(r)
			if err != nil {
				closed <- err
				return
			}
			io.Copy(io.Discard, req.Body)
			req.Body.Close()
			// Normal HTTP/1.1 response, no server-initiated close.
			const body = `{"result":{"addr":"local"}}`
			fmt.Fprintf(server, "HTTP/1.1 200 OK\r\nContent-Length: %d\r\n\r\n%s", len(body), body)
			_, err = r.ReadByte()
			closed <- err
		}()
		node, err := nkn.GetWsAddrContext(t.Context(), "probe", cfg)
		if err != nil || node.Addr != "local" {
			t.Fatal("discovery did not complete")
		}
		synctest.Wait()
		select {
		case err := <-closed:
			if err != io.EOF {
				t.Fatalf("unexpected socket result: %v", err)
			}
		default:
			t.Fatal("completed SDK discovery left a private HTTP connection open")
		}
	})
}

func TestSDKCloseJoinsSiblingDial(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		v, account, _, _ := sdkSendKeys(t)
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgCacheCleanupInterval = -1
		sockets := configureSDKPipes(t, cfg, v.PublicKeyB, 1, nil)
		dial := cfg.WsDialContext
		var count atomic.Int32
		cancelled, release := make(chan struct{}), make(chan struct{})
		cfg.WsDialContext = func(ctx context.Context, network, addr string) (net.Conn, error) {
			if count.Add(1) == 1 {
				return dial(ctx, network, addr)
			}
			<-ctx.Done()
			close(cancelled)
			<-release
			return nil, ctx.Err()
		}
		mc, err := nkn.NewMultiClient(account, "probe", 1, true, cfg)
		if err != nil {
			t.Fatal(err)
		}
		defer (<-sockets).Close()
		synctest.Wait()
		if count.Load() != 2 || len(mc.GetClients()) != 1 {
			t.Fatal("expected one installed client and one blocked dial")
		}
		now := time.Now()
		done := make(chan error, 1)
		go func() { done <- mc.Close() }()
		<-cancelled
		synctest.Wait()
		if len(done) != 0 {
			t.Error("Close returned before the cancelled constructor exited")
		}
		close(release)
		if <-done != nil || time.Since(now) != 0 || len(mc.GetClients()) != 1 {
			t.Fatal("late installation or delayed close")
		}
	})
}

func TestSDKCloseInterruptsWriteAndReconnect(t *testing.T) {
	for _, step := range []string{"write", "reconnect"} {
		t.Run(step, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				v, account, _, _ := sdkSendKeys(t)
				cfg := nkn.GetDefaultClientConfig()
				cfg.MsgCacheCleanupInterval = -1
				mc, ws := openSDKPipes(t, cfg, account, "probe", v.PublicKeyB, 0)
				client := mc.GetDefaultClient()
				var sent chan error
				if step == "write" {
					sent = make(chan error, 1)
					go func() {
						_, err := mc.Send(nkn.NewStringArray(v.PublicKeyB), []byte("queued"), &nkn.MessageConfig{NoReply: true})
						sent <- err
					}()
				} else {
					ws[0].Close()
				}
				synctest.Wait()
				if len(sent) != 0 {
					t.Fatal("send did not wait for the pipe")
				}
				now := time.Now()
				if mc.Close() != nil || client.Close() != nil || !mc.IsClosed() || !client.IsClosed() {
					t.Fatal("close did not retire both owners")
				}
				if sent != nil && <-sent == nil {
					t.Fatal("blocked send reported success")
				}
				synctest.Wait()
				if time.Since(now) != 0 {
					t.Fatalf("close waited for timeout: %s", time.Since(now))
				}
			})
		})
	}
}

func TestSDKCancellationInterruptsBootstrap(t *testing.T) {
	for _, step := range []string{"rpc", "upgrade", "backoff"} {
		t.Run(step, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				v, account, _, _ := sdkSendKeys(t)
				cfg := nkn.GetDefaultClientConfig()
				cfg.MsgCacheCleanupInterval = -1
				cfg.SeedRPCServerAddr = nkn.NewStringArray("http://127.0.0.1:1")
				var calls, upgrades int
				cfg.HttpDialContext = func(context.Context, string, string) (net.Conn, error) {
					client, server := net.Pipe()
					go func() {
						defer server.Close()
						req, err := http.ReadRequest(bufio.NewReader(server))
						if err != nil {
							return
						}
						req.Body.Close()
						calls++
						if step == "rpc" {
							io.Copy(io.Discard, server)
						} else if step == "upgrade" {
							fmt.Fprintf(server, "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"+`{"result":{"addr":"127.0.0.1:2","pubkey":"%s"}}`, v.PublicKeyB)
						}
					}()
					return client, nil
				}
				cfg.WsDialContext = func(context.Context, string, string) (net.Conn, error) {
					client, server := net.Pipe()
					go func() {
						defer server.Close()
						upgrades++
						io.Copy(io.Discard, server)
					}()
					return client, nil
				}
				ctx, cancel := context.WithCancel(context.Background())
				defer cancel()
				result := make(chan error, 1)
				go func() {
					_, err := nkn.NewMultiClientContext(ctx, account, "probe", 0, true, cfg)
					result <- err
				}()
				synctest.Wait()
				if calls != 1 || (step == "upgrade") != (upgrades == 1) || len(result) != 0 {
					t.Fatal("did not reach the blocked SDK operation")
				}
				now := time.Now()
				cancel()
				if err := <-result; err == nil || time.Since(now) != 0 || calls != 1 {
					t.Fatalf("retired bootstrap: err=%v elapsed=%s calls=%d", err, time.Since(now), calls)
				}
			})
		})
	}
}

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
