// Command nkn-bridge is the standalone regular NKN protocol-v2 child.
package main

import (
	"io"
	"log"
	"os"
	"runtime"
	"strconv"
	"time"

	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/sdk"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

const sdkName = "nkn-sdk-go@v1.4.8+nlink"

func main() {
	// SDK logs can contain raw RPC responses. Only the protocol owns stdout
	// and only the bridge's bounded, sanitized diagnostics belong on stderr.
	log.SetOutput(io.Discard)
	if owner := os.Getenv("NLINK_BRIDGE_OWNER_PID"); runtime.GOOS == "windows" && owner != "" {
		pid, err := strconv.Atoi(owner)
		if err != nil || pid <= 0 || pid != os.Getppid() {
			os.Exit(1)
		}
		// Hold a process handle, not a repeatedly sampled PID. The owner can
		// disappear even when another handle keeps our stdin open.
		parent, err := os.FindProcess(pid)
		if err != nil {
			os.Exit(1)
		}
		go func() {
			_, _ = parent.Wait()
			os.Exit(1)
		}()
	}
	if err := stdio.RunSDK(os.Stdin, os.Stdout, os.Stderr, sdkName, sdk.Bind); err != nil {
		done := make(chan struct{})
		go func() {
			io.WriteString(os.Stderr, "Bridge stream failed.\n")
			close(done)
		}()
		select {
		case <-done:
		case <-time.After(stdio.DiagnosticWriteTimeout):
		}
		os.Exit(1)
	}
}
