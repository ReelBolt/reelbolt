//go:build !windows

package editorhost

import "errors"

func HostAvailable() bool { return false }

func RunNative(string) error {
	return errors.New("editor_window_unsupported")
}
