//go:build windows

package engine

import (
	"os"
	"os/exec"
	"testing"
)

func TestProcessAliveTellsALiveProcessFromAnExitedOne(t *testing.T) {
	if !processAlive(os.Getpid()) {
		t.Fatal("the running test process reported dead")
	}
	cmd := exec.Command(os.Args[0], "-test.run=NoSuchTest")
	if err := cmd.Run(); err != nil {
		t.Fatal(err)
	}
	if processAlive(cmd.Process.Pid) {
		t.Fatal("an exited process reported alive")
	}
}
