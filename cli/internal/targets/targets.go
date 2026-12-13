package targets

import (
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"sort"
	"strings"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const (
	KindHosted = "hosted"
	KindLocal  = "local"
)

var isOwner = ownedByCurrentUser

var namePattern = regexp.MustCompile(`^[a-z0-9][a-z0-9_-]{0,31}$`)

type Target struct {
	Name   string
	Kind   string
	Server string
	Root   string
	Engine string
}

type File struct {
	Default string
	Targets map[string]Target
}

func (f File) Names() []string {
	names := make([]string, 0, len(f.Targets))
	for name := range f.Targets {
		names = append(names, name)
	}
	sort.Strings(names)
	return names
}

func (t Target) Endpoint() string {
	if t.Kind == KindLocal {
		return t.Root
	}
	return t.Server
}

func ValidName(name string) bool {
	return namePattern.MatchString(name)
}

func Validate(target Target) error {
	if !ValidName(target.Name) {
		return exitcode.New(exitcode.Usage, "config_invalid", "target names use lowercase letters, digits, '-' and '_' and start with a letter or digit (at most 32 characters)")
	}
	switch target.Kind {
	case KindHosted:
		if target.Root != "" || target.Engine != "" {
			return exitcode.New(exitcode.Usage, "config_invalid", "target "+target.Name+": a hosted target takes only a server")
		}
		if _, err := config.ParseServer(target.Server); err != nil {
			return exitcode.Wrap(exitcode.Usage, exitcode.CodeOf(err), prefixed("target "+target.Name, err))
		}
	case KindLocal:
		if target.Server != "" {
			return exitcode.New(exitcode.Usage, "config_invalid", "target "+target.Name+": a local target takes a root and an optional engine, not a server")
		}
		if strings.TrimSpace(target.Root) == "" {
			return exitcode.New(exitcode.Usage, "config_invalid", "target "+target.Name+": a local target needs a root")
		}
	default:
		return exitcode.New(exitcode.Usage, "config_invalid", "target "+target.Name+": kind must be hosted or local")
	}
	for _, value := range []string{target.Server, target.Root, target.Engine} {
		if strings.ContainsAny(value, "\n\r\x00") {
			return exitcode.New(exitcode.Usage, "config_invalid", "target "+target.Name+": values must be single-line")
		}
	}
	return nil
}

func prefixed(prefix string, err error) error {
	return &prefixError{prefix: prefix, err: err}
}

type prefixError struct {
	prefix string
	err    error
}

func (p *prefixError) Error() string { return p.prefix + ": " + p.err.Error() }

func Path(getenv func(string) string, goos string) string {
	if goos == "windows" {
		if appData := getenv("APPDATA"); appData != "" {
			return filepath.Join(appData, "reelbolt", "config.toml")
		}
		return ""
	}
	if xdg := getenv("XDG_CONFIG_HOME"); xdg != "" {
		return filepath.Join(xdg, "reelbolt", "config.toml")
	}
	if home := getenv("HOME"); home != "" {
		return filepath.Join(home, ".config", "reelbolt", "config.toml")
	}
	return ""
}

func Load(path string) (File, error) {
	empty := File{Targets: map[string]Target{}}
	if path == "" {
		return empty, nil
	}
	info, err := os.Stat(path)
	if os.IsNotExist(err) {
		return empty, nil
	}
	if err != nil {
		return empty, exitcode.Wrap(exitcode.Unexpected, "config_unreadable", err)
	}
	if checksFileAccess() && (!isOwner(info) || info.Mode().Perm()&0o022 != 0) {
		return empty, exitcode.New(exitcode.Usage, "config_insecure", path+" must be owned by you and not writable by group or others")
	}
	data, err := os.ReadFile(path)
	if err != nil {
		return empty, exitcode.Wrap(exitcode.Unexpected, "config_unreadable", err)
	}
	file, err := Parse(data)
	if err != nil {
		return empty, exitcode.New(exitcode.Usage, "config_invalid", path+": "+err.Error())
	}
	return file, nil
}

func Save(path string, file File) error {
	if path == "" {
		return exitcode.New(exitcode.Usage, "config_path_unknown", "no config directory: set XDG_CONFIG_HOME or HOME")
	}
	dir := filepath.Dir(path)
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "config_write_failed", err)
	}
	if info, err := os.Stat(dir); err == nil && runtime.GOOS != "windows" && info.Mode().Perm() != 0o700 {
		if err := os.Chmod(dir, 0o700); err != nil {
			return exitcode.Wrap(exitcode.Unexpected, "config_write_failed", err)
		}
	}
	temp, err := os.CreateTemp(dir, ".config-*.toml")
	if err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "config_write_failed", err)
	}
	cleanup := func(cause error) error {
		temp.Close()
		os.Remove(temp.Name())
		return exitcode.Wrap(exitcode.Unexpected, "config_write_failed", cause)
	}
	if err := temp.Chmod(0o600); err != nil && !isWindowsChmod(err) {
		return cleanup(err)
	}
	if _, err := temp.Write(Marshal(file)); err != nil {
		return cleanup(err)
	}
	if err := temp.Sync(); err != nil {
		return cleanup(err)
	}
	if err := temp.Close(); err != nil {
		os.Remove(temp.Name())
		return exitcode.Wrap(exitcode.Unexpected, "config_write_failed", err)
	}
	if err := os.Rename(temp.Name(), path); err != nil {
		os.Remove(temp.Name())
		return exitcode.Wrap(exitcode.Unexpected, "config_write_failed", err)
	}
	return nil
}

func isWindowsChmod(error) bool {
	return filepath.Separator == '\\'
}
