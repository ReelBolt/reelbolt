package config

import "testing"

func TestSetAIEmptiesEndpointForDefaultEndpointKinds(t *testing.T) {
	for _, tc := range []struct {
		capability string
		kind       string
	}{
		{AICapImage, "fal"},
		{AICapVideo, "minimax"},
		{AICapVideo, "higgsfield"},
		{AICapVoice, "fish-audio"},
	} {
		var c Config
		in := AICapability{Mode: AIModeKey, Kind: tc.kind, Endpoint: "https://stale.example.com/v1"}
		if tc.capability == AICapVideo || tc.capability == AICapImage {
			in.Model = "m"
		}
		if err := c.SetAI(tc.capability, in); err != nil {
			t.Fatalf("%s: %v", tc.kind, err)
		}
		got := c.AI.For(tc.capability)
		if got.Endpoint != "" {
			t.Fatalf("%s kept a stale endpoint %q", tc.kind, got.Endpoint)
		}
		if got.KeyHost() != tc.kind {
			t.Fatalf("%s key host %q, want %q", tc.kind, got.KeyHost(), tc.kind)
		}
	}
}

func TestSetAIKeepsEndpointForOwnEndpointKinds(t *testing.T) {
	var c Config
	if err := c.SetAI(AICapVoice, AICapability{Mode: AIModeKey, Kind: "openai-compatible", Endpoint: "https://api.example.com/v1"}); err != nil {
		t.Fatal(err)
	}
	if c.AI.Voice.Endpoint != "https://api.example.com/v1" {
		t.Fatalf("own-endpoint kind lost its address: %q", c.AI.Voice.Endpoint)
	}
}

func TestSetAICapRefusesSubCentPositiveValue(t *testing.T) {
	var c Config
	if err := c.SetAI(AICapVoice, AICapability{Mode: AIModeKey, Kind: "openai-compatible", Endpoint: "https://x.example/v1", CapUSD: 0.001}); err == nil {
		t.Fatal("a positive cap that rounds to zero was stored as a no-cap")
	}
	if err := c.SetAI(AICapVoice, AICapability{Mode: AIModeKey, Kind: "openai-compatible", Endpoint: "https://x.example/v1"}); err != nil {
		t.Fatalf("an exact zero cap (no cap) was refused: %v", err)
	}
	if c.AI.Voice.CapUSD != 0 {
		t.Fatalf("no-cap stored as %v", c.AI.Voice.CapUSD)
	}
}
