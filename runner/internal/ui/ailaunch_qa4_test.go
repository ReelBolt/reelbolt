package ui

import (
	"errors"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

func TestQA4MissingSavedKeyKeepsKeyModeWithAKeyMissingReason(t *testing.T) {
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Voice: config.AICapability{Mode: "key", Kind: "fish-audio"}}, nil
	}

	voice := launchLine(t, src)["voice"].(map[string]any)

	if voice["mode"] != "key" || voice["provider"] != nil || voice["keyUnavailable"] != nil || voice["reason"] != "ai_key_missing" {
		t.Fatalf("voice %v", voice)
	}
}

func TestQA4UnreadableCredentialStoreStillSendsKeyUnavailable(t *testing.T) {
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Voice: config.AICapability{Mode: "key", Kind: "fish-audio"}}, nil
	}
	src.aiKey = func(string, string) (string, error) { return "", errors.New("keyring locked") }

	voice := launchLine(t, src)["voice"].(map[string]any)

	if voice["mode"] != "key" || voice["provider"] != nil || voice["keyUnavailable"] != true || voice["reason"] != nil {
		t.Fatalf("voice %v", voice)
	}
}

func TestQA4SpacesOnlyVideoModelIsSentOffWithSettingsInvalid(t *testing.T) {
	if err := (config.AICapability{Mode: "key", Kind: "minimax", Model: "   "}).Validate(config.AICapVideo); err == nil {
		t.Fatal("Validate accepted a spaces-only video model")
	}
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Video: config.AICapability{Mode: "key", Kind: "minimax", Model: " \t "}}, nil
	}
	src.aiKey = func(string, string) (string, error) { return fakeKey("sk"), nil }

	video := launchLine(t, src)["video"].(map[string]any)

	if video["mode"] != "off" || video["reason"] != "ai_settings_invalid" || video["provider"] != nil || video["keyUnavailable"] != nil {
		t.Fatalf("video %v", video)
	}
}
