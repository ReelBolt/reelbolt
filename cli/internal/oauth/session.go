package oauth

import (
	"context"
	"errors"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/credstore"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const (
	expirySkew         = 60 * time.Second
	defaultLockTimeout = 30 * time.Second
	APIKeyEnv          = "REELBOLT_API_KEY"
)

type Session struct {
	Store       *credstore.Store
	Client      *Client
	Origin      string
	Getenv      func(string) string
	Now         func() time.Time
	LockTimeout time.Duration
}

type InstallResult struct {
	Where        string
	Replaced     bool
	RevokeFailed error
}

type LogoutResult struct {
	SignedIn             bool
	Method               string
	Revoked              bool
	RevokeError          error
	ServerGrantMayRemain bool
}

func (s *Session) now() time.Time {
	if s.Now != nil {
		return s.Now()
	}
	return time.Now()
}

func (s *Session) lockTimeout() time.Duration {
	if s.LockTimeout > 0 {
		return s.LockTimeout
	}
	return defaultLockTimeout
}

func (s *Session) EnvKey() string {
	if s.Getenv == nil {
		return ""
	}
	return s.Getenv(APIKeyEnv)
}

func notSignedIn() error {
	return exitcode.New(exitcode.Auth, "not_signed_in", "not signed in; run reelbolt auth login")
}

func loginRequired() error {
	return exitcode.New(exitcode.Auth, "login_required", "the sign-in expired or was revoked; run reelbolt auth login")
}

func RecordFromTokens(origin string, tokens Tokens, now time.Time) credstore.Record {
	return credstore.Record{
		Server:       origin,
		ClientID:     credstore.ClientID,
		Method:       credstore.MethodOAuth,
		AccessToken:  tokens.AccessToken,
		RefreshToken: tokens.RefreshToken,
		Scope:        tokens.Scope,
		ExpiresAt:    now.Add(time.Duration(tokens.ExpiresIn) * time.Second).UTC(),
	}
}

func (s *Session) fresh(record credstore.Record) bool {
	return record.Method != credstore.MethodOAuth || s.now().Add(expirySkew).Before(record.ExpiresAt)
}

func (s *Session) Token(ctx context.Context) (string, error) {
	if key := s.EnvKey(); key != "" {
		return key, nil
	}
	record, _, err := s.Store.Load(s.Origin)
	if errors.Is(err, credstore.ErrNotFound) {
		return "", notSignedIn()
	}
	if err != nil {
		return "", err
	}
	if s.fresh(record) {
		return record.AccessToken, nil
	}
	return s.refresh(ctx)
}

func (s *Session) refresh(ctx context.Context) (string, error) {
	release, err := s.Store.Lock(ctx, s.lockTimeout())
	if err != nil {
		return "", err
	}
	defer release()
	record, _, err := s.Store.Load(s.Origin)
	if errors.Is(err, credstore.ErrNotFound) {
		return "", notSignedIn()
	}
	if err != nil {
		return "", err
	}
	if s.fresh(record) {
		return record.AccessToken, nil
	}
	return s.exchange(ctx, record)
}

func (s *Session) ForceRefresh(ctx context.Context) (string, bool, error) {
	release, err := s.Store.Lock(ctx, s.lockTimeout())
	if err != nil {
		return "", false, err
	}
	defer release()
	record, _, err := s.Store.Load(s.Origin)
	if errors.Is(err, credstore.ErrNotFound) {
		return "", false, notSignedIn()
	}
	if err != nil {
		return "", false, err
	}
	if record.Method != credstore.MethodOAuth || record.RefreshToken == "" {
		return record.AccessToken, false, nil
	}
	token, err := s.exchange(ctx, record)
	if err != nil {
		return "", false, err
	}
	return token, true, nil
}

func (s *Session) exchange(ctx context.Context, record credstore.Record) (string, error) {
	tokens, err := s.Client.Refresh(ctx, record.RefreshToken)
	if err != nil {
		var refused *ServerError
		if errors.As(err, &refused) && refused.Code == "invalid_grant" {
			_ = s.Store.Delete(s.Origin)
			return "", loginRequired()
		}
		return "", err
	}
	next := RecordFromTokens(s.Origin, tokens, s.now())
	if next.Scope == "" {
		next.Scope = record.Scope
	}
	if next.RefreshToken == "" {
		next.RefreshToken = record.RefreshToken
	}
	if _, err := s.Store.Save(next); err != nil {
		return "", err
	}
	return next.AccessToken, nil
}

func (s *Session) Current() (credstore.Record, string, error) {
	record, where, err := s.Store.Load(s.Origin)
	if errors.Is(err, credstore.ErrNotFound) {
		return credstore.Record{}, "", notSignedIn()
	}
	return record, where, err
}

func (s *Session) Install(ctx context.Context, record credstore.Record) (InstallResult, error) {
	release, err := s.Store.Lock(ctx, s.lockTimeout())
	if err != nil {
		return InstallResult{}, err
	}
	defer release()
	previous, _, loadErr := s.Store.Load(s.Origin)
	record.Server = s.Origin
	where, err := s.Store.Save(record)
	if err != nil {
		return InstallResult{}, err
	}
	result := InstallResult{Where: where}
	if loadErr == nil && previous.Method == credstore.MethodOAuth && previous.RefreshToken != "" {
		result.Replaced = true
		result.RevokeFailed = s.Client.Revoke(ctx, previous.RefreshToken)
	}
	return result, nil
}

func (s *Session) Logout(ctx context.Context) (LogoutResult, error) {
	release, err := s.Store.Lock(ctx, s.lockTimeout())
	if err != nil {
		return LogoutResult{}, err
	}
	defer release()
	record, _, loadErr := s.Store.Load(s.Origin)
	if errors.Is(loadErr, credstore.ErrNotFound) {
		return LogoutResult{}, nil
	}
	if loadErr != nil {
		result := LogoutResult{SignedIn: true, ServerGrantMayRemain: true}
		return result, s.Store.Delete(s.Origin)
	}
	result := LogoutResult{SignedIn: true, Method: record.Method}
	if record.Method == credstore.MethodOAuth {
		result.RevokeError = s.Client.Revoke(ctx, record.RefreshToken)
		result.Revoked = result.RevokeError == nil
		result.ServerGrantMayRemain = result.RevokeError != nil
	} else {
		result.ServerGrantMayRemain = true
	}
	if err := s.Store.Delete(s.Origin); err != nil {
		return result, err
	}
	return result, nil
}
