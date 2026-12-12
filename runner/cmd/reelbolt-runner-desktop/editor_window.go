package main

import (
	"bufio"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"os"
	"runtime"

	"github.com/wailsapp/wails/v3/pkg/application"
	"github.com/wailsapp/wails/v3/pkg/events"

	"github.com/ReelBolt/reelbolt/runner/internal/ui"
)

const editorWindowFlag = "editor-window"

func editorWindowAppOptions() application.Options {
	return application.Options{
		Logger:      silentLogger(),
		LogLevel:    slog.LevelError + 1,
		Name:        "ReelBolt Editor",
		Description: "The ReelBolt editor window.",
		Assets: application.AssetOptions{Handler: http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
			http.NotFound(w, nil)
		})},
	}
}

func silentLogger() *slog.Logger {
	return slog.New(slog.NewTextHandler(io.Discard, &slog.HandlerOptions{Level: slog.Level(1 << 10)}))
}

func guardNavigation(w *application.WebviewWindow, guard *ui.NavGuard) {
	w.OnWindowEvent(events.Linux.WindowLoadStarted, func(*application.WindowEvent) {
		if guard.OnLoadStarted() == ui.GuardGoHome {
			w.SetURL(guard.HomeURL())
		}
	})
}

func readLaunchURL(r io.Reader) (string, error) {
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

func runEditorWindow() int {
	if err := ui.EditorWindowRefusal(runtime.GOOS); err != nil {
		fmt.Fprintf(os.Stderr, "reelbolt-runner-desktop: %s\n", ui.ErrorCode(err))
		return 2
	}
	target, err := readLaunchURL(os.Stdin)
	if err != nil {
		fmt.Fprintf(os.Stderr, "reelbolt-runner-desktop: %v\n", err)
		return 2
	}
	app := application.New(editorWindowAppOptions())
	w := app.Window.NewWithOptions(application.WebviewWindowOptions{
		Name:      "editor",
		Title:     "ReelBolt Editor",
		Width:     1440,
		Height:    900,
		MinWidth:  900,
		MinHeight: 600,
		URL:       target,
	})
	if guard, ok := ui.NewNavGuard(target); ok {
		guardNavigation(w, guard)
	}
	w.Show()
	if err := app.Run(); err != nil {
		fmt.Fprintf(os.Stderr, "reelbolt-runner-desktop: %v\n", err)
		return 1
	}
	return 0
}
