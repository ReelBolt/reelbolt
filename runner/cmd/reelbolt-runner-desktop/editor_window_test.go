package main

import (
	"context"
	"log/slog"
	"testing"
)

func TestEditorWindowRegistersNoServices(t *testing.T) {
	opts := editorWindowAppOptions()
	if len(opts.Services) != 0 {
		t.Fatalf("the editor window process registers %d services", len(opts.Services))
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
