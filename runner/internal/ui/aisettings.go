package ui

import (
	"context"
	"errors"
	"fmt"
	"math"
	"strings"

	"github.com/ReelBolt/reelbolt/runner/internal/config"
	"github.com/ReelBolt/reelbolt/runner/internal/deviceapi"
	"github.com/ReelBolt/reelbolt/runner/internal/identity"
)

const (
	aiSignedOutMsg     = "Sign in to ReelBolt to use the ReelBolt cloud: Settings > This computer."
	aiExpiredMsg       = "This computer's sign-in to ReelBolt has expired. Sign in again: Settings > This computer."
	aiRevokedMsg       = "ReelBolt no longer accepts this computer. Sign in again: Settings > This computer."
	aiAccountReadMsg   = "Couldn't read your ReelBolt account. Check your internet connection and try again."
	aiUnknownCapMsg    = "That setting isn't available."
	aiNoTestMsg        = "This provider can't be tested from here. The first use confirms the key."
	aiCapSavedMsg      = "Saved. The editor uses it the next time it starts."
	aiCapKeyRemovedMsg = "The key was removed from this computer."
)

type AISettingsHost interface {
	Settings() (config.AISettings, error)
	Save(capability string, a config.AICapability) error
	Key(capability, host string) (string, error)
	SetKey(capability, key, host string) error
	DeleteKey(capability string) error
}

type shellAISettings struct{ secrets *identity.SecretStore }

func (h shellAISettings) Settings() (config.AISettings, error) {
	c, err := config.Load()
	if err != nil {
		return config.AISettings{}, err
	}
	return c.AI, nil
}

func (h shellAISettings) Save(capability string, a config.AICapability) error {
	_, err := config.Update(func(c *config.Config) error {
		return c.SetAI(capability, a)
	})
	return err
}

func (h shellAISettings) Key(capability, host string) (string, error) {
	k, err := h.secrets.Get(identity.AIKeyUser(capability))
	if errors.Is(err, identity.ErrNoSecret) {
		return "", nil
	}
	if err != nil {
		return "", err
	}
	bound, err := h.secrets.Get(identity.AIKeyHostUser(capability))
	if errors.Is(err, identity.ErrNoSecret) {
		return "", nil
	}
	if err != nil {
		return "", err
	}
	if bound != host {
		return "", nil
	}
	return k, nil
}

func (h shellAISettings) SetKey(capability, key, host string) error {
	if err := h.secrets.Set(identity.AIKeyHostUser(capability), host); err != nil {
		return err
	}
	if err := h.secrets.Set(identity.AIKeyUser(capability), key); err != nil {
		_ = h.secrets.Delete(identity.AIKeyHostUser(capability))
		return err
	}
	return nil
}

func (h shellAISettings) DeleteKey(capability string) error {
	err := h.secrets.Delete(identity.AIKeyUser(capability))
	if herr := h.secrets.Delete(identity.AIKeyHostUser(capability)); err == nil {
		err = herr
	}
	return err
}

func (a *App) aiSettings() AISettingsHost {
	if a.opts.AISettings != nil {
		return a.opts.AISettings
	}
	return shellAISettings{identity.NewSecretStore()}
}

type AICapabilityDoc struct {
	Mode        string   `json:"mode"`
	Kind        string   `json:"kind,omitempty"`
	Endpoint    string   `json:"endpoint,omitempty"`
	Model       string   `json:"model,omitempty"`
	CapUSD      float64  `json:"capUsd"`
	Kinds       []string `json:"kinds"`
	KeySaved    bool     `json:"keySaved"`
	KeyHint     string   `json:"keyHint,omitempty"`
	KeyError    string   `json:"keyError,omitempty"`
	CloudNotice string   `json:"cloudNotice,omitempty"`
}

type AISettingsDoc struct {
	Available bool            `json:"available"`
	SignedIn  bool            `json:"signedIn"`
	Voice     AICapabilityDoc `json:"voice"`
	Video     AICapabilityDoc `json:"video"`
	Image     AICapabilityDoc `json:"image"`
}

type AISettingsPatch struct {
	Capability string  `json:"capability"`
	Mode       string  `json:"mode"`
	Kind       string  `json:"kind"`
	Endpoint   string  `json:"endpoint"`
	Model      string  `json:"model"`
	CapUSD     float64 `json:"capUsd"`
	APIKey     string  `json:"apiKey,omitempty"`
}

type AISettingsResult struct {
	OK      bool          `json:"ok"`
	Message string        `json:"message,omitempty"`
	Doc     AISettingsDoc `json:"doc"`
}

type CloudAccountDoc struct {
	SignedIn        bool    `json:"signedIn"`
	OK              bool    `json:"ok"`
	Message         string  `json:"message,omitempty"`
	BillingEnabled  bool    `json:"billingEnabled"`
	PlanName        string  `json:"planName,omitempty"`
	BalanceCredits  float64 `json:"balanceCredits"`
	Voice           bool    `json:"voice"`
	VideoGeneration bool    `json:"videoGeneration"`
	ImageGeneration bool    `json:"imageGeneration"`
}

func (a *App) signInState() (signedIn, revoked bool) {
	d := a.shell.View().Device
	return d.Paired && !d.Revoked, d.Paired && d.Revoked
}

func (a *App) cloudNotice() string {
	signedIn, revoked := a.signInState()
	switch {
	case revoked:
		return aiRevokedMsg
	case !signedIn:
		return aiSignedOutMsg
	}
	return ""
}

func (a *App) capabilityDoc(h AISettingsHost, capability string, c config.AICapability) AICapabilityDoc {
	doc := AICapabilityDoc{
		Mode: c.ModeOrOff(), Kind: c.Kind, Endpoint: c.Endpoint, Model: c.Model,
		CapUSD: c.CapUSD, Kinds: config.AIKinds(capability),
	}
	if doc.Kind == "" && len(doc.Kinds) > 0 {
		doc.Kind = doc.Kinds[0]
	}
	if c.Kind != "" {
		key, err := h.Key(capability, c.KeyHost())
		doc.KeySaved = key != ""
		doc.KeyHint = keyHint(key)
		if err != nil {
			doc.KeyError = aiKeysReadMsg
		}
	}
	if doc.Mode == config.AIModeCloud {
		doc.CloudNotice = a.cloudNotice()
	}
	return doc
}

func (a *App) AISettings() AISettingsDoc {
	h := a.aiSettings()
	set, err := h.Settings()
	if err != nil {
		return AISettingsDoc{}
	}
	signedIn, _ := a.signInState()
	return AISettingsDoc{
		Available: true,
		SignedIn:  signedIn,
		Voice:     a.capabilityDoc(h, config.AICapVoice, set.Voice),
		Video:     a.capabilityDoc(h, config.AICapVideo, set.Video),
		Image:     a.capabilityDoc(h, config.AICapImage, set.Image),
	}
}

func aiEndpointMessage(err error) string {
	m := err.Error()
	switch {
	case strings.Contains(m, "provider is not"):
		return "Choose one of the listed providers."
	case strings.Contains(m, "mode must"):
		return "Choose off, your own key, or the ReelBolt cloud."
	case strings.Contains(m, "spend cap"):
		return fmt.Sprintf("The spend cap must be a dollar amount between 0 and %d. Use 0 for no cap.", int(config.MaxAICapUSD))
	case strings.Contains(m, "endpoint needs a host"):
		return "This provider needs an address, for example https://api.openai.com/v1."
	}
	return aiKeysEndpointMessage(err)
}

func (a *App) SaveAISettings(p AISettingsPatch) AISettingsResult {
	h := a.aiSettings()
	fail := func(msg string) AISettingsResult {
		return AISettingsResult{Message: msg, Doc: a.AISettings()}
	}
	if !validAICapability(p.Capability) {
		return fail(aiUnknownCapMsg)
	}
	prevSet, err := h.Settings()
	if err != nil {
		return fail(aiKeysUnavailable)
	}
	if math.IsNaN(p.CapUSD) || math.IsInf(p.CapUSD, 0) {
		return fail(aiEndpointMessage(errors.New("spend cap")))
	}
	next := config.AICapability{
		Mode: p.Mode, Kind: p.Kind, Endpoint: p.Endpoint, Model: p.Model, CapUSD: p.CapUSD,
	}
	check := &config.Config{}
	if err := check.SetAI(p.Capability, next); err != nil {
		return fail(aiEndpointMessage(err))
	}
	normalized := check.AI.For(p.Capability)
	key := strings.TrimSpace(p.APIKey)
	if len(key) > aiKeysMaxKeyBytes {
		return fail("That key is too long to be right. Paste it again.")
	}
	prev := prevSet.For(p.Capability)
	if err := h.Save(p.Capability, normalized); err != nil {
		return fail("Those settings couldn't be saved. Check the address and try again.")
	}
	host := normalized.KeyHost()
	if key != "" && normalized.Kind != "" {
		if err := h.SetKey(p.Capability, key, host); err != nil {
			_ = h.Save(p.Capability, prev)
			return fail(aiKeysStoreMsg)
		}
		return AISettingsResult{OK: true, Message: aiCapSavedMsg, Doc: a.AISettings()}
	}
	if prev.Kind != "" && prev.KeyHost() != host {
		if err := h.DeleteKey(p.Capability); err != nil {
			_ = h.Save(p.Capability, prev)
			return fail(aiKeysStoreMsg)
		}
		return AISettingsResult{OK: true, Message: aiKeysHostMsg, Doc: a.AISettings()}
	}
	return AISettingsResult{OK: true, Message: aiCapSavedMsg, Doc: a.AISettings()}
}

func (a *App) RemoveAICapabilityKey(capability string) AISettingsResult {
	if !validAICapability(capability) {
		return AISettingsResult{Message: aiUnknownCapMsg, Doc: a.AISettings()}
	}
	if err := a.aiSettings().DeleteKey(capability); err != nil {
		return AISettingsResult{Message: aiKeysStoreMsg, Doc: a.AISettings()}
	}
	return AISettingsResult{OK: true, Message: aiCapKeyRemovedMsg, Doc: a.AISettings()}
}

func (a *App) TestAICapability(ctx context.Context, capability string) AISettingsResult {
	h := a.aiSettings()
	fail := func(msg string) AISettingsResult {
		return AISettingsResult{Message: msg, Doc: a.AISettings()}
	}
	if !validAICapability(capability) {
		return fail(aiUnknownCapMsg)
	}
	set, err := h.Settings()
	if err != nil {
		return fail(aiKeysUnavailable)
	}
	c := set.For(capability)
	if c.ModeOrOff() != config.AIModeKey || c.Kind != "openai-compatible" {
		return fail(aiNoTestMsg)
	}
	key, err := h.Key(capability, c.KeyHost())
	if err != nil {
		return fail(aiKeysReadMsg)
	}
	if key == "" {
		return fail("Add the API key first.")
	}
	res := a.probeProvider(ctx, c.Endpoint, key)
	return AISettingsResult{OK: res.OK, Message: res.Message, Doc: a.AISettings()}
}

func (a *App) cloudClient() (*deviceapi.Client, error) {
	if a.opts.CloudClient != nil {
		return a.opts.CloudClient()
	}
	return a.shell.deviceClient()
}

func (a *App) CloudAccount(ctx context.Context) CloudAccountDoc {
	signedIn, revoked := a.signInState()
	switch {
	case revoked:
		return CloudAccountDoc{Message: aiRevokedMsg}
	case !signedIn:
		return CloudAccountDoc{Message: aiSignedOutMsg}
	}
	client, err := a.cloudClient()
	if err != nil {
		return CloudAccountDoc{SignedIn: true, Message: aiAccountReadMsg}
	}
	acct, err := client.CloudAccount(ctx)
	switch {
	case errors.Is(err, deviceapi.ErrNotConnected):
		return CloudAccountDoc{SignedIn: true, Message: aiExpiredMsg}
	case err != nil:
		return CloudAccountDoc{SignedIn: true, Message: aiAccountReadMsg}
	}
	return CloudAccountDoc{
		SignedIn: true, OK: true, BillingEnabled: acct.BillingEnabled,
		PlanName: acct.Plan.Name, BalanceCredits: acct.BalanceCredits,
		Voice: acct.Features.Voice, VideoGeneration: acct.Features.VideoGeneration,
		ImageGeneration: acct.Features.ImageGeneration,
	}
}

func validAICapability(capability string) bool {
	return capability == config.AICapVoice || capability == config.AICapVideo || capability == config.AICapImage
}
