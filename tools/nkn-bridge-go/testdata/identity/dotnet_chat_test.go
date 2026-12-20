package identity

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"io"
	"os"
	"testing"
	"testing/synctest"
)

// Driven only by GoSdkChatRetryTests. One process and SDK pair per session.
func TestSDKDotNetChatRetry(t *testing.T) {
	var loss drainPattern
	switch os.Getenv("NLINK_FIXTURE_CHAT_LOSS") {
	case "":
		t.Skip("requires the .NET chat sender")
	case "multiclient":
		loss = retryMulti
	case "drain":
		loss = retryDrain
	default:
		t.Fatal("unknown chat loss boundary")
	}
	synctest.Test(t, func(t *testing.T) { checkControlRetry(t, loss, true) })
}

// The parent supplies protocol-v2 binary control frames, not a script of
// expected envelopes. Only the fixed synthetic receiver is valid here.
func readChatSend(t *testing.T, dst string) []byte {
	t.Helper()
	var header [16]byte
	if _, err := io.ReadFull(os.Stdin, header[:]); err != nil {
		t.Fatal(err)
	}
	size := binary.LittleEndian.Uint32(header[10:])
	if size == 0 || size > 65536 || int(binary.LittleEndian.Uint16(header[6:])) != len(dst) {
		t.Fatal("invalid chat frame lengths")
	}
	frame := make([]byte, len(header)+len(dst)+int(size))
	copy(frame, header[:])
	if _, err := io.ReadFull(os.Stdin, frame[len(header):]); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(frame, controlSendFrame(dst, frame[len(header)+len(dst):])) {
		t.Fatal("expected a direct binary control send to the SDK receiver")
	}
	return frame
}

// Frame is the actual receiver stdout record, absent after proven loss.
type chatResult struct {
	SDKID []byte
	Frame []byte
}

func writeChatResult(t *testing.T, result any) {
	t.Helper()
	if err := json.NewEncoder(os.Stdout).Encode(result); err != nil {
		t.Fatal(err)
	}
}
