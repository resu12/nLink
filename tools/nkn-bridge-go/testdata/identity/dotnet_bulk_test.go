package identity

import (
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
		relay := newDotNetRelay(t, queue, tx, rx)
		for index := range 5 {
			relay(tx, rx, index == 2)
		}
		relay(tx, rx, false)
	})
}
