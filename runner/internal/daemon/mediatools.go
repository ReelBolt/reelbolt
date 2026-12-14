package daemon

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
	goruntime "runtime"
)

// The codes a packaged install is refused with when a media tool it ships is gone.
const (
	CodePackagedFFmpegMissing  = "PACKAGED_FFMPEG_MISSING"
	CodePackagedFFprobeMissing = "PACKAGED_FFPROBE_MISSING"
)

// ErrPackagedMediaToolMissing matches both refusals.
var ErrPackagedMediaToolMissing = errors.New("this install ships its own media tools, but one is missing; reinstall the app")

// MediaTools names the ffmpeg and ffprobe programs host work runs.
type MediaTools struct {
	FFmpeg  string
	FFprobe string
}

// resolveMediaTools picks the programs for the runner at executable. An install
// that carries the media tools notice or either tool beside the runner is a
// packaged one and only ever uses the programs beside it; any other looks them
// up on the PATH.
func resolveMediaTools(executable, goos string) (MediaTools, error) {
	suffix := ""
	if goos == "windows" {
		suffix = ".exe"
	}
	if resolved, err := filepath.EvalSymlinks(executable); err == nil {
		executable = resolved
	}
	dir := filepath.Dir(executable)
	beside := func(name string) (string, bool) {
		path := filepath.Join(dir, name)
		st, err := os.Stat(path)
		return path, err == nil && st.Mode().IsRegular()
	}
	ffmpeg, hasFFmpeg := beside(DefaultFfmpegPath + suffix)
	ffprobe, hasFFprobe := beside(DefaultFFprobePath + suffix)
	_, hasNotices := beside("THIRD_PARTY_NOTICES.md")
	switch {
	case !hasNotices && !hasFFmpeg && !hasFFprobe:
		return MediaTools{FFmpeg: DefaultFfmpegPath, FFprobe: DefaultFFprobePath}, nil
	case !hasFFmpeg:
		return MediaTools{}, fmt.Errorf("%s: %w (%s)", CodePackagedFFmpegMissing, ErrPackagedMediaToolMissing, ffmpeg)
	case !hasFFprobe:
		return MediaTools{}, fmt.Errorf("%s: %w (%s)", CodePackagedFFprobeMissing, ErrPackagedMediaToolMissing, ffprobe)
	}
	return MediaTools{FFmpeg: ffmpeg, FFprobe: ffprobe}, nil
}

func (p *SystemProber) mediaTools(requested string) (MediaTools, error) {
	if requested != "" {
		return MediaTools{FFmpeg: requested, FFprobe: DefaultFFprobePath}, nil
	}
	executable := p.Executable
	if executable == "" {
		var err error
		if executable, err = os.Executable(); err != nil {
			return MediaTools{}, fmt.Errorf("daemon: locate the runner program: %w", err)
		}
	}
	return resolveMediaTools(executable, goruntime.GOOS)
}
