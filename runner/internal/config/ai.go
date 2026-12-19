package config

import (
	"fmt"
	"math"
	"strings"
	"unicode"
)

const (
	AIModeOff   = "off"
	AIModeKey   = "key"
	AIModeCloud = "cloud"

	AICapVoice = "voice"
	AICapVideo = "video"
	AICapImage = "image"

	MaxAICapUSD = 1000.0
)

var aiKinds = map[string][]string{
	AICapVoice: {"openai-compatible", "fish-audio"},
	AICapVideo: {"minimax", "higgsfield", "comfyui"},
	AICapImage: {"openai-compatible", "fal"},
}

var aiDefaultEndpoints = map[string]string{
	"fish-audio": "https://api.fish.audio",
	"minimax":    "https://api.minimax.io",
	"higgsfield": "https://api.higgsfield.ai",
	"fal":        "https://queue.fal.run",
}

func AIDefaultEndpoint(kind string) string { return aiDefaultEndpoints[kind] }

var aiKindsWithOwnEndpoint = map[string]bool{
	"openai-compatible": true,
	"comfyui":           true,
}

type AICapability struct {
	Mode     string  `json:"mode,omitempty"`
	Kind     string  `json:"kind,omitempty"`
	Endpoint string  `json:"endpoint,omitempty"`
	Model    string  `json:"model,omitempty"`
	CapUSD   float64 `json:"capUsd,omitempty"`
}

type AISettings struct {
	Voice AICapability `json:"voice"`
	Video AICapability `json:"video"`
	Image AICapability `json:"image"`
}

func AIKinds(capability string) []string {
	return append([]string(nil), aiKinds[capability]...)
}

func AIKindNeedsEndpoint(kind string) bool { return aiKindsWithOwnEndpoint[kind] }

func (a AICapability) ModeOrOff() string {
	if a.Mode == "" {
		return AIModeOff
	}
	return a.Mode
}

func (a AICapability) KeyHost() string {
	if h := EndpointHost(a.Endpoint); h != "" {
		return h
	}
	return a.Kind
}

func (s AISettings) For(capability string) AICapability {
	switch capability {
	case AICapVideo:
		return s.Video
	case AICapImage:
		return s.Image
	}
	return s.Voice
}

func (a AICapability) Validate(capability string) error {
	switch a.ModeOrOff() {
	case AIModeOff, AIModeCloud:
	case AIModeKey:
		if err := a.validateProvider(capability); err != nil {
			return err
		}
	default:
		return fmt.Errorf("mode must be off, key or cloud")
	}
	if math.IsNaN(a.CapUSD) || a.CapUSD < 0 || a.CapUSD > MaxAICapUSD {
		return fmt.Errorf("spend cap must be between 0 and %d dollars", int(MaxAICapUSD))
	}
	return nil
}

func (a AICapability) validateProvider(capability string) error {
	known := false
	for _, k := range aiKinds[capability] {
		if k == a.Kind {
			known = true
		}
	}
	if !known {
		return fmt.Errorf("provider is not one of %s", strings.Join(aiKinds[capability], ", "))
	}
	if strings.TrimSpace(a.Endpoint) != "" {
		if _, err := ParseTranscriptionEndpoint(a.Endpoint); err != nil {
			return err
		}
	} else if aiKindsWithOwnEndpoint[a.Kind] {
		return fmt.Errorf("endpoint needs a host")
	}
	if (capability == AICapVideo || capability == AICapImage) && strings.TrimSpace(a.Model) == "" {
		return fmt.Errorf("%s needs a model", capability)
	}
	if len(a.Model) > maxTranscriptionModelLen {
		return fmt.Errorf("model is longer than %d characters", maxTranscriptionModelLen)
	}
	for _, r := range a.Model {
		if unicode.IsControl(r) {
			return fmt.Errorf("model must not contain control characters")
		}
	}
	return nil
}

func normalizeAICapability(a AICapability) AICapability {
	a.Mode = strings.TrimSpace(a.Mode)
	a.Kind = strings.TrimSpace(a.Kind)
	a.Endpoint = strings.TrimRight(strings.TrimSpace(a.Endpoint), "/")
	if !aiKindsWithOwnEndpoint[a.Kind] {
		a.Endpoint = ""
	}
	a.Model = strings.TrimSpace(a.Model)
	a.CapUSD = math.Round(a.CapUSD*100) / 100
	return a
}

func (c *Config) SetAI(capability string, a AICapability) error {
	if capability != AICapVoice && capability != AICapVideo && capability != AICapImage {
		return fmt.Errorf("ai: unknown capability")
	}
	if a.CapUSD > 0 && math.Round(a.CapUSD*100)/100 == 0 {
		return fmt.Errorf("ai %s: spend cap rounds to zero; use 0 for no cap", capability)
	}
	a = normalizeAICapability(a)
	if err := a.Validate(capability); err != nil {
		return fmt.Errorf("ai %s: %w", capability, err)
	}
	switch capability {
	case AICapVideo:
		c.AI.Video = a
	case AICapImage:
		c.AI.Image = a
	default:
		c.AI.Voice = a
	}
	return nil
}
