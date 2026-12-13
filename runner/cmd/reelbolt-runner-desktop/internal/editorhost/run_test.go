package editorhost

import (
	"bytes"
	"errors"
	"strings"
	"testing"
)

type recordedRun struct {
	native    []string
	portable  []string
	nativeErr error
}

func (r *recordedRun) deps(goos string, host bool) Deps {
	return Deps{
		GOOS:        goos,
		WindowsHost: host,
		Native:      func(t string) error { r.native = append(r.native, t); return r.nativeErr },
		Portable:    func(t string) error { r.portable = append(r.portable, t); return nil },
	}
}

func TestReadLaunchURL(t *testing.T) {
	got, err := ReadLaunchURL(strings.NewReader("http://127.0.0.1:9/app/bootstrap?code=x\r\n"))
	if err != nil || got != "http://127.0.0.1:9/app/bootstrap?code=x" {
		t.Fatalf("%q %v", got, err)
	}
	for _, in := range []string{"", "http://evil.test/app/bootstrap\n", "garbage\n", "http://127.0.0.1:9/other\n"} {
		if _, err := ReadLaunchURL(strings.NewReader(in)); err == nil {
			t.Errorf("%q accepted", in)
		}
	}
}

func TestWindowsRunsTheNativeHostWithTheAddressFromStandardInput(t *testing.T) {
	var rec recordedRun
	var errOut bytes.Buffer
	code := Run(strings.NewReader(testTarget+"\n"), &errOut, rec.deps("windows", true))
	if code != 0 || len(rec.native) != 1 || rec.native[0] != testTarget || len(rec.portable) != 0 {
		t.Fatalf("code %d native %v portable %v err %q", code, rec.native, rec.portable, errOut.String())
	}
}

func TestWindowsWithoutAHostRefusesWithItsNamedCodeAndReadsNothing(t *testing.T) {
	var rec recordedRun
	var errOut bytes.Buffer
	code := Run(strings.NewReader(testTarget+"\n"), &errOut, rec.deps("windows", false))
	if code != 2 || !strings.Contains(errOut.String(), "editor_window_unsupported") {
		t.Fatalf("code %d err %q", code, errOut.String())
	}
	if len(rec.native)+len(rec.portable) != 0 {
		t.Fatal("a window was started")
	}
}

func TestLinuxAndDarwinStayOnThePortableWindow(t *testing.T) {
	for _, goos := range []string{"linux", "darwin"} {
		var rec recordedRun
		var errOut bytes.Buffer
		code := Run(strings.NewReader(testTarget+"\n"), &errOut, rec.deps(goos, false))
		if code != 0 || len(rec.portable) != 1 || len(rec.native) != 0 {
			t.Fatalf("%s: code %d native %v portable %v", goos, code, rec.native, rec.portable)
		}
	}
}

func TestABadAddressStartsNoWindow(t *testing.T) {
	for _, goos := range []string{"windows", "linux"} {
		var rec recordedRun
		var errOut bytes.Buffer
		code := Run(strings.NewReader("http://evil.test/app/bootstrap\n"), &errOut, rec.deps(goos, true))
		if code != 2 || !strings.Contains(errOut.String(), "editor_window_bad_url") || len(rec.native)+len(rec.portable) != 0 {
			t.Fatalf("%s: code %d err %q", goos, code, errOut.String())
		}
	}
}

func TestAHostFailureExitsNonZeroWithItsNamedError(t *testing.T) {
	rec := recordedRun{nativeErr: &editorLockdownError{Step: "handler new_window_requested", Err: errors.New("no")}}
	var errOut bytes.Buffer
	code := Run(strings.NewReader(testTarget+"\n"), &errOut, rec.deps("windows", true))
	if code != 1 || !strings.Contains(errOut.String(), "editor_window_lockdown_failed: handler new_window_requested") {
		t.Fatalf("code %d err %q", code, errOut.String())
	}
}
