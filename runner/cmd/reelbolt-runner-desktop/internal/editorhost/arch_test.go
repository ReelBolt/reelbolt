package editorhost

import (
	"bytes"
	"strings"
	"testing"
)

func TestWindowsArm64IsRefusedWithANamedCode(t *testing.T) {
	r := &recordedRun{}
	d := r.deps("windows", true)
	d.GOARCH = "arm64"
	var out bytes.Buffer
	code := Run(strings.NewReader(testTarget+"\n"), &out, d)
	if code != 2 || !strings.Contains(out.String(), CodeWindowsArm64Unsupported) {
		t.Fatalf("code %d output %q", code, out.String())
	}
	if len(r.native) != 0 || len(r.portable) != 0 {
		t.Fatalf("a window was started: native %v portable %v", r.native, r.portable)
	}
}

func TestArchRefusalOnlyFiresOnWindowsArm64(t *testing.T) {
	cases := []struct {
		goos, goarch string
		refused      bool
	}{
		{"windows", "arm64", true},
		{"windows", "amd64", false},
		{"linux", "arm64", false},
		{"darwin", "arm64", false},
	}
	for _, c := range cases {
		if got := archRefusal(c.goos, c.goarch) != nil; got != c.refused {
			t.Errorf("%s/%s refused=%v want %v", c.goos, c.goarch, got, c.refused)
		}
	}
}
