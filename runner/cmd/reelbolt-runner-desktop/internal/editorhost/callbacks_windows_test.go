//go:build windows

package editorhost

import (
	"testing"

	"golang.org/x/sys/windows"
)

func TestWindowProcRegistersAsCallback(t *testing.T) {
	if windows.NewCallback(windowProc) == 0 {
		t.Fatal("window procedure callback is null")
	}
}
