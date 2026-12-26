package identity

import (
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// Exercise an explicitly pinned child, not PATH or a "go run" wrapper.
type bridgeChild struct {
	cmd    *exec.Cmd
	in     io.WriteCloser
	stdout io.ReadCloser
	out    *bufio.Reader
	stderr bytes.Buffer
}

func startBridge(t *testing.T) *bridgeChild {
	t.Helper()
	return startBridgeWithStderr(t, nil)
}

func pinnedBridgePath(t *testing.T) string {
	t.Helper()
	pin := os.Getenv("NLINK_TEST_GO_BRIDGE_SHA256")
	if pin == "" {
		t.Skip("requires the local Go bridge build and its SHA-256")
	}
	dir := "../../../../artifacts/bridge-go"
	if os.Getenv("NLINK_TEST_GO_RACE") == "1" {
		dir = filepath.Join(dir, "race")
	}
	path, err := filepath.Abs(filepath.Join(dir, "nkn-bridge.exe"))
	if err != nil {
		t.Fatal(err)
	}
	image, err := os.ReadFile(path)
	if err != nil || !strings.EqualFold(fmt.Sprintf("%x", sha256.Sum256(image)), pin) {
		t.Fatal("missing or mismatched Go bridge executable")
	}
	return path
}

func startBridgeWithStderr(t *testing.T, stderr io.Writer) *bridgeChild {
	t.Helper()
	path := pinnedBridgePath(t)
	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	t.Cleanup(cancel)
	p := &bridgeChild{cmd: exec.CommandContext(ctx, path)}
	p.cmd.Env = append(os.Environ(), "NLINK_NKN_BULK_SEND_MODE=fanout", "NLINK_FIXTURE_TRANSPORT_HEALTH=1", "NLINK_FIXTURE_UNREADY_RPC=ignored")
	if stderr == nil {
		stderr = &p.stderr
	}
	p.cmd.Stderr = stderr
	var err error
	p.in, err = p.cmd.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	stdout, err := p.cmd.StdoutPipe()
	if err != nil {
		t.Fatal(err)
	}
	p.stdout, p.out = stdout, bufio.NewReader(stdout)
	if err := p.cmd.Start(); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if p.cmd.ProcessState == nil {
			cancel()
			p.in.Close()
			_ = p.cmd.Wait()
		}
	})
	return p
}

func (p *bridgeChild) write(t *testing.T, data []byte) {
	t.Helper()
	if n, err := p.in.Write(data); err != nil || n != len(data) {
		t.Fatalf("writing bridge stdin: %v", err)
	}
}

func (p *bridgeChild) command(t *testing.T, fields map[string]any) {
	t.Helper()
	data, err := json.Marshal(fields)
	if err != nil {
		t.Fatal(err)
	}
	p.write(t, append(data, '\n'))
}

func (p *bridgeChild) event(t *testing.T, want string) map[string]any {
	t.Helper()
	for {
		start, err := p.out.Peek(1)
		if err != nil {
			t.Fatalf("waiting for %s: %v", want, err)
		}
		if start[0] == 0 {
			if want == "binary" {
				return nil
			}
			t.Fatalf("unexpected binary record while waiting for %s", want)
		}
		raw, err := p.out.ReadBytes('\n')
		if err != nil {
			t.Fatalf("reading %s: %v", want, err)
		}
		var r map[string]any
		if json.Unmarshal(raw, &r) != nil {
			t.Fatalf("non-JSON output while waiting for %s", want)
		}
		kind, _ := r["event"].(string)
		if kind == "" {
			kind, _ = r["type"].(string)
		}
		if kind == want && want != "binary" {
			return r
		}
		switch kind {
		case "bridge_control_send_summary", "bridge_media_send_summary", "bridge_bulk_send_summary", "bulk_queue_state", "screen_share_queue_state":
			continue
		}
		t.Fatalf("unexpected bridge record while waiting for %s", want)
	}
}

func (p *bridgeChild) finish(t *testing.T) {
	t.Helper()
	if p.event(t, "disconnected")["reason"] != "shutdown" {
		t.Fatal("missing orderly shutdown")
	}
	trailing, err := io.ReadAll(p.out)
	if err != nil || len(trailing) != 0 {
		t.Fatal("trailing bridge output")
	}
	if err := p.cmd.Wait(); err != nil {
		t.Fatalf("bridge exit: %v", err)
	}
	if p.stderr.Len() != 0 {
		t.Fatalf("unexpected child stderr (%d bytes)", p.stderr.Len())
	}
}

func TestBridgeExecutableBrokenOutput(t *testing.T) {
	p := startBridge(t)
	if err := p.stdout.Close(); err != nil {
		t.Fatal(err)
	}
	p.command(t, map[string]any{"cmd": "ping", "id": "not-for-diagnostics"})
	if err := p.cmd.Wait(); err == nil || p.cmd.ProcessState.ExitCode() != 1 || p.stderr.String() != "Bridge stream failed.\n" {
		t.Fatal("broken stdout should terminate the child with only a fixed diagnostic")
	}
}

func TestBridgeExecutableProtocol(t *testing.T) {
	for _, closeBy := range []string{"shutdown", "eof"} {
		t.Run(closeBy, func(t *testing.T) {
			p := startBridge(t)
			p.write(t, []byte("{\"cmd\":\"hel"))
			p.write(t, []byte("lo\",\"id\":1,\"protocol\":2}\n"))
			r := p.event(t, "hello_ok")
			if r["protocol"] != 2.0 || r["id"] != 1.0 || fmt.Sprint(r["channels"]) != "[control media bulk]" || r["sdk"] != "nkn-sdk-go@v1.4.8+nlink" {
				t.Fatal("wrong hello capabilities")
			}
			a, _ := identitySeeds()
			p.command(t, map[string]any{"cmd": "connect", "id": 2, "seedHex": hex.EncodeToString(a[:31]), "seedRpc": "http://127.0.0.1:1"})
			r = p.event(t, "error")
			if r["cmd"] != "connect" || r["id"] != 2.0 || r["reason"] != "bad seed size" || len(r) != 4 {
				t.Fatal("unredacted or missing identity rejection")
			}
			p.command(t, map[string]any{"cmd": "ping", "id": "still-running"})
			if p.event(t, "pong")["id"] != "still-running" {
				t.Fatal("ping failed after rejection")
			}
			if closeBy == "shutdown" {
				p.command(t, map[string]any{"cmd": "shutdown"})
			} else {
				p.write(t, []byte{0, 2, 1})
				p.in.Close()
			}
			p.finish(t)
		})
	}
}
