package cmd

import (
	"encoding/json"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func TestTargetCommandsRoundTrip(t *testing.T) {
	dir := t.TempDir()
	env := map[string]string{"XDG_CONFIG_HOME": dir, "HOME": dir}
	steps := [][]string{
		{"target", "add", "cloud", "--kind", "hosted", "--server", "https://cloud.example"},
		{"target", "add", "laptop", "--kind", "local", "--root", "~/ReelBolt"},
		{"target", "use", "laptop"},
	}
	for _, args := range steps {
		if got := run(env, args...); got.code != exitcode.OK {
			t.Fatalf("%v: %d %s", args, got.code, got.stderr)
		}
	}
	listed := run(env, "target", "list")
	if listed.code != exitcode.OK || !strings.Contains(listed.stdout, "* laptop\tlocal\t~/ReelBolt") || !strings.Contains(listed.stdout, "  cloud\thosted\thttps://cloud.example") {
		t.Fatalf("list %d %q", listed.code, listed.stdout)
	}
	jsonList := run(env, "--json", "target", "list")
	var envelope struct {
		Result []struct {
			Name    string `json:"name"`
			Default bool   `json:"default"`
		} `json:"result"`
	}
	if err := json.Unmarshal([]byte(jsonList.stdout), &envelope); err != nil || len(envelope.Result) != 2 || envelope.Result[0].Name != "cloud" || !envelope.Result[1].Default {
		t.Fatalf("json %q %v", jsonList.stdout, err)
	}
	if runtime.GOOS != "windows" {
		info, err := os.Stat(filepath.Join(dir, "reelbolt", "config.toml"))
		if err != nil || info.Mode().Perm() != 0o600 {
			t.Fatalf("mode %v %v", info, err)
		}
	}
	if got := run(env, "target", "add", "cloud", "--kind", "hosted", "--server", "https://x.example"); got.code != exitcode.Usage || !strings.Contains(got.stderr, "target_exists") {
		t.Fatalf("duplicate %d %s", got.code, got.stderr)
	}
	if got := run(env, "target", "use", "ghost"); got.code != exitcode.Usage || !strings.Contains(got.stderr, "target_unknown") {
		t.Fatalf("use unknown %d %s", got.code, got.stderr)
	}
	if got := run(env, "target", "remove", "ghost"); got.code != exitcode.Usage || !strings.Contains(got.stderr, "target_unknown") {
		t.Fatalf("remove unknown %d %s", got.code, got.stderr)
	}
	if got := run(env, "target", "remove", "laptop"); got.code != exitcode.OK {
		t.Fatalf("remove %d %s", got.code, got.stderr)
	}
	data, _ := os.ReadFile(filepath.Join(dir, "reelbolt", "config.toml"))
	if strings.Contains(string(data), "default") || strings.Contains(string(data), "laptop") {
		t.Fatalf("config after remove %q", data)
	}
}

func TestTargetAddRejectsBadInput(t *testing.T) {
	env := map[string]string{"XDG_CONFIG_HOME": t.TempDir()}
	cases := [][]string{
		{"target", "add", "../evil", "--kind", "local", "--root", "/x"},
		{"target", "add", "a", "--kind", "hosted", "--server", "http://example.com"},
		{"target", "add", "a", "--kind", "local"},
		{"target", "add", "a"},
	}
	for _, args := range cases {
		if got := run(env, args...); got.code != exitcode.Usage {
			t.Fatalf("%v: %d %s", args, got.code, got.stderr)
		}
	}
}

func TestUnknownTargetFlagWithoutFile(t *testing.T) {
	env := map[string]string{"XDG_CONFIG_HOME": t.TempDir()}
	if got := run(env, "doctor", "--target", "nope"); got.code != exitcode.Usage || !strings.Contains(got.stderr, "target_unknown") {
		t.Fatalf("%d %s", got.code, got.stderr)
	}
}

func TestDoctorWithoutTargetOmitsTargetField(t *testing.T) {
	report := DoctorReport{Version: "x", Scopes: []string{}}
	encoded, _ := json.Marshal(report)
	if strings.Contains(string(encoded), "target") || strings.Contains(report.text(), "target") {
		t.Fatalf("%s %s", encoded, report.text())
	}
}

func TestDoctorWithNoTargetPrintsNoTargetField(t *testing.T) {
	server := newVerbServer(t)
	env := server.env()
	env["XDG_CONFIG_HOME"] = t.TempDir()
	for _, args := range [][]string{{"doctor"}, {"--json", "doctor"}} {
		got := run(env, args...)
		if strings.Contains(got.stdout, "target") || !strings.Contains(got.stdout, "server") {
			t.Fatalf("%v: %q", args, got.stdout)
		}
	}
}

func TestTargetAddReadsThePersistentServerFlag(t *testing.T) {
	env := map[string]string{"XDG_CONFIG_HOME": t.TempDir()}
	if got := run(env, "target", "add", "a", "--kind", "hosted", "--server", "https://a.example"); got.code != 0 {
		t.Fatalf("%d %s", got.code, got.stderr)
	}
	if got := run(env, "--server", "https://b.example", "target", "add", "b", "--kind", "hosted"); got.code != 0 {
		t.Fatalf("%d %s", got.code, got.stderr)
	}
	listed := run(env, "target", "list")
	if !strings.Contains(listed.stdout, "https://a.example") || !strings.Contains(listed.stdout, "https://b.example") {
		t.Fatalf("%q", listed.stdout)
	}
}

func TestEnvKeyIsHiddenFromAConfiguredHostedTarget(t *testing.T) {
	server := newVerbServer(t)
	dir := t.TempDir()
	env := map[string]string{"XDG_CONFIG_HOME": dir, "REELBOLT_API_KEY": "rbk_secretvalue"}
	if got := run(env, "target", "add", "lab", "--kind", "hosted", "--server", server.URL); got.code != 0 {
		t.Fatalf("%d %s", got.code, got.stderr)
	}
	hidden := run(env, "--target", "lab", "projects", "list")
	if hidden.code != exitcode.Auth || !strings.Contains(hidden.stderr, "not_signed_in") {
		t.Fatalf("the env key must be hidden from a configured target: %d %q", hidden.code, hidden.stderr)
	}
	if len(server.requests) != 0 {
		t.Fatalf("a request reached the configured server without a credential: %+v", server.requests)
	}
	server.requests = nil
	env["REELBOLT_URL"] = server.URL
	if got := run(env, "--target", "lab", "projects", "list"); got.code != 0 {
		t.Fatalf("%d %s", got.code, got.stderr)
	}
	if !strings.Contains(server.last(t).header.Get("Authorization"), "rbk_secretvalue") {
		t.Fatal("the env key must be used when REELBOLT_URL names the same origin")
	}
}
