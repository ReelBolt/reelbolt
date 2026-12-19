package ui

import (
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"github.com/ReelBolt/reelbolt/runner/internal/cloudbroker"
	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
)

func fakeKey(prefix string) string { return prefix + strings.Repeat("a", 20) }

func baseSource() aiLaunchSource {
	return aiLaunchSource{
		transcription:    func() (config.Transcription, error) { return config.Transcription{}, nil },
		transcriptionKey: func(string) (string, error) { return "", nil },
		ai:               func() (config.AISettings, error) { return config.AISettings{}, nil },
		aiKey:            func(string, string) (string, error) { return "", nil },
	}
}

func TestLaunchDocWithNothingConfiguredIsAllNull(t *testing.T) {
	launch := buildAILaunch(baseSource())
	line, err := launch.Config.line()
	if err != nil {
		t.Fatal(err)
	}
	if line != `{"transcription":null,"voice":null,"video":null,"image":null,"cloud":null}`+"\n" {
		t.Fatalf("got %q", line)
	}
}

func TestLaunchDocCarriesKeysAndCapsPerCapability(t *testing.T) {
	src := baseSource()
	src.transcription = func() (config.Transcription, error) {
		return config.Transcription{Endpoint: "https://api.example.com/v1"}, nil
	}
	src.transcriptionKey = func(host string) (string, error) {
		if host != "api.example.com" {
			t.Fatalf("host %q", host)
		}
		return fakeKey("sk-t"), nil
	}
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{
			Voice: config.AICapability{Mode: "key", Kind: "openai-compatible", Endpoint: "https://tts.example.com/v1", Model: "tts-1", CapUSD: 1.5},
			Video: config.AICapability{Mode: "cloud", CapUSD: 9},
		}, nil
	}
	src.aiKey = func(capability, host string) (string, error) {
		if capability != "voice" || host != "tts.example.com" {
			t.Fatalf("key lookup %q %q", capability, host)
		}
		return fakeKey("sk-v"), nil
	}
	launch := buildAILaunch(src)
	var got map[string]any
	line, _ := launch.Config.line()
	if err := json.Unmarshal([]byte(line), &got); err != nil {
		t.Fatal(err)
	}
	voice := got["voice"].(map[string]any)
	prov := voice["provider"].(map[string]any)
	if voice["mode"] != "key" || voice["capUsd"] != 1.5 || prov["kind"] != "openai-compatible" || prov["apiKey"] != fakeKey("sk-v") || prov["model"] != "tts-1" {
		t.Fatalf("voice %v", voice)
	}
	video := got["video"].(map[string]any)
	if video["mode"] != "cloud" || video["provider"] != nil || video["capUsd"] != nil {
		t.Fatalf("video %v", video)
	}
	if tr := got["transcription"].(map[string]any); tr["apiKey"] != fakeKey("sk-t") || tr["model"] != "whisper-1" {
		t.Fatalf("transcription %v", tr)
	}
}

func TestLaunchDocFlagsUnreadableKeysWithoutBlocking(t *testing.T) {
	src := baseSource()
	src.transcription = func() (config.Transcription, error) {
		return config.Transcription{Endpoint: "https://api.example.com/v1"}, nil
	}
	src.transcriptionKey = func(string) (string, error) { return "", errors.New("locked") }
	src.ai = func() (config.AISettings, error) {
		return config.AISettings{Voice: config.AICapability{Mode: "key", Kind: "fish-audio"}}, nil
	}
	src.aiKey = func(string, string) (string, error) { return "", errors.New("locked") }
	launch := buildAILaunch(src)
	if len(launch.Env) != 1 || launch.Env[0] != envTranscriptionKeyUnavailable+"=1" {
		t.Fatalf("env %v", launch.Env)
	}
	if launch.Config.Transcription == nil || !launch.Config.Transcription.KeyUnavailable || launch.Config.Transcription.APIKey != "" || launch.Config.Voice == nil || !launch.Config.Voice.KeyUnavailable || launch.Config.Voice.Provider != nil {
		t.Fatalf("doc %+v", launch.Config.Voice)
	}
}

func TestLaunchStartsBrokerAndClosesIt(t *testing.T) {
	hosted := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, _ = io.WriteString(w, `{"plan":{"id":"p","name":"Pro"}}`)
	}))
	defer hosted.Close()
	src := baseSource()
	src.client = func() (*deviceapi.Client, error) { return nil, errors.New("not paired") }
	signedOut := buildAILaunch(src)
	if signedOut.Config.Cloud == nil || signedOut.Close == nil {
		t.Fatal("no broker for a signed-out computer")
	}
	req, _ := http.NewRequestWithContext(t.Context(), http.MethodGet, signedOut.Config.Cloud.BrokerURL+"/api/v1/device/cloud/account", nil)
	req.Header.Set("Authorization", "Bearer "+signedOut.Config.Cloud.BrokerToken)
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	body, _ := io.ReadAll(resp.Body)
	_ = resp.Body.Close()
	signedOut.Close()
	if resp.StatusCode != http.StatusUnauthorized || !strings.Contains(string(body), cloudbroker.CodeNotSignedIn) {
		t.Fatalf("got %d %s", resp.StatusCode, body)
	}
	src.client = func() (*deviceapi.Client, error) { return deviceapi.New(hosted.URL, "d1", make([]byte, 64)), nil }
	launch := buildAILaunch(src)
	cloud := launch.Config.Cloud
	if cloud == nil || !strings.HasPrefix(cloud.BrokerURL, "http://127.0.0.1:") || cloud.BrokerToken == "" || launch.Close == nil {
		t.Fatalf("cloud %+v", cloud)
	}
	launch.Close()
	probe, _ := http.NewRequestWithContext(t.Context(), http.MethodGet, cloud.BrokerURL+"/api/v1/device/cloud/account", nil)
	if resp, err := http.DefaultClient.Do(probe); err == nil {
		resp.Body.Close()
		t.Fatal("broker still answering after Close")
	}
}

func TestEngineHandsTheAIConfigOnStdinNeverInTheEnvironment(t *testing.T) {
	cfg := fakeEngineConfig(t, "aiconfig")
	closed := 0
	cfg.EnvFunc = func() TranscriptionLaunch {
		return TranscriptionLaunch{
			Config: &AIConfigDoc{
				Voice: &AICapabilityLaunch{Mode: "key", Provider: &AIProviderDoc{Kind: "fish-audio", APIKey: fakeKey("sk-v")}},
				Cloud: &AICloudDoc{BrokerURL: "http://127.0.0.1:9", BrokerToken: fakeKey("brk-")},
			},
			Close: func() { closed++ },
		}
	}
	e := NewEngine(cfg)
	if err := e.Start(t.Context()); err != nil {
		t.Fatal(err)
	}
	tok, _ := e.Token()
	leak, line, _ := strings.Cut(tok, "|")
	if leak != "no" {
		t.Fatal("a secret reached the child environment")
	}
	var doc AIConfigDoc
	if err := json.Unmarshal([]byte(line), &doc); err != nil || doc.Voice.Provider.APIKey != fakeKey("sk-v") || doc.Cloud.BrokerToken != fakeKey("brk-") {
		t.Fatalf("child read %q (%v)", line, err)
	}
	e.Stop()
	if closed != 1 {
		t.Fatalf("launch closed %d times", closed)
	}
}
