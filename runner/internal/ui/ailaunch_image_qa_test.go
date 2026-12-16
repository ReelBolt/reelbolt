package ui

import (
	"encoding/json"
	"errors"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

func TestQAImageUnreadableStoreIsKeyUnavailable(t *testing.T) {
	src := imageSource(config.AICapability{Mode: "key", Kind: "fal", Model: "fal-ai/flux"}, "")
	src.aiKey = func(string, string) (string, error) { return "", errors.New("locked") }

	image := launchLine(t, src)["image"].(map[string]any)

	if image["keyUnavailable"] != true || image["provider"] != nil || image["reason"] != nil {
		t.Fatalf("image %v", image)
	}
}

func TestQAImageKeyLookupIsBoundToTheProviderHost(t *testing.T) {
	var askedHost string
	src := imageSource(config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://img.example.com/v1", Model: "m"}, "")
	src.aiKey = func(capability, host string) (string, error) {
		askedHost = host
		return fakeKey("sk-i"), nil
	}

	launchLine(t, src)

	if askedHost != "img.example.com" {
		t.Fatalf("asked host %q", askedHost)
	}
}

func TestQAImageKeyStaysOutOfEnvAndSettingsResponses(t *testing.T) {
	secret := fakeKey("sk-img")
	src := imageSource(config.AICapability{Mode: "key", Kind: "fal", Model: "fal-ai/flux"}, secret)
	launch := buildAILaunch(src)
	if strings.Contains(strings.Join(launch.Env, " "), secret) {
		t.Fatal("key in env")
	}

	app, mem := aiSettingsApp(t, false, nil)
	res := app.SaveAISettings(AISettingsPatch{Capability: "image", Mode: "key", Kind: "fal", Model: "fal-ai/flux", CapUSD: 4, APIKey: secret})
	if !res.OK || mem.keys["image"] != secret || mem.hosts["image"] != "fal" {
		t.Fatalf("got %+v hosts %v", res, mem.hosts)
	}
	raw, err := json.Marshal(res)
	if err != nil {
		t.Fatal(err)
	}
	doc, _ := json.Marshal(app.AISettings())
	if strings.Contains(string(raw), secret) || strings.Contains(string(doc), secret) || !res.Doc.Image.KeySaved {
		t.Fatalf("key leaked or not saved: %s", raw)
	}
}

func TestQAImageSettingsRefuseVideoKindAndMissingModel(t *testing.T) {
	app, _ := aiSettingsApp(t, false, nil)
	for _, p := range []AISettingsPatch{
		{Capability: "image", Mode: "key", Kind: "minimax", Model: "m"},
		{Capability: "image", Mode: "key", Kind: "fal"},
		{Capability: "image", Mode: "key", Kind: "openai-compatible", Endpoint: "http://img.example.com/v1", Model: "m"},
	} {
		if res := app.SaveAISettings(p); res.OK {
			t.Fatalf("accepted %+v", p)
		}
	}
}
