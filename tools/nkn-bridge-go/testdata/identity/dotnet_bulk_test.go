package identity

import (
	"bufio"
	"os"
	"testing"
	"testing/synctest"
)

// The .NET service supplies the original chunks and the actual repair.
// Only the third outbound envelope hits the selected saturated queue.
func TestSDKDotNetBulkRecovery(t *testing.T) {
	queue := os.Getenv("NLINK_FIXTURE_BULK_LOSS")
	if queue == "" {
		t.Skip("requires the .NET file sender")
	}
	synctest.Test(t, func(t *testing.T) {
		tx, rx := sdkPair(t, 2)
		input := bufio.NewReader(os.Stdin)
		relay := newDotNetRelay(t, input, queue, tx, rx)
		for index := range 5 {
			relay(tx, rx, index == 2)
		}
		// A redundant control copy can precede the required bulk repair.
		// Peek only to select the SDK lane; readSDKSend validates the full frame.
		header, err := input.Peek(4)
		if err != nil {
			t.Fatal(err)
		}
		if header[3] == 0 {
			controlTx, controlRx := sdkPair(t, 0)
			relay(controlTx, controlRx, false)
		}
		relay(tx, rx, false)
	})
}
