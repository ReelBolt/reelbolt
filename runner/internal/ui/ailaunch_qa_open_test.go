package ui

import (
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

func TestQAMissingSavedKeyIsNotReportedAsAnUnreadableCredentialStore(t *testing.T) {
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Voice: config.AICapability{Mode: "key", Kind: "fish-audio"}}, nil
	}
	src.aiKey = func(string, string) (string, error) { return "", nil }

	voice := launchLine(t, src)["voice"].(map[string]any)

	if voice["keyUnavailable"] == true {
		t.Fatalf("no key is saved, yet the runner sends keyUnavailable, so the engine (AiAccess.cs:118) says it could not read the saved key from the credential store instead of 'Add a voice key' (AiAccess.cs:119): %v", voice)
	}
}

func TestQAWhitespaceVideoModelIsSentAsInvalidSettingsNotAsAnUnreadableKey(t *testing.T) {
	src := baseSource()
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Video: config.AICapability{Mode: "key", Kind: "minimax", Model: "   "}}, nil
	}
	src.aiKey = func(string, string) (string, error) { return fakeKey("sk"), nil }

	video := launchLine(t, src)["video"].(map[string]any)

	if video["mode"] != "off" || video["reason"] != "ai_settings_invalid" || video["keyUnavailable"] == true || video["provider"] != nil {
		t.Fatalf("a video model of only spaces must be sent as mode off with reason ai_settings_invalid, got %v", video)
	}
}
