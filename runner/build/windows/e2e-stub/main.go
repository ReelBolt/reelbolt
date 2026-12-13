// Command e2e-stub stands in for reelbolt-runner-desktop.exe in the Windows
// update end-to-end test: it publishes that it is idle, the way the desktop
// app does, and keeps running until it is stopped. It is built only by
// update-e2e-prepare.sh and is never part of a release package.
package main

import (
	"fmt"
	"os"
	"time"

	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

// Version is stamped at build time, so each release under test differs.
var Version = "dev"

func main() {
	if !update.ReleasesEnabled() {
		fmt.Fprintln(os.Stderr, "e2e-stub: built without a release download base")
		os.Exit(2)
	}
	if err := update.PublishActivity(false); err != nil {
		fmt.Fprintln(os.Stderr, "e2e-stub:", err)
		os.Exit(1)
	}
	fmt.Println("e2e-stub", Version, "idle")
	for {
		time.Sleep(time.Hour)
	}
}
