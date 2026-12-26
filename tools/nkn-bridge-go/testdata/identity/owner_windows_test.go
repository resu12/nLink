package identity

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"testing"
	"time"
)

func TestBridgeExecutableOwnerExit(t *testing.T) {
	path := pinnedBridgePath(t)
	if os.Getenv("NLINK_TEST_OWNER_HELPER") == "1" {
		child := exec.Command(path)
		child.Env = append(os.Environ(), fmt.Sprintf("NLINK_BRIDGE_OWNER_PID=%d", os.Getpid()))
		child.Stdin = os.Stdin
		out, err := child.StdoutPipe()
		if err != nil {
			t.Fatal(err)
		}
		if err := child.Start(); err != nil {
			t.Fatal(err)
		}
		fmt.Println(child.Process.Pid)
		var pong struct{ Type, ID string }
		if err := json.NewDecoder(out).Decode(&pong); err != nil || pong.Type != "pong" || pong.ID != "owned" {
			t.Fatal("bridge did not respond before owner exit")
		}
		return // Deliberately leave the child running when this test process exits.
	}

	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	defer cancel()
	// Keep the write end open for the entire check: EOF cannot stop the child.
	in, writer, err := os.Pipe()
	if err != nil {
		t.Fatal(err)
	}
	defer in.Close()
	defer writer.Close()
	owner := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestBridgeExecutableOwnerExit$")
	owner.Env = append(os.Environ(), "NLINK_TEST_OWNER_HELPER=1")
	owner.Stdin = in
	out, err := owner.StdoutPipe()
	if err != nil {
		t.Fatal(err)
	}
	if err := owner.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() {
		if owner.ProcessState == nil {
			cancel()
			_ = owner.Wait()
		}
	}()
	var pid int
	if _, err := fmt.Fscan(out, &pid); err != nil || pid <= 0 {
		t.Fatal("missing supervised process ID")
	}
	child, err := os.FindProcess(pid)
	if err != nil {
		t.Fatal(err)
	}
	defer child.Kill()
	if _, err := fmt.Fprintln(writer, `{"cmd":"ping","id":"owned"}`); err != nil {
		t.Fatal(err)
	}
	if err := owner.Wait(); err != nil {
		t.Fatal(err)
	}
	exited := make(chan *os.ProcessState, 1)
	go func() {
		state, _ := child.Wait()
		exited <- state
	}()
	select {
	case state := <-exited:
		if state == nil || state.ExitCode() != 1 {
			t.Fatalf("unexpected owner exit result: %v", state)
		}
	case <-time.After(4 * time.Second):
		t.Fatal("child survived its owner despite the watchdog")
	}
}

func TestBridgeExecutableInvalidOwner(t *testing.T) {
	path := pinnedBridgePath(t)
	for _, id := range []string{"invalid", "0", "1"} {
		ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
		child := exec.CommandContext(ctx, path)
		child.Env = append(os.Environ(), "NLINK_BRIDGE_OWNER_PID="+id)
		out, err := child.CombinedOutput()
		cancel()
		if err == nil || child.ProcessState == nil || child.ProcessState.ExitCode() != 1 || len(out) != 0 {
			t.Fatal("invalid owner not rejected cleanly")
		}
	}
}
