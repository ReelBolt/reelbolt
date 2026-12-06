package config

import (
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func env(values map[string]string) func(string) string {
	return func(name string) string { return values[name] }
}

func TestServerSchemeRules(t *testing.T) {
	cases := []struct {
		server string
		code   string
	}{
		{"https://reelbolt.ai", ""},
		{"http://localhost:5000", ""},
		{"http://127.0.0.1:5000", ""},
		{"http://[::1]:5000", ""},
		{"http://reelbolt.ai", "server_insecure"},
		{"http://localhost.evil.example", "server_insecure"},
		{"ftp://reelbolt.ai", "server_invalid"},
		{"reelbolt.ai", "server_invalid"},
		{"https://user:pw@reelbolt.ai", "server_invalid"},
	}
	for _, tc := range cases {
		t.Run(tc.server, func(t *testing.T) {
			_, err := Resolve(Flags{Server: tc.server}, env(nil))
			if tc.code == "" {
				if err != nil {
					t.Fatalf("unexpected error: %v", err)
				}
				return
			}
			if exitcode.CodeOf(err) != tc.code || exitcode.From(err) != exitcode.Usage {
				t.Fatalf("got code %q exit %d, want %q exit 2", exitcode.CodeOf(err), exitcode.From(err), tc.code)
			}
		})
	}
}

func TestResolvePrecedenceAndDefaults(t *testing.T) {
	cfg, err := Resolve(Flags{}, env(nil))
	if err != nil || cfg.Server.String() != DefaultServer {
		t.Fatalf("default server: %v %v", cfg.Server, err)
	}
	cfg, err = Resolve(Flags{}, env(map[string]string{"REELBOLT_URL": "https://env.example/", "REELBOLT_API_KEY": "rbk_x", "REELBOLT_CA_CERT": "/env.pem"}))
	if err != nil || cfg.Server.String() != "https://env.example" || cfg.APIKey != "rbk_x" || cfg.CACert != "/env.pem" {
		t.Fatalf("env: %+v %v", cfg, err)
	}
	cfg, err = Resolve(Flags{Server: "https://flag.example", CACert: "/flag.pem"}, env(map[string]string{"REELBOLT_URL": "https://env.example", "REELBOLT_CA_CERT": "/env.pem"}))
	if err != nil || cfg.Server.Host != "flag.example" || cfg.CACert != "/flag.pem" {
		t.Fatalf("flag precedence: %+v %v", cfg, err)
	}
}

func TestProxyFlagsConflict(t *testing.T) {
	_, err := Resolve(Flags{Proxy: "http://p:1", NoProxy: true}, env(nil))
	if exitcode.CodeOf(err) != "proxy_conflict" {
		t.Fatalf("got %v", err)
	}
	_, err = Resolve(Flags{Proxy: "nonsense"}, env(nil))
	if exitcode.CodeOf(err) != "proxy_invalid" {
		t.Fatalf("got %v", err)
	}
}
