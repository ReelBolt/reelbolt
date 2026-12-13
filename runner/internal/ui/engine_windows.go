//go:build windows

package ui

import (
	"os"

	"golang.org/x/sys/windows"
)

func pidAlive(pid int) bool {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(pid))
	if err != nil {
		return false
	}
	defer windows.CloseHandle(h)
	var code uint32
	if windows.GetExitCodeProcess(h, &code) != nil {
		return false
	}
	return code == 259
}

func interrupt(p *os.Process) { _ = p.Kill() }

func readTrustedHandshake(string) ([]byte, bool) { return nil, false }

func pidRunsBinary(int, string) bool { return false }
