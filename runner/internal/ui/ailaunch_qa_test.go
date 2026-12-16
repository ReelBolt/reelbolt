package ui

import (
	"encoding/json"
	"net/url"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

func launchLine(t *testing.T, src aiLaunchSource) map[string]any {
	t.Helper()
	launch := buildAILaunch(src)
	line, err := launch.Config.line()
	if err != nil {
		t.Fatal(err)
	}
	var got map[string]any
	if err := json.Unmarshal([]byte(line), &got); err != nil {
		t.Fatal(err)
	}
	return got
}

func TestQADocHasExactlyThePlanKeys(t *testing.T) {
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Voice: config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://tts.example.com/v1", Model: "tts-1", CapUSD: 2}}, nil
	}
	src.aiKey = func(string, string) (string, error) { return fakeKey("sk-v"), nil }
	got := launchLine(t, src)
	keys := []string{}
	for k := range got {
		keys = append(keys, k)
	}
	if len(got) != 5 || got["voice"] == nil {
		t.Fatalf("keys %v", keys)
	}
	for _, k := range []string{"transcription", "voice", "video", "image", "cloud"} {
		if _, ok := got[k]; !ok {
			t.Fatalf("missing %s", k)
		}
	}
	voice := got["voice"].(map[string]any)
	prov := voice["provider"].(map[string]any)
	for _, k := range []string{"kind", "endpoint", "model", "apiKey"} {
		if _, ok := prov[k]; !ok {
			t.Fatalf("provider lacks %s", k)
		}
	}
	if len(prov) != 4 || voice["capUsd"] != 2.0 {
		t.Fatalf("voice %v", voice)
	}
}

func engineAcceptsProvider(capability string, prov map[string]any) string {
	endpoint, _ := prov["endpoint"].(string)
	u, err := url.Parse(strings.TrimSpace(endpoint))
	if err != nil || !u.IsAbs() || u.Host == "" {
		return "ai_endpoint_invalid"
	}
	model, _ := prov["model"].(string)
	if capability == "video" && strings.TrimSpace(model) == "" {
		return "ai_model_invalid"
	}
	key, _ := prov["apiKey"].(string)
	if strings.TrimSpace(key) == "" && u.Hostname() != "127.0.0.1" && u.Hostname() != "localhost" {
		return "ai_key_missing"
	}
	return ""
}

func TestQASavedHostedProviderWithoutEndpointStartsTheEngine(t *testing.T) {
	for _, c := range []struct{ capability, kind, model string }{
		{"voice", "fish-audio", ""},
		{"video", "minimax", "video-01"},
		{"video", "higgsfield", "dop-turbo"},
	} {
		next := config.AICapability{Mode: "key", Kind: c.kind, Model: c.model}
		if err := (&config.Config{}).SetAI(c.capability, next); err != nil {
			t.Fatalf("%s/%s: runner refuses %v", c.capability, c.kind, err)
		}
		src := baseSource()
		src.ai = func() (config.AISettings, error) {
			if c.capability == "video" {
				return config.AISettings{Video: next}, nil
			}
			return config.AISettings{Voice: next}, nil
		}
		src.aiKey = func(string, string) (string, error) { return fakeKey("sk"), nil }
		prov := launchLine(t, src)[c.capability].(map[string]any)["provider"].(map[string]any)
		if code := engineAcceptsProvider(c.capability, prov); code != "" {
			t.Errorf("%s/%s: runner saves it but the engine refuses the doc with %s and exits", c.capability, c.kind, code)
		}
	}
}

func TestQAVideoWithoutModelIsRefusedByTheRunnerLikeTheEngine(t *testing.T) {
	next := config.AICapability{Mode: "key", Kind: "comfyui", Endpoint: "http://127.0.0.1:8188"}
	if err := (&config.Config{}).SetAI("video", next); err == nil {
		t.Fatal("runner saves a video provider without a model; the engine exits with ai_model_invalid")
	}
}

func TestQAKeyModeWithoutSavedKeyStillStartsTheEngine(t *testing.T) {
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Voice: config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://tts.example.com/v1"}}, nil
	}
	src.aiKey = func(string, string) (string, error) { return "", nil }
	voice := launchLine(t, src)["voice"].(map[string]any)
	prov, _ := voice["provider"].(map[string]any)
	if prov != nil && engineAcceptsProvider("voice", prov) != "" {
		t.Fatalf("runner sends provider with empty apiKey; the engine exits with %s", engineAcceptsProvider("voice", prov))
	}
}

func TestQASpendCapRangeMatchesTheEngine(t *testing.T) {
	const engineMaxCapUSD = 1000.0
	next := config.AICapability{Mode: "cloud", CapUSD: engineMaxCapUSD + 1}
	if err := (&config.Config{}).SetAI("voice", next); err == nil {
		t.Fatalf("runner accepts capUsd %v; the engine refuses above %v with ai_cap_invalid and exits", next.CapUSD, engineMaxCapUSD)
	}
}

func TestQAModesAreExactlyOffKeyCloud(t *testing.T) {
	for _, m := range []string{"off", "key", "cloud", ""} {
		a := config.AICapability{Mode: m, Kind: "openai-compatible", Endpoint: "https://api.example.com/v1"}
		if err := (&config.Config{}).SetAI("voice", a); err != nil {
			t.Fatalf("%q refused: %v", m, err)
		}
	}
	for _, m := range []string{"OFF", "Key", "own", "reelbolt", "none", "cloud "} {
		a := config.AICapability{Mode: m, Kind: "openai-compatible", Endpoint: "https://api.example.com/v1"}
		err := (&config.Config{}).SetAI("voice", a)
		if m == "cloud " {
			if err != nil {
				t.Fatalf("trimmed mode refused: %v", err)
			}
			continue
		}
		if err == nil {
			t.Fatalf("%q accepted", m)
		}
	}
}

func TestQAEndpointRulesApplyToVoiceAndVideo(t *testing.T) {
	bad := []string{
		"http://api.example.com/v1",
		"https://10.0.0.5/v1",
		"https://192.168.1.2/v1",
		"https://169.254.169.254/latest",
		"https://[fd00::1]/v1",
		"https://user:pw@api.example.com/v1",
		"https://api.example.com/v1?x=1",
		"ftp://api.example.com",
	}
	good := []string{"https://api.example.com/v1", "http://127.0.0.1:8188", "http://localhost:8188"}
	for _, c := range []struct{ capability, kind string }{{"voice", "openai-compatible"}, {"video", "comfyui"}} {
		for _, e := range bad {
			a := config.AICapability{Mode: "key", Kind: c.kind, Endpoint: e, Model: "m"}
			if err := (&config.Config{}).SetAI(c.capability, a); err == nil {
				t.Errorf("%s accepted %s", c.capability, e)
			}
		}
		for _, e := range good {
			a := config.AICapability{Mode: "key", Kind: c.kind, Endpoint: e, Model: "m"}
			if err := (&config.Config{}).SetAI(c.capability, a); err != nil {
				t.Errorf("%s refused %s: %v", c.capability, e, err)
			}
		}
	}
}
