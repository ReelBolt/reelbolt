package main

import (
	"io"
	"log/slog"
	"net/http"
	"os"
	"runtime"

	"github.com/wailsapp/wails/v3/pkg/application"
	"github.com/wailsapp/wails/v3/pkg/events"

	"github.com/ReelBolt/reelbolt/runner/cmd/reelbolt-runner-desktop/internal/editorhost"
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

func runEditorWindow() int {
	return editorhost.Run(os.Stdin, os.Stderr, editorhost.Deps{
		GOOS:        runtime.GOOS,
		GOARCH:      runtime.GOARCH,
		WindowsHost: editorhost.HostAvailable(),
		Native:      editorhost.RunNative,
		Portable:    runPortableEditorWindow,
	})
}

func runPortableEditorWindow(target string) error {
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
	return app.Run()
}
