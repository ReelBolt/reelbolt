package ui

import (
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

func imageSource(c config.AICapability, key string) aiLaunchSource {
	src := baseSource()
	src.ai = func() (config.AISettings, error) { return config.AISettings{Image: c}, nil }
	src.aiKey = func(capability, _ string) (string, error) {
		if capability != config.AICapImage {
			return "", nil
		}
		return key, nil
	}
	return src
}

func TestImageDocHasVoiceShape(t *testing.T) {
	src := imageSource(config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://img.example.com/v1", Model: "img-1", CapUSD: 3}, "test-not-a-key")

	image := launchLine(t, src)["image"].(map[string]any)

	provider := image["provider"].(map[string]any)
	if image["mode"] != "key" || image["capUsd"] != 3.0 || provider["kind"] != "openai-compatible" || provider["model"] != "img-1" || provider["apiKey"] != "test-not-a-key" || provider["endpoint"] != "https://img.example.com/v1" {
		t.Fatalf("image %v", image)
	}
}

func TestImageFalUsesDefaultEndpoint(t *testing.T) {
	src := imageSource(config.AICapability{Mode: "key", Kind: "fal", Model: "fal-ai/flux"}, "test-not-a-key")

	provider := launchLine(t, src)["image"].(map[string]any)["provider"].(map[string]any)

	if provider["endpoint"] != "https://queue.fal.run" || provider["kind"] != "fal" {
		t.Fatalf("provider %v", provider)
	}
}

func TestImageMissingKeyAndInvalidSettings(t *testing.T) {
	missing := launchLine(t, imageSource(config.AICapability{Mode: "key", Kind: "fal", Model: "m"}, ""))["image"].(map[string]any)
	if missing["reason"] != "ai_key_missing" || missing["provider"] != nil {
		t.Fatalf("missing %v", missing)
	}
	invalid := launchLine(t, imageSource(config.AICapability{Mode: "key", Kind: "minimax"}, "test-not-a-key"))["image"].(map[string]any)
	if invalid["mode"] != "off" || invalid["reason"] != "ai_settings_invalid" {
		t.Fatalf("invalid %v", invalid)
	}
	capped := launchLine(t, imageSource(config.AICapability{Mode: "key", Kind: "fal", Model: "m", CapUSD: 1001}, "test-not-a-key"))["image"].(map[string]any)
	if capped["reason"] != "ai_settings_invalid" {
		t.Fatalf("capped %v", capped)
	}
}

func TestImageCloudMode(t *testing.T) {
	image := launchLine(t, imageSource(config.AICapability{Mode: "cloud"}, ""))["image"].(map[string]any)
	if image["mode"] != "cloud" {
		t.Fatalf("image %v", image)
	}
}

func TestImageWithoutModelIsOffWithSettingsInvalid(t *testing.T) {
	for _, c := range []config.AICapability{
		{Mode: "key", Kind: "fal"},
		{Mode: "key", Kind: "openai-compatible", Endpoint: "https://img.example.com/v1", Model: " "},
	} {
		image := launchLine(t, imageSource(c, "test-not-a-key"))["image"].(map[string]any)
		if image["mode"] != "off" || image["reason"] != "ai_settings_invalid" || image["provider"] != nil {
			t.Fatalf("image %v", image)
		}
	}
}
