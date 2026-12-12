package editorhost

import (
	"errors"
	"fmt"
	"net/url"
	"path/filepath"

	"github.com/ReelBolt/reelbolt/runner/internal/ui"
)

type navKind int

const (
	navTopLevel navKind = iota
	navFrame
	navNewWindow
	navResource
	navPermission
	navDownload
)

func (k navKind) String() string {
	switch k {
	case navTopLevel:
		return "navigation_starting"
	case navFrame:
		return "frame_navigation_starting"
	case navNewWindow:
		return "new_window_requested"
	case navResource:
		return "web_resource_requested"
	case navPermission:
		return "permission_requested"
	case navDownload:
		return "download_starting"
	}
	return "unknown"
}

var navKinds = []navKind{navTopLevel, navFrame, navNewWindow, navResource, navPermission, navDownload}

var errBadOrigin = errors.New("editor_window_bad_url")

type navEvent struct {
	Kind       navKind
	URI        string
	URIErr     error
	Permission uint32
}

const permissionMicrophone = 1

type navVerdict struct {
	Cancel  bool
	Handled bool
}

type editorSetting string

const (
	settingHostObjects     editorSetting = "host_objects"
	settingWebMessages     editorSetting = "web_messages"
	settingDevTools        editorSetting = "dev_tools"
	settingContextMenus    editorSetting = "context_menus"
	settingStatusBar       editorSetting = "status_bar"
	settingAutofill        editorSetting = "autofill"
	settingPasswordSave    editorSetting = "password_autosave"
	settingAcceleratorKeys editorSetting = "accelerator_keys"
)

var editorSettings = []editorSetting{
	settingHostObjects,
	settingWebMessages,
	settingDevTools,
	settingContextMenus,
	settingStatusBar,
	settingAutofill,
	settingPasswordSave,
	settingAcceleratorKeys,
}

type editorSurface interface {
	DisableSetting(editorSetting) error
	Subscribe(kind navKind, handler func(navEvent) navVerdict) error
	Navigate(uri string) error
}

type editorPolicy struct{ origin string }

func newEditorPolicy(target string) (editorPolicy, error) {
	u, err := url.Parse(target)
	if err != nil || u.Scheme == "" || u.Host == "" {
		return editorPolicy{}, fmt.Errorf("editor_window_bad_url")
	}
	return editorPolicy{origin: u.Scheme + "://" + u.Host}, nil
}

func (p editorPolicy) decide(ev navEvent) navVerdict {
	verdict, _ := p.explain(ev)
	return verdict
}

func (p editorPolicy) explain(ev navEvent) (navVerdict, string) {
	if ev.Kind == navNewWindow {
		return navVerdict{Handled: true}, "new_window_blocked"
	}
	if ev.Kind == navPermission {
		if ev.URIErr == nil && ev.Permission == permissionMicrophone && ui.NavigationAllowed(p.origin, ev.URI) {
			return navVerdict{}, "microphone_engine_origin"
		}
		return navVerdict{Cancel: true}, "denied"
	}
	if ev.Kind == navDownload {
		if ev.URIErr == nil && downloadAllowed(p.origin, ev.URI) {
			return navVerdict{}, "engine_origin_download"
		}
		return navVerdict{Cancel: true}, "denied"
	}
	if ev.URIErr != nil {
		return navVerdict{Cancel: true}, "unreadable_uri"
	}
	if ev.Kind == navResource {
		if resourceAllowed(p.origin, ev.URI) {
			return navVerdict{}, "same_origin"
		}
		return navVerdict{Cancel: true}, "foreign_origin"
	}
	if !ui.NavigationAllowed(p.origin, ev.URI) {
		return navVerdict{Cancel: true}, "foreign_origin"
	}
	return navVerdict{}, "same_origin"
}

type editorLockdownError struct {
	Step string
	Err  error
}

func (e *editorLockdownError) Error() string {
	return "editor_window_lockdown_failed: " + e.Step + ": " + e.Err.Error()
}

func (e *editorLockdownError) Unwrap() error { return e.Err }

func lockDownAndNavigate(s editorSurface, target string) error {
	policy, err := newEditorPolicy(target)
	if err != nil {
		return err
	}
	for _, setting := range editorSettings {
		if err := s.DisableSetting(setting); err != nil {
			return &editorLockdownError{Step: "setting " + string(setting), Err: err}
		}
	}
	for _, kind := range navKinds {
		if err := s.Subscribe(kind, policy.decide); err != nil {
			return &editorLockdownError{Step: "handler " + kind.String(), Err: err}
		}
	}
	if err := s.Navigate(target); err != nil {
		return &editorLockdownError{Step: "navigate", Err: err}
	}
	return nil
}

func editorWebViewDataDir(cacheBase string) string {
	return filepath.Join(cacheBase, "ReelBolt", "editor-webview2")
}
