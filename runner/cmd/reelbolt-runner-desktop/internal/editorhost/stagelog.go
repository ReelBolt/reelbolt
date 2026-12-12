package editorhost

import (
	"errors"
	"fmt"
	"io"
	"net/url"
	"strings"
	"sync"
	"syscall"
	"time"
	"unicode/utf16"
)

const (
	stageLogMaxLines = 400
	stageLogMaxLine  = 400
)

type stageLog struct {
	mu      sync.Mutex
	out     io.Writer
	lines   int
	dropped bool
}

func newStageLog(out io.Writer) *stageLog { return &stageLog{out: out} }

func (l *stageLog) Stage(stage, format string, args ...any) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.lines >= stageLogMaxLines {
		if !l.dropped {
			l.dropped = true
			fmt.Fprintf(l.out, "editor-window stage=log detail=\"truncated after %d lines\"\n", stageLogMaxLines)
		}
		return
	}
	l.lines++
	detail := oneLine(fmt.Sprintf(format, args...))
	line := fmt.Sprintf("editor-window at=%d stage=%s %s", time.Now().UnixMilli(), stage, detail)
	if len(line) > stageLogMaxLine {
		line = line[:stageLogMaxLine] + "..."
	}
	fmt.Fprintln(l.out, line)
}

func oneLine(s string) string {
	return strings.NewReplacer("\r", " ", "\n", " ").Replace(s)
}

func originOf(uri string) string {
	u, err := url.Parse(uri)
	if err != nil || u.Scheme == "" {
		return "unparsable"
	}
	if u.Host == "" {
		return u.Scheme + ":"
	}
	return u.Scheme + "://" + u.Host
}

func truncateText(s string, limit int) string {
	s = oneLine(s)
	if len(s) > limit {
		return s[:limit] + "..."
	}
	return s
}

func hexResult(err error) string {
	if err == nil {
		return "0x00000000"
	}
	var errno syscall.Errno
	if errors.As(err, &errno) {
		return fmt.Sprintf("0x%08x", uint32(errno))
	}
	return "none"
}

func uriShape(uri string) string {
	units := utf16.Encode([]rune(uri))
	if len(units) == 0 {
		return "utf16_len=0"
	}
	return fmt.Sprintf("utf16_len=%d first=0x%04x last=0x%04x", len(units), units[0], units[len(units)-1])
}
