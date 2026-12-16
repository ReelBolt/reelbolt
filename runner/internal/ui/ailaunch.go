package ui

import (
	"encoding/json"
	"errors"
	"net"
	"net/http"
	"net/url"
	"path/filepath"
	"strings"

	"github.com/ReelBolt/reelbolt/runner/internal/cloudbroker"
	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
	"github.com/ReelBolt/reelbolt/runner/internal/identity"
)

const reasonKeyMissing = "ai_key_missing"

const reasonSettingsInvalid = "ai_settings_invalid"

const envAIConfigStdin = "REELBOLT_AI_CONFIG_STDIN"

type AITranscriptionDoc struct {
	Endpoint string `json:"endpoint"`
	Model    string `json:"model"`
	APIKey   string `json:"apiKey"`

	KeyUnavailable bool `json:"keyUnavailable,omitempty"`
}

type AIProviderDoc struct {
	Kind     string `json:"kind"`
	Endpoint string `json:"endpoint"`
	Model    string `json:"model"`
	APIKey   string `json:"apiKey"`
}

type AICapabilityLaunch struct {
	Mode           string         `json:"mode"`
	Provider       *AIProviderDoc `json:"provider"`
	CapUSD         *float64       `json:"capUsd"`
	KeyUnavailable bool           `json:"keyUnavailable,omitempty"`
	Reason         string         `json:"reason,omitempty"`
}

type AICloudDoc struct {
	BrokerURL   string `json:"brokerUrl"`
	BrokerToken string `json:"brokerToken"`
}

type AIConfigDoc struct {
	Transcription *AITranscriptionDoc `json:"transcription"`
	Voice         *AICapabilityLaunch `json:"voice"`
	Video         *AICapabilityLaunch `json:"video"`
	Image         *AICapabilityLaunch `json:"image"`
	Cloud         *AICloudDoc         `json:"cloud"`
}

func (d *AIConfigDoc) line() (string, error) {
	raw, err := json.Marshal(d)
	if err != nil {
		return "", err
	}
	if strings.ContainsAny(string(raw), "\n\r") {
		return "", errors.New("the AI settings could not be encoded on one line")
	}
	return string(raw) + "\n", nil
}

type aiLaunchSource struct {
	transcription    func() (config.Transcription, error)
	transcriptionKey func(host string) (string, error)
	ai               func() (config.AISettings, error)
	aiKey            func(capability, host string) (string, error)
	client           cloudbroker.ClientFunc
	upstream         *http.Client
}

func capabilityLaunch(src aiLaunchSource, capability string, c config.AICapability) *AICapabilityLaunch {
	if err := c.Validate(capability); err != nil {
		return &AICapabilityLaunch{Mode: config.AIModeOff, Reason: reasonSettingsInvalid}
	}
	var capUSD *float64
	if c.CapUSD > 0 {
		v := c.CapUSD
		capUSD = &v
	}
	switch c.ModeOrOff() {
	case config.AIModeCloud:
		return &AICapabilityLaunch{Mode: config.AIModeCloud}
	case config.AIModeKey:
		out := &AICapabilityLaunch{Mode: config.AIModeKey, CapUSD: capUSD}
		key, err := src.aiKey(capability, c.KeyHost())
		endpoint := c.Endpoint
		if endpoint == "" {
			endpoint = config.AIDefaultEndpoint(c.Kind)
		}
		if err != nil {
			out.KeyUnavailable = true
			return out
		}
		if !providerUsable(capability, c, endpoint, key) {
			out.Reason = reasonKeyMissing
			return out
		}
		out.Provider = &AIProviderDoc{Kind: c.Kind, Endpoint: endpoint, Model: c.Model, APIKey: key}
		return out
	}
	return nil
}

func providerUsable(capability string, c config.AICapability, endpoint, key string) bool {
	if strings.TrimSpace(endpoint) == "" {
		return false
	}
	if (capability == config.AICapVideo || capability == config.AICapImage) && strings.TrimSpace(c.Model) == "" {
		return false
	}
	if strings.TrimSpace(key) != "" {
		return true
	}
	return config.AIKindNeedsEndpoint(c.Kind) && endpointIsLoopback(endpoint)
}

func endpointIsLoopback(endpoint string) bool {
	u, err := url.Parse(strings.TrimSpace(endpoint))
	if err != nil {
		return false
	}
	host := u.Hostname()
	if strings.EqualFold(host, "localhost") {
		return true
	}
	ip := net.ParseIP(host)
	return ip != nil && ip.IsLoopback()
}

func buildAILaunch(src aiLaunchSource) TranscriptionLaunch {
	doc := &AIConfigDoc{}
	launch := TranscriptionLaunch{Config: doc}

	if set, err := src.transcription(); err == nil && strings.TrimSpace(set.Endpoint) != "" {
		k, kerr := src.transcriptionKey(config.EndpointHost(set.Endpoint))
		switch {
		case kerr != nil:
			launch.Env = append(launch.Env, envTranscriptionKeyUnavailable+"=1")
			doc.Transcription = &AITranscriptionDoc{Endpoint: set.Endpoint, Model: set.ModelOr(), KeyUnavailable: true}
		case k != "":
			doc.Transcription = &AITranscriptionDoc{Endpoint: set.Endpoint, Model: set.ModelOr(), APIKey: k}
		}
	}

	if set, err := src.ai(); err == nil {
		doc.Voice = capabilityLaunch(src, config.AICapVoice, set.Voice)
		doc.Video = capabilityLaunch(src, config.AICapVideo, set.Video)
		doc.Image = capabilityLaunch(src, config.AICapImage, set.Image)
	}

	if src.client != nil {
		if b, err := cloudbroker.Start(src.client, src.upstream); err == nil {
			doc.Cloud = &AICloudDoc{BrokerURL: b.URL(), BrokerToken: b.Token()}
			launch.Close = b.Close
		}
	}
	return launch
}

func defaultAILaunch() TranscriptionLaunch {
	keys := shellAIKeys{identity.NewSecretStore()}
	ai := shellAISettings{identity.NewSecretStore()}
	return buildAILaunch(aiLaunchSource{
		transcription:    keys.Settings,
		transcriptionKey: keys.Key,
		ai:               ai.Settings,
		aiKey:            ai.Key,
		client:           diskCloudClient,
	})
}

func diskCloudClient() (*deviceapi.Client, error) {
	path, err := config.Path()
	if err != nil {
		return nil, err
	}
	cfg, err := config.LoadFrom(path)
	if err != nil {
		return nil, err
	}
	if !cfg.IsPaired() || cfg.APIBaseURL == "" {
		return nil, errors.New("not paired")
	}
	origin, err := config.CheckAPIBase(cfg.APIBaseURL, cfg.DevGateways)
	if err != nil {
		return nil, err
	}
	return deviceapi.NewFromStore(origin, cfg.DeviceID, identity.Open(filepath.Dir(path), nil))
}
