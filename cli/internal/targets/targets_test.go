package targets

import (
	"os"
	"path/filepath"
	"reflect"
	"runtime"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func env(values map[string]string) func(string) string {
	return func(name string) string { return values[name] }
}

func writeConfig(t *testing.T, content string) map[string]string {
	t.Helper()
	dir := t.TempDir()
	if err := os.MkdirAll(filepath.Join(dir, "reelbolt"), 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "reelbolt", "config.toml"), []byte(content), 0o600); err != nil {
		t.Fatal(err)
	}
	return map[string]string{"XDG_CONFIG_HOME": dir, "HOME": dir}
}

const sample = `default = "cloud"
[targets.cloud]
kind = "hosted"
server = "https://cloud.example"
[targets.lab]
kind = "hosted"
server = "https://lab.example" # comment
[targets.laptop]
kind = "local"
root = "~/ReelBolt"
engine = '/opt/reelbolt-engine'
`

func TestResolveSelectionOrder(t *testing.T) {
	cases := []struct {
		name   string
		flags  config.Flags
		extra  map[string]string
		server string
		target string
	}{
		{"file default", config.Flags{}, nil, "https://cloud.example", "cloud"},
		{"env target beats default", config.Flags{}, map[string]string{"REELBOLT_TARGET": "lab"}, "https://lab.example", "lab"},
		{"flag beats env", config.Flags{Target: "cloud"}, map[string]string{"REELBOLT_TARGET": "lab"}, "https://cloud.example", "cloud"},
		{"server flag wins", config.Flags{Target: "lab", Server: "https://flag.example"}, nil, "https://flag.example", "lab"},
		{"explicit target beats REELBOLT_URL", config.Flags{Target: "lab"}, map[string]string{"REELBOLT_URL": "https://url.example"}, "https://lab.example", "lab"},
		{"REELBOLT_URL beats default target", config.Flags{}, map[string]string{"REELBOLT_URL": "https://url.example"}, "https://url.example", "cloud"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			values := writeConfig(t, sample)
			for key, value := range tc.extra {
				values[key] = value
			}
			cfg, err := Resolve(tc.flags, env(values))
			if err != nil {
				t.Fatal(err)
			}
			if cfg.Server.String() != tc.server || cfg.Target.Name != tc.target {
				t.Fatalf("server %s target %s, want %s %s", cfg.Server, cfg.Target.Name, tc.server, tc.target)
			}
		})
	}
}

func TestResolveLocalTargetExpandsHome(t *testing.T) {
	values := writeConfig(t, sample)
	cfg, err := Resolve(config.Flags{Target: "laptop"}, env(values))
	if err != nil {
		t.Fatal(err)
	}
	want := config.TargetInfo{Name: "laptop", Kind: KindLocal, Root: filepath.Join(values["HOME"], "ReelBolt"), Engine: "/opt/reelbolt-engine"}
	if cfg.Target != want {
		t.Fatalf("target %+v, want %+v", cfg.Target, want)
	}
}

func TestResolveWithoutFileMatchesConfigResolve(t *testing.T) {
	values := map[string]string{"XDG_CONFIG_HOME": t.TempDir(), "REELBOLT_URL": "https://url.example", "REELBOLT_API_KEY": "k"}
	flags := config.Flags{JSON: true}
	want, err := config.Resolve(flags, env(values))
	if err != nil {
		t.Fatal(err)
	}
	got, err := Resolve(flags, env(values))
	if err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("got %+v want %+v", got, want)
	}
}

func TestResolveUnknownTarget(t *testing.T) {
	values := writeConfig(t, sample)
	for _, flags := range []config.Flags{{Target: "nope"}} {
		_, err := Resolve(flags, env(values))
		if exitcode.CodeOf(err) != "target_unknown" || exitcode.From(err) != exitcode.Usage {
			t.Fatalf("err %v", err)
		}
	}
	values["REELBOLT_TARGET"] = "ghost"
	if _, err := Resolve(config.Flags{}, env(values)); exitcode.CodeOf(err) != "target_unknown" {
		t.Fatalf("err %v", err)
	}
	values = writeConfig(t, "default = \"gone\"\n")
	if _, err := Resolve(config.Flags{}, env(values)); exitcode.CodeOf(err) != "target_unknown" {
		t.Fatalf("err %v", err)
	}
}

func TestParseAccepts(t *testing.T) {
	file, err := Parse([]byte(sample))
	if err != nil {
		t.Fatal(err)
	}
	if file.Default != "cloud" || len(file.Targets) != 3 || file.Targets["lab"].Server != "https://lab.example" || file.Targets["laptop"].Engine != "/opt/reelbolt-engine" {
		t.Fatalf("%+v", file)
	}
	again, err := Parse(Marshal(file))
	if err != nil || !reflect.DeepEqual(again, file) {
		t.Fatalf("round trip %+v %v", again, err)
	}
}

func TestParseRejects(t *testing.T) {
	cases := map[string]string{
		"traversal name":    "[targets.../etc]\nkind = \"local\"\nroot = \"/x\"\n",
		"dotted name":       "[targets.a.b]\nkind = \"local\"\nroot = \"/x\"\n",
		"uppercase name":    "[targets.Cloud]\nkind = \"local\"\nroot = \"/x\"\n",
		"plain http":        "[targets.a]\nkind = \"hosted\"\nserver = \"http://example.com\"\n",
		"local needs root":  "[targets.a]\nkind = \"local\"\n",
		"hosted with root":  "[targets.a]\nkind = \"hosted\"\nserver = \"https://x.example\"\nroot = \"/x\"\n",
		"unknown kind":      "[targets.a]\nkind = \"remote\"\n",
		"unknown key":       "[targets.a]\nkind = \"local\"\nroot = \"/x\"\nport = 1\n",
		"array table":       "[[targets]]\n",
		"other table":       "[servers.a]\n",
		"array value":       "default = [\"a\"]\n",
		"inline table":      "[targets.a]\nkind = {x = 1}\n",
		"multiline string":  "default = \"\"\"a\"\"\"\n",
		"unterminated":      "default = \"a\n",
		"bad escape":        "default = \"a\\n\"\n",
		"duplicate target":  "[targets.a]\nkind = \"local\"\nroot = \"/x\"\n[targets.a]\nkind = \"local\"\nroot = \"/y\"\n",
		"duplicate key":     "[targets.a]\nkind = \"local\"\nkind = \"local\"\nroot = \"/x\"\n",
		"top level unknown": "color = \"red\"\n",
		"no equals":         "default\n",
		"array root":        "[targets.a]\nkind = \"local\"\nroot = [\"/x\"]\n",
		"array engine":      "[targets.a]\nkind = \"local\"\nroot = \"/x\"\nengine = [\"/e\"]\n",
		"array server":      "[targets.a]\nkind = \"hosted\"\nserver = [\"https://x.example\"]\n",
		"dotted key":        "targets.a.kind = \"local\"\n",
	}
	for name, content := range cases {
		t.Run(name, func(t *testing.T) {
			_, err := Parse([]byte(content))
			if exitcode.CodeOf(err) != "config_invalid" || exitcode.From(err) != exitcode.Usage {
				t.Fatalf("err %v", err)
			}
			if !strings.Contains(err.Error(), "line ") {
				t.Fatalf("no line in %q", err)
			}
		})
	}
}

func TestLoadNamesTheFileOnInvalidConfig(t *testing.T) {
	values := writeConfig(t, "oops\n")
	_, err := Load(Path(env(values), runtime.GOOS))
	if exitcode.CodeOf(err) != "config_invalid" || !strings.Contains(err.Error(), "config.toml") || !strings.Contains(err.Error(), "line 1") {
		t.Fatalf("err %v", err)
	}
}

func TestPath(t *testing.T) {
	if got := Path(env(map[string]string{"XDG_CONFIG_HOME": "/x", "HOME": "/h"}), "linux"); got != filepath.Join("/x", "reelbolt", "config.toml") {
		t.Fatal(got)
	}
	if got := Path(env(map[string]string{"HOME": "/h"}), "linux"); got != filepath.Join("/h", ".config", "reelbolt", "config.toml") {
		t.Fatal(got)
	}
	if got := Path(env(map[string]string{"APPDATA": "/a", "HOME": "/h"}), "windows"); got != filepath.Join("/a", "reelbolt", "config.toml") {
		t.Fatal(got)
	}
	if Path(env(nil), "linux") != "" {
		t.Fatal("expected no path")
	}
}

func TestSaveModesAndDeterminism(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX modes")
	}
	path := filepath.Join(t.TempDir(), "cfg", "reelbolt", "config.toml")
	file, _ := Parse([]byte(sample))
	if err := Save(path, file); err != nil {
		t.Fatal(err)
	}
	info, _ := os.Stat(path)
	dir, _ := os.Stat(filepath.Dir(path))
	if info.Mode().Perm() != 0o600 || dir.Mode().Perm() != 0o700 {
		t.Fatalf("modes %v %v", info.Mode().Perm(), dir.Mode().Perm())
	}
	first, _ := os.ReadFile(path)
	if err := Save(path, file); err != nil {
		t.Fatal(err)
	}
	second, _ := os.ReadFile(path)
	if string(first) != string(second) {
		t.Fatal("output is not deterministic")
	}
	entries, _ := os.ReadDir(filepath.Dir(path))
	if len(entries) != 1 {
		t.Fatalf("leftover files %v", entries)
	}
}

func TestWindowsHomeAndEmptyAppData(t *testing.T) {
	values := writeConfig(t, sample)
	delete(values, "HOME")
	values["USERPROFILE"] = `/users/me`
	cfg, err := Resolve(config.Flags{Target: "laptop"}, env(values))
	if err != nil || cfg.Target.Root != filepath.Join("/users/me", "ReelBolt") {
		t.Fatalf("%+v %v", cfg.Target, err)
	}
	if got := expandHome("~/x", env(nil)); got != "~/x" {
		t.Fatalf("no home must leave the path: %q", got)
	}
	if Path(env(map[string]string{"HOME": "/h"}), "windows") != "" {
		t.Fatal("windows without APPDATA has no config path")
	}
	file, err := Load("")
	if err != nil || len(file.Targets) != 0 {
		t.Fatalf("%+v %v", file, err)
	}
}

func TestSaveTightensALooseConfigDirectory(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX modes")
	}
	dir := filepath.Join(t.TempDir(), "reelbolt")
	if err := os.Mkdir(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	os.Chmod(dir, 0o755)
	if err := Save(filepath.Join(dir, "config.toml"), File{Targets: map[string]Target{}}); err != nil {
		t.Fatal(err)
	}
	if info, _ := os.Stat(dir); info.Mode().Perm() != 0o700 {
		t.Fatalf("mode %v", info.Mode().Perm())
	}
}

func TestEnvKeyStaysAwayFromAConfiguredServer(t *testing.T) {
	cases := []struct {
		name    string
		flags   config.Flags
		extra   map[string]string
		ignored bool
	}{
		{"configured default target", config.Flags{}, nil, true},
		{"explicit target", config.Flags{Target: "lab"}, nil, true},
		{"same origin in REELBOLT_URL", config.Flags{Target: "lab"}, map[string]string{"REELBOLT_URL": "https://lab.example/"}, false},
		{"other REELBOLT_URL", config.Flags{Target: "lab"}, map[string]string{"REELBOLT_URL": "https://other.example"}, true},
		{"server flag", config.Flags{Target: "lab", Server: "https://flag.example"}, nil, false},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			values := writeConfig(t, sample)
			values["REELBOLT_API_KEY"] = "secret"
			for key, value := range tc.extra {
				values[key] = value
			}
			cfg, err := Resolve(tc.flags, env(values))
			if err != nil {
				t.Fatal(err)
			}
			if cfg.EnvKeyIgnored != tc.ignored || (tc.ignored && cfg.APIKey != "") || (!tc.ignored && cfg.APIKey != "secret") {
				t.Fatalf("ignored=%v key=%q", cfg.EnvKeyIgnored, cfg.APIKey)
			}
		})
	}
	defaultServer := writeConfig(t, "[targets.home]\nkind = \"hosted\"\nserver = \"https://reelbolt.ai\"\n")
	defaultServer["REELBOLT_API_KEY"] = "secret"
	cfg, err := Resolve(config.Flags{Target: "home"}, env(defaultServer))
	if err != nil || cfg.EnvKeyIgnored || cfg.APIKey != "secret" {
		t.Fatalf("default server: %+v %v", cfg, err)
	}
}

func TestLoadRefusesAWritableConfigFile(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX modes")
	}
	values := writeConfig(t, sample)
	path := Path(env(values), runtime.GOOS)
	os.Chmod(path, 0o666)
	if _, err := Load(path); exitcode.CodeOf(err) != "config_insecure" || exitcode.From(err) != exitcode.Usage {
		t.Fatalf("err %v", err)
	}
	os.Chmod(path, 0o640)
	if _, err := Load(path); err != nil {
		t.Fatalf("group-readable must load: %v", err)
	}
}

func TestLoadRefusesAConfigFileOwnedBySomeoneElse(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("no owner check on Windows")
	}
	values := writeConfig(t, sample)
	path := Path(env(values), runtime.GOOS)
	if info, _ := os.Stat(path); info.Mode().Perm() != 0o600 {
		t.Fatalf("setup mode %v", info.Mode().Perm())
	}
	isOwner = func(os.FileInfo) bool { return false }
	t.Cleanup(func() { isOwner = ownedByCurrentUser })
	if _, err := Load(path); exitcode.CodeOf(err) != "config_insecure" || exitcode.From(err) != exitcode.Usage {
		t.Fatalf("err %v", err)
	}
	isOwner = ownedByCurrentUser
	if _, err := Load(path); err != nil {
		t.Fatalf("own file must load: %v", err)
	}
}
