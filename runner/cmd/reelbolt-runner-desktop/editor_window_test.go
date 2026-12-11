package main

import (
	"context"
	"log/slog"
	"strings"
	"testing"
)

func TestEditorWindowRegistersNoServices(t *testing.T) {
	opts := editorWindowAppOptions()
	if len(opts.Services) != 0 {
		t.Fatalf("the editor window process registers %d services", len(opts.Services))
	}
}

func TestReadLaunchURL(t *testing.T) {
	got, err := readLaunchURL(strings.NewReader("http://127.0.0.1:9/app/bootstrap?code=x\n"))
	if err != nil || got != "http://127.0.0.1:9/app/bootstrap?code=x" {
		t.Fatalf("%q %v", got, err)
	}
	for _, in := range []string{"", "http://evil.test/app/bootstrap\n", "garbage\n"} {
		if _, err := readLaunchURL(strings.NewReader(in)); err == nil {
			t.Errorf("%q accepted", in)
		}
	}
}

func TestEditorWindowLoggerWritesNothing(t *testing.T) {
	opts := editorWindowAppOptions()
	if opts.Logger == nil {
		t.Fatal("no logger set; Wails would log to stderr")
	}
	if opts.Logger.Enabled(context.Background(), slog.LevelError) {
		t.Fatal("the window logger is enabled")
	}
}
