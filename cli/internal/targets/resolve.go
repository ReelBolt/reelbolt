package targets

import (
	"net/url"
	"path/filepath"
	"runtime"
	"strings"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func Select(file File, flagName string, getenv func(string) string) (Target, bool, bool, error) {
	explicit := true
	name := flagName
	if name == "" {
		name = getenv("REELBOLT_TARGET")
	}
	if name == "" {
		name = file.Default
		explicit = false
	}
	if name == "" {
		return Target{}, false, false, nil
	}
	target, ok := file.Targets[name]
	if !ok {
		return Target{}, false, false, exitcode.New(exitcode.Usage, "target_unknown", "no target named "+name+"; run 'reelbolt target list'")
	}
	return target, explicit, true, nil
}

func Resolve(flags config.Flags, getenv func(string) string) (config.Config, error) {
	file, err := Load(Path(getenv, runtime.GOOS))
	if err != nil {
		return config.Config{}, err
	}
	target, explicit, active, err := Select(file, flags.Target, getenv)
	if err != nil {
		return config.Config{}, err
	}
	if !active {
		return config.Resolve(flags, getenv)
	}
	fromTarget := false
	if target.Kind == KindHosted && flags.Server == "" && (explicit || getenv("REELBOLT_URL") == "") {
		flags.Server = target.Server
		fromTarget = true
	}
	cfg, err := config.Resolve(flags, getenv)
	if err != nil {
		return cfg, err
	}
	if fromTarget && !envKeyMayTravel(cfg.Server, getenv("REELBOLT_URL")) {
		cfg.APIKey = ""
		cfg.EnvKeyIgnored = true
	}
	cfg.Target = config.TargetInfo{Name: target.Name, Kind: target.Kind}
	if target.Kind == KindLocal {
		cfg.Target.Root = expandHome(target.Root, getenv)
		cfg.Target.Engine = expandHome(target.Engine, getenv)
	}
	return cfg, nil
}

func expandHome(path string, getenv func(string) string) string {
	if path != "~" && !strings.HasPrefix(path, "~/") && !strings.HasPrefix(path, `~\`) {
		return path
	}
	home := getenv("HOME")
	if home == "" {
		home = getenv("USERPROFILE")
	}
	if home == "" {
		return path
	}
	return filepath.Join(home, path[1:])
}

func envKeyMayTravel(server *url.URL, envURL string) bool {
	if sameOrigin(server, config.DefaultServer) {
		return true
	}
	return envURL != "" && sameOrigin(server, envURL)
}

func sameOrigin(server *url.URL, raw string) bool {
	other, err := config.ParseServer(raw)
	if err != nil {
		return false
	}
	return strings.EqualFold(server.Scheme, other.Scheme) && strings.EqualFold(server.Host, other.Host)
}
