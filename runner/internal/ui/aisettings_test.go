package ui

import (
	"context"
	"errors"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strconv"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
	"github.com/ReelBolt/reelbolt/runner/internal/identity"
)

type memAI struct {
	keys    map[string]string
	hosts   map[string]string
	readErr error
	setErr  error
}

func newMemAI() *memAI { return &memAI{keys: map[string]string{}, hosts: map[string]string{}} }

func (m *memAI) Settings() (config.AISettings, error) {
	c, err := config.Load()
	if err != nil {
		return config.AISettings{}, err
	}
	return c.AI, nil
}

func (m *memAI) Save(capability string, a config.AICapability) error {
	c, err := config.Load()
	if err != nil {
		return err
	}
	if err := c.SetAI(capability, a); err != nil {
		return err
	}
	return c.Save()
}

func (m *memAI) Key(capability, host string) (string, error) {
	if m.readErr != nil {
		return "", m.readErr
	}
	if m.hosts[capability] != host {
		return "", nil
	}
	return m.keys[capability], nil
}

func (m *memAI) SetKey(capability, key, host string) error {
	if m.setErr != nil {
		return m.setErr
	}
	m.keys[capability], m.hosts[capability] = key, host
	return nil
}

func (m *memAI) DeleteKey(capability string) error {
	delete(m.keys, capability)
	delete(m.hosts, capability)
	return nil
}

func aiSettingsApp(t *testing.T, unpaired bool, extra func(*AppOptions)) (*App, *memAI) {
	t.Helper()
	t.Setenv("XDG_CONFIG_HOME", t.TempDir())
	t.Setenv("HOME", t.TempDir())
	var shell *Shell
	if unpaired {
		dir := t.TempDir()
		cfg := testConfig(t)
		cfg.DeviceID, cfg.GatewayURL = "", ""
		s, err := New(Options{
			Config: cfg, Keys: identity.Open(dir, quiet()), Logger: quiet(), Version: "1.2.3",
			Prober: fakeProber{res: capableProbe()}, Agent: newFakeRunner(), ControlDir: dir,
			ScratchRoot: filepath.Join(dir, "jobs"), Autostart: &fakeAutostart{},
			ConfigPath: filepath.Join(dir, "runner.json"), MediaCacheDir: filepath.Join(dir, "media"),
		})
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(s.Release)
		shell = s
	} else {
		s, stop := newTestShell(t, nil)
		t.Cleanup(stop)
		shell = s
	}
	mem := newMemAI()
	opts := AppOptions{AISettings: mem}
	if extra != nil {
		extra(&opts)
	}
	return NewApp(shell, opts), mem
}

func TestSaveAISettingsStoresProviderAndKeyPerCapability(t *testing.T) {
	app, mem := aiSettingsApp(t, false, nil)
	secret := fakeKey("sk-v")
	res := app.SaveAISettings(AISettingsPatch{
		Capability: "voice", Mode: "key", Kind: "openai-compatible",
		Endpoint: "https://tts.example.com/v1/", Model: "tts-1", CapUSD: 2.5, APIKey: secret,
	})
	if !res.OK {
		t.Fatalf("got %+v", res)
	}
	v := res.Doc.Voice
	if v.Mode != "key" || v.Endpoint != "https://tts.example.com/v1" || !v.KeySaved || v.KeyHint != "...aaaa" || v.CapUSD != 2.5 {
		t.Fatalf("voice %+v", v)
	}
	if mem.hosts["voice"] != "tts.example.com" || res.Doc.Video.Mode != "off" || res.Doc.Video.KeySaved {
		t.Fatalf("host %q video %+v", mem.hosts["voice"], res.Doc.Video)
	}
	if strings.Contains(res.Message, secret) {
		t.Fatal("the key came back in a message")
	}
}

func TestSaveAISettingsRefusesBadValuesWithNamedSentences(t *testing.T) {
	app, _ := aiSettingsApp(t, false, nil)
	cases := []struct {
		name  string
		patch AISettingsPatch
		want  string
	}{
		{"capability", AISettingsPatch{Capability: "audio", Mode: "cloud"}, "isn't available"},
		{"mode", AISettingsPatch{Capability: "voice", Mode: "both"}, "off, your own key"},
		{"kind", AISettingsPatch{Capability: "voice", Mode: "key", Kind: "minimax"}, "listed providers"},
		{"http", AISettingsPatch{Capability: "voice", Mode: "key", Kind: "openai-compatible", Endpoint: "http://tts.example.com/v1"}, "https"},
		{"endpoint", AISettingsPatch{Capability: "video", Mode: "key", Kind: "comfyui"}, "needs an address"},
		{"cap", AISettingsPatch{Capability: "video", Mode: "cloud", CapUSD: -1}, "spend cap"},
		{"private", AISettingsPatch{Capability: "video", Mode: "key", Kind: "comfyui", Endpoint: "https://10.0.0.5"}, "isn't valid"},
	}
	for _, c := range cases {
		res := app.SaveAISettings(c.patch)
		if res.OK || !strings.Contains(res.Message, c.want) {
			t.Fatalf("%s: got %+v", c.name, res)
		}
	}
}

func TestSpendCapErrorNamesTheLimitFromTheConstant(t *testing.T) {
	app, _ := aiSettingsApp(t, false, nil)
	res := app.SaveAISettings(AISettingsPatch{Capability: "voice", Mode: "cloud", CapUSD: -1})
	if res.OK {
		t.Fatalf("a negative cap must be refused, got %+v", res)
	}
	limit := strconv.Itoa(int(config.MaxAICapUSD))
	if !strings.Contains(res.Message, "and "+limit+".") {
		t.Fatalf("message must range to the %s dollar limit: %q", limit, res.Message)
	}
	if strings.Contains(res.Message, "10000") {
		t.Fatalf("message still names the stale 10000 limit: %q", res.Message)
	}
}

func TestChangingTheProviderAddressDropsTheSavedKey(t *testing.T) {
	app, mem := aiSettingsApp(t, false, nil)
	app.SaveAISettings(AISettingsPatch{Capability: "video", Mode: "key", Kind: "comfyui", Endpoint: "http://127.0.0.1:8188", Model: "m", APIKey: fakeKey("sk-c")})
	if mem.keys["video"] == "" {
		t.Fatal("key not saved")
	}
	res := app.SaveAISettings(AISettingsPatch{Capability: "video", Mode: "key", Kind: "comfyui", Endpoint: "http://localhost:8188", Model: "m"})
	if !res.OK || mem.keys["video"] != "" || res.Doc.Video.KeySaved {
		t.Fatalf("got %+v keys %v", res, mem.keys)
	}
}

func TestRemoveAndUnreadableKeyShowNamedState(t *testing.T) {
	app, mem := aiSettingsApp(t, false, nil)
	app.SaveAISettings(AISettingsPatch{Capability: "voice", Mode: "key", Kind: "fish-audio", APIKey: fakeKey("sk-f")})
	mem.readErr = errors.New("locked")
	if doc := app.AISettings(); doc.Voice.KeyError != aiKeysReadMsg {
		t.Fatalf("got %+v", doc.Voice)
	}
	mem.readErr = nil
	res := app.RemoveAICapabilityKey("voice")
	if !res.OK || res.Doc.Voice.KeySaved {
		t.Fatalf("got %+v", res)
	}
}

func TestCloudModeShowsSignedOutNotice(t *testing.T) {
	app, _ := aiSettingsApp(t, true, nil)
	res := app.SaveAISettings(AISettingsPatch{Capability: "voice", Mode: "cloud"})
	if !res.OK || res.Doc.SignedIn || res.Doc.Voice.CloudNotice != aiSignedOutMsg {
		t.Fatalf("got %+v", res)
	}
	if acct := app.CloudAccount(context.Background()); acct.SignedIn || acct.Message != aiSignedOutMsg {
		t.Fatalf("account %+v", acct)
	}
}

func TestCloudAccountReadsPlanAndBalanceWithSignedRequest(t *testing.T) {
	var gotDevice, gotPath string
	hosted := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		gotDevice, gotPath = r.Header.Get(deviceapi.HeaderDevice), r.URL.Path
		_, _ = w.Write([]byte(`{"billingEnabled":true,"plan":{"id":"pro","name":"Pro"},"balanceCredits":120.5,"features":{"voice":true,"videoGeneration":false}}`))
	}))
	defer hosted.Close()
	app, _ := aiSettingsApp(t, false, func(o *AppOptions) {
		o.CloudClient = func() (*deviceapi.Client, error) {
			return deviceapi.New(hosted.URL, "dev-1", make([]byte, 64)), nil
		}
	})
	acct := app.CloudAccount(context.Background())
	if !acct.OK || acct.PlanName != "Pro" || acct.BalanceCredits != 120.5 || !acct.Voice || acct.VideoGeneration {
		t.Fatalf("got %+v", acct)
	}
	if gotPath != "/api/v1/device/cloud/account" || gotDevice != "dev-1" {
		t.Fatalf("hosted saw %q %q", gotPath, gotDevice)
	}
}

func TestCloudAccountNamesRejectedDevice(t *testing.T) {
	hosted := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusUnauthorized)
	}))
	defer hosted.Close()
	app, _ := aiSettingsApp(t, false, func(o *AppOptions) {
		o.CloudClient = func() (*deviceapi.Client, error) {
			return deviceapi.New(hosted.URL, "dev-1", make([]byte, 64)), nil
		}
	})
	if acct := app.CloudAccount(context.Background()); acct.OK || acct.Message != aiExpiredMsg {
		t.Fatalf("got %+v", acct)
	}
}
