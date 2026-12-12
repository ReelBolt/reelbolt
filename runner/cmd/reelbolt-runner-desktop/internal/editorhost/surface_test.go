package editorhost

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

const testTarget = "http://127.0.0.1:4100/app/bootstrap?code=c&next=%2Fapp%2Feditor%2Flocal%2F"

type fakeSurface struct {
	calls     []string
	handlers  map[navKind]func(navEvent) navVerdict
	failStep  string
	navigated []string
}

func newFakeSurface(failStep string) *fakeSurface {
	return &fakeSurface{handlers: map[navKind]func(navEvent) navVerdict{}, failStep: failStep}
}

func (f *fakeSurface) step(name string) error {
	f.calls = append(f.calls, name)
	if f.failStep == name {
		return errors.New("refused by the fake")
	}
	return nil
}

func (f *fakeSurface) DisableSetting(s editorSetting) error { return f.step("setting " + string(s)) }

func (f *fakeSurface) Subscribe(k navKind, h func(navEvent) navVerdict) error {
	if err := f.step("handler " + k.String()); err != nil {
		return err
	}
	f.handlers[k] = h
	return nil
}

func (f *fakeSurface) Navigate(uri string) error {
	if err := f.step("navigate"); err != nil {
		return err
	}
	f.navigated = append(f.navigated, uri)
	return nil
}

func allSteps() []string {
	var steps []string
	for _, s := range editorSettings {
		steps = append(steps, "setting "+string(s))
	}
	for _, k := range navKinds {
		steps = append(steps, "handler "+k.String())
	}
	return append(steps, "navigate")
}

func TestLockdownAppliesEverythingThenNavigatesOnceFromTheHost(t *testing.T) {
	f := newFakeSurface("")
	if err := lockDownAndNavigate(f, testTarget); err != nil {
		t.Fatal(err)
	}
	want := allSteps()
	if strings.Join(f.calls, "|") != strings.Join(want, "|") {
		t.Fatalf("calls %v want %v", f.calls, want)
	}
	if len(f.navigated) != 1 || f.navigated[0] != testTarget {
		t.Fatalf("navigated %v", f.navigated)
	}
}

func TestLockdownFailsClosedAtEveryStep(t *testing.T) {
	for _, step := range allSteps() {
		f := newFakeSurface(step)
		err := lockDownAndNavigate(f, testTarget)
		var lock *editorLockdownError
		if !errors.As(err, &lock) || lock.Step != step {
			t.Fatalf("step %q: err %v", step, err)
		}
		if !strings.HasPrefix(err.Error(), "editor_window_lockdown_failed: "+step) {
			t.Fatalf("step %q: error does not name it: %v", step, err)
		}
		if step != "navigate" && len(f.navigated) != 0 {
			t.Fatalf("step %q: the page was requested after a failed step", step)
		}
		if f.calls[len(f.calls)-1] != step {
			t.Fatalf("step %q: work continued after the failure: %v", step, f.calls)
		}
	}
}

func TestLockdownRefusesAnAddressWithoutHostBeforeTouchingTheSurface(t *testing.T) {
	f := newFakeSurface("")
	if err := lockDownAndNavigate(f, "not a url"); err == nil {
		t.Fatal("accepted")
	}
	if len(f.calls) != 0 {
		t.Fatalf("surface touched: %v", f.calls)
	}
}

func TestEveryRequiredSettingAndEventKindIsCovered(t *testing.T) {
	have := map[editorSetting]bool{}
	for _, s := range editorSettings {
		have[s] = true
	}
	for _, s := range []editorSetting{settingHostObjects, settingWebMessages, settingDevTools, settingContextMenus, settingStatusBar, settingAutofill, settingAcceleratorKeys} {
		if !have[s] {
			t.Errorf("setting %q is not disabled", s)
		}
	}
	f := newFakeSurface("")
	if err := lockDownAndNavigate(f, testTarget); err != nil {
		t.Fatal(err)
	}
	for _, k := range []navKind{navTopLevel, navFrame, navNewWindow} {
		if f.handlers[k] == nil {
			t.Errorf("no handler for %s", k)
		}
	}
}

func TestNavigationAllowedIsAskedOnEveryEventKind(t *testing.T) {
	f := newFakeSurface("")
	if err := lockDownAndNavigate(f, testTarget); err != nil {
		t.Fatal(err)
	}
	const engine = "http://127.0.0.1:4100"
	cases := []struct {
		name   string
		kind   navKind
		uri    string
		uriErr error
		want   navVerdict
	}{
		{"top level same origin", navTopLevel, engine + "/app/editor/local/", nil, navVerdict{}},
		{"top level bootstrap", navTopLevel, testTarget, nil, navVerdict{}},
		{"top level other host", navTopLevel, "http://evil.test/", nil, navVerdict{Cancel: true}},
		{"top level canary port", navTopLevel, "http://127.0.0.1:4200/canary", nil, navVerdict{Cancel: true}},
		{"top level redirect to other origin", navTopLevel, "http://localhost:4100/", nil, navVerdict{Cancel: true}},
		{"top level other scheme", navTopLevel, "https://127.0.0.1:4100/", nil, navVerdict{Cancel: true}},
		{"top level with credentials", navTopLevel, "http://user@127.0.0.1:4100/", nil, navVerdict{Cancel: true}},
		{"top level data url", navTopLevel, "data:text/html,x", nil, navVerdict{Cancel: true}},
		{"top level unreadable address", navTopLevel, "", errors.New("no uri"), navVerdict{Cancel: true}},
		{"frame same origin", navFrame, engine + "/frame", nil, navVerdict{}},
		{"frame foreign", navFrame, "http://127.0.0.1:4200/frame", nil, navVerdict{Cancel: true}},
		{"frame unreadable address", navFrame, "", errors.New("no uri"), navVerdict{Cancel: true}},
		{"new window foreign", navNewWindow, "http://127.0.0.1:4200/", nil, navVerdict{Handled: true}},
		{"new window same origin", navNewWindow, engine + "/", nil, navVerdict{Handled: true}},
		{"new window unreadable address", navNewWindow, "", errors.New("no uri"), navVerdict{Handled: true}},
	}
	for _, c := range cases {
		got := f.handlers[c.kind](navEvent{Kind: c.kind, URI: c.uri, URIErr: c.uriErr})
		if got != c.want {
			t.Errorf("%s: got %+v want %+v", c.name, got, c.want)
		}
	}
}

func TestUserDataFolderIsPrivateToTheUserAndNotTemp(t *testing.T) {
	base := filepath.Join(string(filepath.Separator), "home", "u", ".cache")
	dir := editorWebViewDataDir(base)
	if dir != filepath.Join(base, "ReelBolt", "editor-webview2") {
		t.Fatalf("dir %q", dir)
	}
	if strings.HasPrefix(dir, os.TempDir()) {
		t.Fatalf("%q is under the shared temp dir", dir)
	}
}

func TestPolicyExplainsEveryVerdict(t *testing.T) {
	policy, err := newEditorPolicy(testTarget)
	if err != nil {
		t.Fatal(err)
	}
	cases := []struct {
		name   string
		event  navEvent
		cancel bool
		reason string
	}{
		{"redirect target of the started navigation", navEvent{Kind: navTopLevel, URI: "http://127.0.0.1:4100/app/editor/local/"}, false, "same_origin"},
		{"foreign redirect", navEvent{Kind: navTopLevel, URI: "http://127.0.0.1:4200/hit"}, true, "foreign_origin"},
		{"unreadable", navEvent{Kind: navFrame, URIErr: errors.New("no uri")}, true, "unreadable_uri"},
		{"new window", navEvent{Kind: navNewWindow}, false, "new_window_blocked"},
		{"permission prompt", navEvent{Kind: navPermission, URI: "http://127.0.0.1:4100/"}, true, "denied"},
		{"microphone for the engine origin", navEvent{Kind: navPermission, URI: "http://127.0.0.1:4100/app/editor/local/", Permission: permissionMicrophone}, false, "microphone_engine_origin"},
		{"microphone for another origin", navEvent{Kind: navPermission, URI: "http://127.0.0.1:4200/", Permission: permissionMicrophone}, true, "denied"},
		{"camera for the engine origin", navEvent{Kind: navPermission, URI: "http://127.0.0.1:4100/", Permission: 2}, true, "denied"},
		{"unreadable permission origin", navEvent{Kind: navPermission, URIErr: errors.New("no uri"), Permission: permissionMicrophone}, true, "denied"},
		{"download of an engine blob", navEvent{Kind: navDownload, URI: "blob:http://127.0.0.1:4100/x"}, false, "engine_origin_download"},
		{"download from the engine origin", navEvent{Kind: navDownload, URI: "http://127.0.0.1:4100/api/v1/files/1/content"}, false, "engine_origin_download"},
		{"download of a foreign blob", navEvent{Kind: navDownload, URI: "blob:http://127.0.0.1:4200/x"}, true, "denied"},
		{"download of a data url", navEvent{Kind: navDownload, URI: "data:text/plain,x"}, true, "denied"},
		{"download from a foreign origin", navEvent{Kind: navDownload, URI: "http://127.0.0.1:4200/x"}, true, "denied"},
		{"download with an unreadable address", navEvent{Kind: navDownload, URIErr: errors.New("no uri")}, true, "denied"},
	}
	for _, c := range cases {
		verdict, reason := policy.explain(c.event)
		if verdict.Cancel != c.cancel || reason != c.reason {
			t.Errorf("%s: got %+v %q", c.name, verdict, reason)
		}
	}
}
