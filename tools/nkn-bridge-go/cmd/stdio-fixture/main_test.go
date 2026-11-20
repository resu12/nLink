package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"os"
	"os/exec"
	"strings"
	"testing"
	"testing/synctest"
	"time"

	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

type countedLane struct {
	*fixtureLane
	closes int
}

func (l *countedLane) Close() { l.closes++; l.fixtureLane.Close() }

func TestRejectedSendBehindBlockedLossStillShutsDown(t *testing.T) {
	in, input := io.Pipe()
	stderr, diagnostic := io.Pipe()
	defer stderr.Close()
	defer input.Close()
	var out bytes.Buffer
	var lanes []*countedLane
	done := make(chan error, 1)
	go func() {
		makeLane := newFixtureLanes()
		done <- stdio.Run(in, &out, diagnostic, func(id string) stdio.Lane {
			l := &countedLane{fixtureLane: makeLane(id).(*fixtureLane)}
			lanes = append(lanes, l)
			return l
		})
	}()
	send := func(dest string) []byte {
		h := make([]byte, 16)
		h[1], h[2], h[3] = 2, 1, 1
		binary.LittleEndian.PutUint16(h[6:], uint16(len(dest)))
		return append(h, dest...)
	}
	if _, err := input.Write(append([]byte("{\"cmd\":\"connect\"}\n"), send("disconnect.fixture")...)); err != nil {
		t.Fatal(err)
	}
	var first [1]byte
	if _, err := io.ReadFull(stderr, first[:]); err != nil || first[0] != 'I' {
		t.Fatalf("expected a blocked loss diagnostic, got %q, %v", first, err)
	}
	rejected := send("reject.fixture")
	rejected[3] = 0 // Exercise a rejection on the stdin command loop, not the media worker.
	stream := append(bytes.Repeat(rejected, 8), "{\"cmd\":\"ping\",\"id\":9}\n{\"cmd\":\"shutdown\"}\n"...)
	if _, err := input.Write(stream); err != nil {
		t.Fatal(err)
	}
	input.Close()
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(1500 * time.Millisecond):
		stderr.Close() // Rescue the old implementation only after recording failure.
		<-done
		t.Fatal("rejected SEND prevented shutdown with stderr undrained")
	}
	if !strings.Contains(out.String(), `"type":"pong"`) || !strings.Contains(out.String(), `"reason":"shutdown"`) || len(lanes) != 3 {
		t.Fatalf("unexpected protocol output or lane count: %q, %d", out.String(), len(lanes))
	}
	for _, l := range lanes {
		if l.closes != 1 {
			t.Fatalf("lane closed %d times", l.closes)
		}
	}
}

func TestFatalStdoutExitsChild(t *testing.T) {
	// Use the real fixture entry point and OS stderr; no SDK or network.
	args := os.Args
	if len(args) >= 3 && args[len(args)-2] == "--fixture-fatal-child" {
		if args[len(args)-1] == "blocked" {
			go func() { _, _ = os.Stderr.Write(bytes.Repeat([]byte{'x'}, 2<<20)) }()
		}
		_ = os.Stdout.Close() // Make the first pong fail on every OS.
		main()
		os.Exit(0) // Returning from main on failure would be incorrect.
	}
	for _, mode := range []string{"healthy", "blocked"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			defer cancel()
			cmd := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestFatalStdoutExitsChild$", "--", "--fixture-fatal-child", mode)
			input, err := cmd.StdinPipe()
			if err != nil {
				t.Fatal(err)
			}
			stderr, err := cmd.StderrPipe()
			if err != nil {
				t.Fatal(err)
			}
			if err := cmd.Start(); err != nil {
				t.Fatal(err)
			}
			defer func() {
				cancel()
				if cmd.ProcessState == nil {
					_ = cmd.Wait()
				}
			}()
			if mode == "blocked" {
				var first [1]byte
				if _, err := io.ReadFull(stderr, first[:]); err != nil || first[0] != 'x' {
					t.Fatalf("child did not enter stderr write: %q, %v", first, err)
				}
			}
			if _, err := io.WriteString(input, "{\"cmd\":\"ping\"}\n"); err != nil {
				t.Fatal(err)
			}
			if mode == "healthy" {
				p, err := io.ReadAll(stderr)
				if err != nil || !bytes.HasPrefix(p, []byte("write bridge stdout:")) {
					t.Fatalf("fatal diagnostic: %q, %v", p, err)
				}
			}
			var exit *exec.ExitError
			err = cmd.Wait()
			if ctx.Err() != nil || !errors.As(err, &exit) || exit.ExitCode() != 1 {
				t.Fatalf("want prompt exit 1, got %v (deadline: %v)", err, ctx.Err())
			}
		})
	}
}

func TestInlineDisconnectDoesNotBlockCommands(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		in, input := io.Pipe()
		stderr, diagnostic := io.Pipe()
		defer input.Close()
		defer stderr.Close()
		var out bytes.Buffer
		done := make(chan error, 1)
		go func() {
			done <- stdio.Run(in, &out, diagnostic, newFixtureLanes())
		}()
		const dest = "disconnect.fixture"
		h := make([]byte, 16)
		h[1], h[2], h[3] = 2, 1, 1 // A media SEND invokes the disconnect callback inline.
		binary.LittleEndian.PutUint16(h[6:], uint16(len(dest)))
		send := append(h, dest...)
		stream := append([]byte("{\"cmd\":\"connect\",\"id\":1}\n"), send...)
		if _, err := input.Write(stream); err != nil {
			t.Fatal(err)
		}
		var first [1]byte
		if _, err := io.ReadFull(stderr, first[:]); err != nil || first[0] != 'I' {
			t.Fatalf("loss diagnostic did not start: %q, %v", first, err)
		}
		if _, err := input.Write(append(bytes.Repeat(send, 31), "{\"cmd\":\"ping\",\"id\":2}\n{\"cmd\":\"connect\",\"id\":3}\n"...)); err != nil {
			t.Fatal(err)
		}
		synctest.Wait() // Only one byte drained: the first stderr write is still blocked.
		dec := json.NewDecoder(bytes.NewReader(out.Bytes()))
		for _, want := range []string{"ok", "ready", "pong", "ok", "ready"} {
			var r map[string]any
			err := dec.Decode(&r)
			for err == nil && r["event"] == "screen_share_queue_state" {
				r = nil
				err = dec.Decode(&r)
			}
			if err != nil || (r["event"] != want && r["type"] != want) {
				t.Errorf("while stderr blocked: wanted %s, got %v (%v)", want, r, err)
				break
			}
		}
		input.Close()
		synctest.Wait()
		// A permanently undrained optional log must not keep the child alive on exit.
		select {
		case err := <-done:
			if err != nil {
				t.Fatal(err)
			}
		case <-time.After(time.Second):
			t.Error("shutdown waited for the parent to drain stderr")
			stderr.Close()
			<-done
		}
	})
}
