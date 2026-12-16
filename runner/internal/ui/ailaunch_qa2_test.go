package ui

import (
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

func TestQAKeylessProviderOnASubdomainOfLocalhostIsNotSentWithoutAKey(t *testing.T) {
	next := config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://tts.localhost:8443/v1"}
	if err := (&config.Config{}).SetAI("voice", next); err != nil {
		t.Fatalf("runner refuses the endpoint: %v", err)
	}
	src := baseSource()
	src.ai = func() (config.AISettings, error) { return config.AISettings{Voice: next}, nil }
	src.aiKey = func(string, string) (string, error) { return "", nil }

	voice := launchLine(t, src)["voice"].(map[string]any)

	if prov, _ := voice["provider"].(map[string]any); prov != nil {
		t.Fatalf("runner sends a keyless provider for %v; the engine treats only localhost and loopback IPs as local and refuses it with ai_key_missing", prov["endpoint"])
	}
}

func TestQAKeyIsLookedUpByTheProviderHostSoAForeignHostKeyIsNeverSent(t *testing.T) {
	next := config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://other.example.net/v1"}
	src := baseSource()
	src.ai = func() (config.AISettings, error) { return config.AISettings{Voice: next}, nil }
	src.aiKey = func(_ string, host string) (string, error) {
		if host == "tts.example.com" {
			return fakeKey("sk-v"), nil
		}
		return "", nil
	}

	voice := launchLine(t, src)["voice"].(map[string]any)

	if voice["provider"] != nil || voice["keyUnavailable"] == true || voice["reason"] != "ai_key_missing" {
		t.Fatalf("voice %v", voice)
	}
}

func TestQAHostedKindWithoutEndpointLooksUpTheKeyItWasSavedUnder(t *testing.T) {
	next := config.AICapability{Mode: "key", Kind: "fish-audio"}
	src := baseSource()
	src.ai = func() (config.AISettings, error) { return config.AISettings{Voice: next}, nil }
	var asked string
	src.aiKey = func(_ string, host string) (string, error) { asked = host; return fakeKey("sk-f"), nil }

	prov := launchLine(t, src)["voice"].(map[string]any)["provider"].(map[string]any)

	if asked != next.KeyHost() || prov["endpoint"] != "https://api.fish.audio" {
		t.Fatalf("asked %q, provider %v", asked, prov)
	}
}

func TestQAStoredSpendCapAboveTheEngineMaximumIsNotSent(t *testing.T) {
	stored := config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://tts.example.com/v1", CapUSD: 5000}
	src := baseSource()
	src.ai = func() (config.AISettings, error) { return config.AISettings{Voice: stored}, nil }
	src.aiKey = func(string, string) (string, error) { return fakeKey("sk-v"), nil }

	voice := launchLine(t, src)["voice"].(map[string]any)

	if c, ok := voice["capUsd"].(float64); ok && c > config.MaxAICapUSD {
		t.Fatalf("runner sends capUsd %v from the stored config; the engine refuses above %v with ai_cap_invalid", c, config.MaxAICapUSD)
	}
}

func TestHandEditedInvalidCapabilitiesAreSentOffWithAReason(t *testing.T) {
	bad := []config.AICapability{
		{Mode: "key", Kind: "nope", Endpoint: "https://tts.example.com/v1"},
		{Mode: "key", Kind: "openai-compatible", Endpoint: "http://tts.example.com/v1"},
		{Mode: "key", Kind: "openai-compatible", Endpoint: "https://10.0.0.5/v1"},
		{Mode: "bogus"},
		{Mode: "cloud", CapUSD: -3},
	}
	for _, c := range bad {
		src := baseSource()
		c := c
		src.ai = func() (config.AISettings, error) { return config.AISettings{Voice: c}, nil }
		src.aiKey = func(string, string) (string, error) { return fakeKey("sk-v"), nil }
		voice := launchLine(t, src)["voice"].(map[string]any)
		if voice["mode"] != "off" || voice["reason"] != "ai_settings_invalid" || voice["provider"] != nil {
			t.Fatalf("%+v sent %v", c, voice)
		}
	}
}
