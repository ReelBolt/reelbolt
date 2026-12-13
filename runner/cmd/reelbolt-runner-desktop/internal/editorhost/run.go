package editorhost

import (
	"bufio"
	"fmt"
	"io"

	"github.com/ReelBolt/reelbolt/runner/internal/ui"
)

type Deps struct {
	GOOS        string
	GOARCH      string
	WindowsHost bool
	Native      func(target string) error
	Portable    func(target string) error
}

func ReadLaunchURL(r io.Reader) (string, error) {
	line, err := bufio.NewReaderSize(r, 4096).ReadString('\n')
	if err != nil && line == "" {
		return "", fmt.Errorf("editor_window_no_url")
	}
	for len(line) > 0 && (line[len(line)-1] == '\n' || line[len(line)-1] == '\r') {
		line = line[:len(line)-1]
	}
	if !ui.ValidEditorLaunchURL(line) {
		return "", fmt.Errorf("editor_window_bad_url")
	}
	return line, nil
}

func Run(in io.Reader, errOut io.Writer, d Deps) int {
	if err := ui.EditorWindowRefusal(d.GOOS, d.WindowsHost); err != nil {
		fmt.Fprintf(errOut, "reelbolt-runner-desktop: %s\n", ui.ErrorCode(err))
		return 2
	}
	if err := archRefusal(d.GOOS, d.GOARCH); err != nil {
		fmt.Fprintf(errOut, "reelbolt-runner-desktop: %v\n", err)
		return 2
	}
	target, err := ReadLaunchURL(in)
	if err != nil {
		fmt.Fprintf(errOut, "reelbolt-runner-desktop: %v\n", err)
		return 2
	}
	run := d.Portable
	if d.GOOS == "windows" {
		run = d.Native
	}
	if err := run(target); err != nil {
		fmt.Fprintf(errOut, "reelbolt-runner-desktop: %v\n", err)
		return 1
	}
	return 0
}
