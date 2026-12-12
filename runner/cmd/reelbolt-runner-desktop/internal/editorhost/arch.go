package editorhost

import "fmt"

const CodeWindowsArm64Unsupported = "WINDOWS_ARM64_UNSUPPORTED"

func archRefusal(goos, goarch string) error {
	if goos == "windows" && goarch == "arm64" {
		return fmt.Errorf("%s: the editor window is not supported on Windows arm64", CodeWindowsArm64Unsupported)
	}
	return nil
}
