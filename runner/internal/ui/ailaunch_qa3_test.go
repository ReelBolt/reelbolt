package ui

import (
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

func TestQAOneInvalidCapabilityLeavesTheOtherUsable(t *testing.T) {
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{
			Voice: config.AICapability{Mode: "key", Kind: "nope", Endpoint: "https://tts.example.com/v1"},
			Video: config.AICapability{Mode: "key", Kind: "minimax", Model: "video-01", CapUSD: 5},
		}, nil
	}
	src.aiKey = func(string, string) (string, error) { return fakeKey("sk-v"), nil }

	doc := launchLine(t, src)
	voice := doc["voice"].(map[string]any)
	video := doc["video"].(map[string]any)

	if voice["mode"] != "off" || voice["reason"] != "ai_settings_invalid" {
		t.Fatalf("voice %v", voice)
	}
	prov, _ := video["provider"].(map[string]any)
	if video["mode"] != "key" || video["reason"] != nil || video["keyUnavailable"] != nil || prov == nil || prov["model"] != "video-01" || video["capUsd"] != 5.0 {
		t.Fatalf("an invalid voice setting changed video: %v", video)
	}
}

func TestQAHandEditedMissingEndpointOrVideoModelIsSentAsInvalidSettingsNotAsAnUnreadableKey(t *testing.T) {
	for _, c := range []struct {
		capability string
		setting    config.AICapability
	}{
		{"voice", config.AICapability{Mode: "key", Kind: "openai-compatible"}},
		{"video", config.AICapability{Mode: "key", Kind: "comfyui", Endpoint: "http://127.0.0.1:8188"}},
		{"video", config.AICapability{Mode: "key", Kind: "minimax"}},
	} {
		src := baseSource()
		c := c
		src.ai = func() (config.AISettings, error) {
			if c.capability == "video" {
				return config.AISettings{Video: c.setting}, nil
			}
			return config.AISettings{Voice: c.setting}, nil
		}
		src.aiKey = func(string, string) (string, error) { return fakeKey("sk"), nil }

		got := launchLine(t, src)[c.capability].(map[string]any)

		if got["mode"] != "off" || got["reason"] != "ai_settings_invalid" || got["keyUnavailable"] != nil || got["provider"] != nil {
			t.Errorf("%s %+v sent %v", c.capability, c.setting, got)
		}
	}
}
