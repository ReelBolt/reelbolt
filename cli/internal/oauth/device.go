package oauth

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/credstore"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const (
	deviceGrant         = "urn:ietf:params:oauth:grant-type:device_code"
	defaultPollInterval = 5
	slowDownStep        = 5 * time.Second
	defaultDeviceExpiry = 15 * time.Minute
)

type DeviceFlowSettings struct {
	Scope string
	Out   io.Writer
}

type deviceCode struct {
	DeviceCode              string `json:"device_code"`
	UserCode                string `json:"user_code"`
	VerificationURI         string `json:"verification_uri"`
	VerificationURIComplete string `json:"verification_uri_complete"`
	ExpiresIn               int    `json:"expires_in"`
	Interval                int    `json:"interval"`
}

func (c *Client) requestDeviceCode(ctx context.Context, scope string) (deviceCode, error) {
	status, body, err := c.post(ctx, "device/code", url.Values{"client_id": {credstore.ClientID}, "scope": {scope}})
	if err != nil {
		return deviceCode{}, err
	}
	if status != http.StatusOK {
		return deviceCode{}, typedServerError(status, body)
	}
	var code deviceCode
	if err := json.Unmarshal(body, &code); err != nil || code.DeviceCode == "" || code.UserCode == "" {
		return deviceCode{}, exitcode.New(exitcode.Unexpected, "device_response_invalid", "the server answered the device request with something unreadable")
	}
	return code, nil
}

func (c *Client) DeviceLogin(ctx context.Context, options DeviceFlowSettings) (Tokens, error) {
	code, err := c.requestDeviceCode(ctx, options.Scope)
	if err != nil {
		return Tokens{}, err
	}
	address := code.VerificationURIComplete
	if address == "" {
		address = code.VerificationURI
	}
	fmt.Fprintf(options.Out, "Open %s and enter the code %s to approve the sign-in.\n", address, code.UserCode)
	interval := time.Duration(code.Interval) * time.Second
	if code.Interval <= 0 {
		interval = defaultPollInterval * time.Second
	}
	expiry := time.Duration(code.ExpiresIn) * time.Second
	if expiry <= 0 {
		expiry = c.deviceExpiry()
	}
	var waited time.Duration
	for {
		if waited >= expiry {
			return Tokens{}, expiredDevice()
		}
		if err := c.sleep(ctx, interval); err != nil {
			return Tokens{}, exitcode.New(exitcode.Auth, "login_cancelled", "the sign-in was cancelled before it was approved")
		}
		waited += interval
		tokens, err := c.tokenRequest(ctx, url.Values{"grant_type": {deviceGrant}, "device_code": {code.DeviceCode}})
		if err == nil {
			return tokens, nil
		}
		if transientTokenError(err) {
			interval += slowDownStep
			continue
		}
		var refused *ServerError
		if !errors.As(err, &refused) {
			return Tokens{}, err
		}
		switch refused.Code {
		case "authorization_pending":
		case "slow_down":
			interval += slowDownStep
		case "access_denied":
			return Tokens{}, exitcode.New(exitcode.Auth, "access_denied", "the sign-in was denied in the browser")
		case "expired_token":
			return Tokens{}, expiredDevice()
		default:
			return Tokens{}, exitcode.New(exitcode.Auth, "device_login_failed", refused.Error())
		}
	}
}

func (c *Client) deviceExpiry() time.Duration {
	if c.DeviceExpiry > 0 {
		return c.DeviceExpiry
	}
	return defaultDeviceExpiry
}

func expiredDevice() error {
	return exitcode.New(exitcode.Auth, "device_code_expired", "the device code expired before it was approved; run reelbolt auth login --device again")
}

func transientTokenError(err error) bool {
	var typed *exitcode.Error
	if !errors.As(err, &typed) || typed == nil {
		return false
	}
	if typed.Code == "server_redirected" {
		return false
	}
	var refusal *ServerError
	if errors.As(err, &refusal) {
		return refusal.Status == http.StatusTooManyRequests || refusal.Status >= http.StatusInternalServerError
	}
	return typed.Exit == exitcode.Network
}
