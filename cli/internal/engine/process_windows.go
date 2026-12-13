//go:build windows

package engine

import (
	"os"
	"os/exec"
	"strconv"
	"syscall"
	"time"
)

const (
	createNoWindow        = 0x08000000
	createNewProcessGroup = 0x00000200
)

const (
	processQueryLimitedInformation = 0x1000
	stillActive                    = 259
	ctrlBreakEvent                 = 1
	attachParentProcess            = ^uint32(0)
	gracePeriod                    = 3 * time.Second
	gracePoll                      = 50 * time.Millisecond
)

var (
	kernel32              = syscall.NewLazyDLL("kernel32.dll")
	procFreeConsole       = kernel32.NewProc("FreeConsole")
	procAttachConsole     = kernel32.NewProc("AttachConsole")
	procSetConsoleCtrl    = kernel32.NewProc("SetConsoleCtrlHandler")
	procGenerateCtrlEvent = kernel32.NewProc("GenerateConsoleCtrlEvent")
)

const noFollow = 0

func ownedByCurrentUser(os.FileInfo) bool { return true }

func processAlive(pid int) bool {
	handle, err := syscall.OpenProcess(processQueryLimitedInformation, false, uint32(pid))
	if err != nil {
		return false
	}
	defer syscall.CloseHandle(handle)
	var code uint32
	if err := syscall.GetExitCodeProcess(handle, &code); err != nil {
		return false
	}
	return code == stillActive
}

func sendCtrlBreak(pid int) bool {
	procFreeConsole.Call()
	defer procAttachConsole.Call(uintptr(attachParentProcess))
	if attached, _, _ := procAttachConsole.Call(uintptr(pid)); attached == 0 {
		return false
	}
	defer procFreeConsole.Call()
	procSetConsoleCtrl.Call(0, 1)
	defer procSetConsoleCtrl.Call(0, 0)
	sent, _, _ := procGenerateCtrlEvent.Call(ctrlBreakEvent, uintptr(pid))
	if sent == 0 {
		return false
	}
	for waited := time.Duration(0); waited < gracePeriod; waited += gracePoll {
		if !processAlive(pid) {
			return true
		}
		time.Sleep(gracePoll)
	}
	return !processAlive(pid)
}

func terminate(pid int) error {
	if sendCtrlBreak(pid) {
		return nil
	}
	if !processAlive(pid) {
		return nil
	}
	return exec.Command("taskkill", "/T", "/F", "/PID", strconv.Itoa(pid)).Run()
}

func detach(cmd *exec.Cmd) {
	cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: createNoWindow | createNewProcessGroup}
}
