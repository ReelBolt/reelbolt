package engine

import (
	"context"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/hex"
	"net/http"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const (
	IdentityHeader   = "X-ReelBolt-Engine"
	ChallengeHeader  = "X-ReelBolt-Challenge"
	VersionHeader    = "X-ReelBolt-Engine-Version"
	identityPath     = "/api/public/v1/openapi.json"
	challengeByteLen = 32
)

func Answer(token, nonce string) string {
	mac := hmac.New(sha256.New, []byte(token))
	mac.Write([]byte(nonce))
	return hex.EncodeToString(mac.Sum(nil))
}

func Confirm(ctx context.Context, handshake Handshake) error {
	_, err := Identify(ctx, handshake)
	return err
}

func Identify(ctx context.Context, handshake Handshake) (string, error) {
	unconfirmed := exitcode.New(exitcode.Unavailable, "ENGINE_IDENTITY_UNCONFIRMED", "the process behind the engine handshake did not prove it is the ReelBolt engine; no token was sent")
	raw := make([]byte, challengeByteLen)
	if _, err := rand.Read(raw); err != nil {
		return "", unconfirmed
	}
	nonce := base64.RawURLEncoding.EncodeToString(raw)
	client := &http.Client{
		Timeout:       3 * time.Second,
		Transport:     &http.Transport{Proxy: nil},
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
	}
	request, err := http.NewRequestWithContext(ctx, http.MethodGet, handshake.URL+identityPath, nil)
	if err != nil {
		return "", unconfirmed
	}
	request.Header.Set(ChallengeHeader, nonce)
	response, err := client.Do(request)
	if err != nil {
		return "", unconfirmed
	}
	response.Body.Close()
	if subtle.ConstantTimeCompare([]byte(response.Header.Get(IdentityHeader)), []byte(Answer(handshake.Token, nonce))) != 1 {
		return "", unconfirmed
	}
	return response.Header.Get(VersionHeader), nil
}
