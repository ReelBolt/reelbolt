package editorhost

import (
	"fmt"
	"io"
	"net/url"
	"strings"
	"sync"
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
	line := "editor-window stage=" + stage + " " + detail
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
