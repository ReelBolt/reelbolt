package editorhost

import (
	"bytes"
	"strings"
	"syscall"
	"testing"
)

func TestOriginOfDropsPathQueryAndCode(t *testing.T) {
	cases := map[string]string{
		"http://127.0.0.1:4100/app/bootstrap?code=secret&next=%2F": "http://127.0.0.1:4100",
		"data:text/html,x": "data:",
		"::bad":            "unparsable",
	}
	for in, want := range cases {
		if got := originOf(in); got != want {
			t.Errorf("originOf(%q) = %q want %q", in, got, want)
		}
	}
}

func TestStageLogIsBoundedAndSingleLine(t *testing.T) {
	var out bytes.Buffer
	l := newStageLog(&out)
	l.Stage("one", "first\nsecond %s", strings.Repeat("x", 1000))
	for i := 0; i < stageLogMaxLines+50; i++ {
		l.Stage("spam", "n=%d", i)
	}
	lines := strings.Split(strings.TrimSpace(out.String()), "\n")
	if len(lines) != stageLogMaxLines+1 {
		t.Fatalf("got %d lines", len(lines))
	}
	if len(lines[0]) > stageLogMaxLine+3 || !strings.HasPrefix(lines[0], "editor-window at=") || !strings.Contains(lines[0], " stage=one first second") {
		t.Fatalf("first line %q", lines[0])
	}
	if !strings.Contains(lines[len(lines)-1], "truncated") {
		t.Fatalf("last line %q", lines[len(lines)-1])
	}
}

func TestHexResultAndUriShapeDescribeAFailedCall(t *testing.T) {
	if got := hexResult(syscall.Errno(0x80070057)); got != "0x80070057" {
		t.Fatalf("hexResult = %s", got)
	}
	if got := hexResult(nil); got != "0x00000000" {
		t.Fatalf("hexResult(nil) = %s", got)
	}
	if got := uriShape("http://a"); got != "utf16_len=8 first=0x0068 last=0x0061" {
		t.Fatalf("uriShape = %s", got)
	}
	if got := uriShape(""); got != "utf16_len=0" {
		t.Fatalf("uriShape empty = %s", got)
	}
}
