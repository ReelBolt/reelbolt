package config

import "testing"

func TestImageCapabilityValidation(t *testing.T) {
	ok := AICapability{Mode: "key", Kind: "fal", Model: "fal-ai/flux", CapUSD: 1000}
	if err := ok.Validate(AICapImage); err != nil {
		t.Fatal(err)
	}
	if err := (AICapability{Mode: "key", Kind: "minimax"}).Validate(AICapImage); err == nil {
		t.Fatal("accepted video kind for image")
	}
	if err := (AICapability{Mode: "key", Kind: "openai-compatible"}).Validate(AICapImage); err == nil {
		t.Fatal("accepted openai-compatible without endpoint")
	}
	if err := (AICapability{Mode: "key", Kind: "fal", Model: "m", CapUSD: 1000.01}).Validate(AICapImage); err == nil {
		t.Fatal("accepted cap over 1000")
	}
}

func TestSetAIImage(t *testing.T) {
	var c Config
	if err := c.SetAI(AICapImage, AICapability{Mode: "key", Kind: "fal", Model: "m"}); err != nil {
		t.Fatal(err)
	}
	if c.AI.Image.Kind != "fal" || c.AI.For(AICapImage).Kind != "fal" || c.AI.Voice.Kind != "" {
		t.Fatalf("%+v", c.AI)
	}
}

func TestImageNeedsModelForBothKinds(t *testing.T) {
	for _, a := range []AICapability{
		{Mode: "key", Kind: "fal"},
		{Mode: "key", Kind: "fal", Model: "  "},
		{Mode: "key", Kind: "openai-compatible", Endpoint: "https://img.example.com/v1"},
	} {
		if err := a.Validate(AICapImage); err == nil {
			t.Fatalf("accepted %+v without a model", a)
		}
	}
}
