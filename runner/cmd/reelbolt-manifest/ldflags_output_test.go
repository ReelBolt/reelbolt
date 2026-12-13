package main

import (
	"bytes"
	"regexp"
	"strings"
	"testing"
)

func TestLdflagsStdoutIsOnlyWorkflowOutputLines(t *testing.T) {
	_, _, stamp := genKey(t, t.TempDir())
	outputLine := regexp.MustCompile(`^[A-Za-z_][A-Za-z0-9_-]*=.*$`)
	cases := map[string][]string{
		"no release key": {"ldflags", "-version", "1.4.2", "-no-release-key"},
		"release key":    {"ldflags", "-version", "1.4.2", "-release", "-current-key", stamp},
	}
	for name, args := range cases {
		t.Run(name, func(t *testing.T) {
			// Given the streams are captured apart
			var stdout, stderr bytes.Buffer
			// When the build line is printed
			if err := run(args, &stdout, &stderr); err != nil {
				t.Fatalf("%v: %v\n%s", args, err, stderr.String())
			}
			// Then every stdout line can be appended to GITHUB_OUTPUT
			for _, line := range strings.Split(strings.TrimRight(stdout.String(), "\n"), "\n") {
				if !outputLine.MatchString(line) {
					t.Errorf("stdout line is not key=value: %q", line)
				}
			}
			warned := strings.Contains(stderr.String(), "must not be published")
			if wantWarning := name == "no release key"; warned != wantWarning {
				t.Errorf("warning on stderr = %v, want %v: %q", warned, wantWarning, stderr.String())
			}
		})
	}
}
