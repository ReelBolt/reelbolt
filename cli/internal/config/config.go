package config

import (
	"net"
	"net/url"
	"strings"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const DefaultServer = "https://reelbolt.ai"

type Flags struct {
	Server      string
	Target      string
	Proxy       string
	CACert      string
	PayloadRoot string
	JSON        bool
	Quiet       bool
	DryRun      bool
	Verbose     bool
	NoProxy     bool
}

type TargetInfo struct {
	Name   string
	Kind   string
	Root   string
	Engine string
}

type Config struct {
	EnvKeyIgnored bool
	Target        TargetInfo
	Server        *url.URL
	Proxy         string
	NoProxy       bool
	CACert        string
	PayloadRoot   string
	APIKey        string
	JSON          bool
	Quiet         bool
	DryRun        bool
	Verbose       bool
}

func Resolve(flags Flags, getenv func(string) string) (Config, error) {
	rawServer := firstNonEmpty(flags.Server, getenv("REELBOLT_URL"), DefaultServer)
	server, err := ParseServer(rawServer)
	if err != nil {
		return Config{}, err
	}
	if flags.Proxy != "" && flags.NoProxy {
		return Config{}, exitcode.New(exitcode.Usage, "proxy_conflict", "--proxy and --no-proxy cannot be used together")
	}
	if flags.Proxy != "" {
		proxy, err := url.Parse(flags.Proxy)
		if err != nil || proxy.Host == "" || proxy.Scheme == "" {
			return Config{}, exitcode.New(exitcode.Usage, "proxy_invalid", "--proxy must be a URL such as http://proxy.example:3128")
		}
	}
	return Config{
		Server:      server,
		Proxy:       flags.Proxy,
		NoProxy:     flags.NoProxy,
		CACert:      firstNonEmpty(flags.CACert, getenv("REELBOLT_CA_CERT")),
		PayloadRoot: flags.PayloadRoot,
		APIKey:      getenv("REELBOLT_API_KEY"),
		JSON:        flags.JSON,
		Quiet:       flags.Quiet,
		DryRun:      flags.DryRun,
		Verbose:     flags.Verbose,
	}, nil
}

func ParseServer(raw string) (*url.URL, error) {
	parsed, err := url.Parse(strings.TrimSpace(raw))
	if err != nil || parsed.Host == "" || parsed.Hostname() == "" {
		return nil, exitcode.New(exitcode.Usage, "server_invalid", "the server must be an absolute URL such as https://reelbolt.ai")
	}
	if parsed.User != nil || parsed.RawQuery != "" || parsed.Fragment != "" {
		return nil, exitcode.New(exitcode.Usage, "server_invalid", "the server URL must not carry credentials, a query or a fragment")
	}
	switch parsed.Scheme {
	case "https":
	case "http":
		if !isLoopback(parsed.Hostname()) {
			return nil, exitcode.New(exitcode.Usage, "server_insecure", "the server must use https; plain http is accepted only for localhost, 127.0.0.1 and [::1]")
		}
	default:
		return nil, exitcode.New(exitcode.Usage, "server_invalid", "the server must use https")
	}
	parsed.Path = strings.TrimRight(parsed.Path, "/")
	parsed.RawPath = ""
	return parsed, nil
}

func isLoopback(host string) bool {
	if host == "localhost" {
		return true
	}
	ip := net.ParseIP(host)
	return ip != nil && ip.IsLoopback()
}

func firstNonEmpty(values ...string) string {
	for _, value := range values {
		if value != "" {
			return value
		}
	}
	return ""
}
