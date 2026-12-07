package auth

import (
	"errors"
	"strings"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/config"
	"github.com/ReelBolt/reelbolt/services"
)

type fakeInvites struct {
	codes map[string]int
}

func (f *fakeInvites) Usable(code string, _ time.Time) (bool, error) {
	return f.codes[strings.ToUpper(strings.TrimSpace(code))] > 0, nil
}

func (f *fakeInvites) Consume(code string, _ time.Time) (bool, error) {
	key := strings.ToUpper(strings.TrimSpace(code))
	if f.codes[key] <= 0 {
		return false, nil
	}
	f.codes[key]--
	return true, nil
}

func withInviteOnly(t *testing.T, codes map[string]int) *fakeInvites {
	t.Helper()
	old := signupInvites
	invites := &fakeInvites{codes: codes}
	signupInvites = invites
	config.Cfg.SignupInviteOnly = true
	t.Cleanup(func() { signupInvites = old })
	return invites
}

func signupBodyWithCode(email, code string) string {
	return strings.Replace(signupBody(email), `"acceptTerms"`, `"inviteCode":"`+code+`","acceptTerms"`, 1)
}

func TestSignupInviteOnly_RefusesWithoutAValidCode(t *testing.T) {
	h := setup(t, true)
	withInviteOnly(t, map[string]int{"GOOD-CODE": 1})

	for _, body := range []string{signupBody("a@example.com"), signupBodyWithCode("a@example.com", "WRONG")} {
		rec := post(handleSignup, body)
		if rec.Code != 403 || !strings.Contains(rec.Body.String(), "invite_required") {
			t.Fatalf("got %d %s", rec.Code, rec.Body)
		}
	}
	if len(h.store.users) != 0 {
		t.Fatal("no account may be created without a valid invite")
	}
}

func TestSignupInviteOnly_ValidCodeCreatesTheAccountAndIsUsedUp(t *testing.T) {
	h := setup(t, true)
	invites := withInviteOnly(t, map[string]int{"GOOD-CODE": 1})

	if rec := post(handleSignup, signupBodyWithCode("a@example.com", " good-code ")); rec.Code != 202 {
		t.Fatalf("got %d %s", rec.Code, rec.Body)
	}
	if len(h.store.users) != 1 || invites.codes["GOOD-CODE"] != 0 {
		t.Fatalf("users=%d remaining=%d", len(h.store.users), invites.codes["GOOD-CODE"])
	}
	if rec := postFrom(handleSignup, signupBodyWithCode("b@example.com", "GOOD-CODE"), "198.51.100.9"); rec.Code != 403 {
		t.Fatalf("a used-up code got %d", rec.Code)
	}
}

func TestSignupInviteOnly_ExistingAddressDoesNotBurnTheCode(t *testing.T) {
	h := setup(t, true)
	invites := withInviteOnly(t, map[string]int{"GOOD-CODE": 2})

	post(handleSignup, signupBodyWithCode("a@example.com", "GOOD-CODE"))
	post(handleSignup, signupBodyWithCode("a@example.com", "GOOD-CODE"))
	if len(h.store.users) != 1 || invites.codes["GOOD-CODE"] != 1 {
		t.Fatalf("users=%d remaining=%d", len(h.store.users), invites.codes["GOOD-CODE"])
	}
}

func TestSignupInviteOnly_OffLeavesSignupUnchanged(t *testing.T) {
	setup(t, true)
	config.Cfg.SignupInviteOnly = false
	if rec := post(handleSignup, signupBody("a@example.com")); rec.Code != 202 {
		t.Fatalf("got %d", rec.Code)
	}
}

func TestHashSignupInviteCodeMatchesTheAdminSide(t *testing.T) {
	got := services.HashSignupInviteCode("abcd-efgh-jkmn")
	if len(got) != 64 || got != services.HashSignupInviteCode(" ABCD-EFGH-JKMN ") {
		t.Fatalf("hash %q must be 64 hex characters and ignore case and spaces", got)
	}
}

func TestSignupInviteOnly_TeamInviteTokenStillNeedsAPlatformCodeAndPassesAbuseChecks(t *testing.T) {
	h := setup(t, true)
	invites := withInviteOnly(t, map[string]int{"GOOD-CODE": 1})
	config.Cfg.AbuseBlockDisposable = true
	config.Cfg.OpenBetaEnabled = true

	body := func(email, code string) string {
		return strings.Replace(signupBodyWithCode(email, code), `"acceptTerms"`, `"inviteToken":"tok","acceptTerms"`, 1)
	}
	if rec := post(handleSignup, body("a@example.com", "")); rec.Code != 403 {
		t.Fatalf("without a platform code got %d %s", rec.Code, rec.Body)
	}
	if rec := post(handleSignup, body("bot@mailinator.com", "GOOD-CODE")); rec.Code != 400 {
		t.Fatalf("disposable address through a team invite got %d", rec.Code)
	}
	if invites.codes["GOOD-CODE"] != 1 || len(h.store.users) != 0 {
		t.Fatalf("nothing may be consumed or created: %d users, %d codes", len(h.store.users), invites.codes["GOOD-CODE"])
	}
}

func TestSignupInviteOnly_AFailedRegisterGivesTheCodeBack(t *testing.T) {
	h := setup(t, true)
	invites := withInviteOnly(t, map[string]int{"GOOD-CODE": 1})
	h.store.registerErr = errors.New("boom")

	if rec := post(handleSignup, signupBodyWithCode("a@example.com", "GOOD-CODE")); rec.Code != 500 {
		t.Fatalf("got %d %s", rec.Code, rec.Body)
	}
	if invites.codes["GOOD-CODE"] != 1 {
		t.Fatalf("a signup that created nothing must not burn the code (remaining=%d)", invites.codes["GOOD-CODE"])
	}
}

func TestSignupInviteOnly_AFailedTeamInviteSignupGivesTheCodeBack(t *testing.T) {
	e := newInviteEnv(t)
	invites := withInviteOnly(t, map[string]int{"GOOD-CODE": 5})
	withCode := func(email, tok string) string {
		return strings.Replace(inviteSignupBody(email, tok), `"acceptTerms"`, `"inviteCode":"GOOD-CODE","acceptTerms"`, 1)
	}

	for name, body := range map[string]string{
		"email mismatch": withCode("other@example.com", e.token),
		"unknown token":  withCode("new@example.com", "garbage"),
	} {
		if rec := e.do("POST", "/api/v1/auth/signup", body, ""); rec.Code < 400 {
			t.Fatalf("%s must be refused, got %d", name, rec.Code)
		}
		if invites.codes["GOOD-CODE"] != 5 {
			t.Fatalf("%s burned the platform code (remaining=%d)", name, invites.codes["GOOD-CODE"])
		}
	}

	if rec := e.do("POST", "/api/v1/auth/signup", withCode("new@example.com", e.token), ""); rec.Code >= 400 {
		t.Fatalf("a good signup got %d %s", rec.Code, rec.Body)
	}
	if invites.codes["GOOD-CODE"] != 4 {
		t.Fatalf("a successful signup uses exactly one code (remaining=%d)", invites.codes["GOOD-CODE"])
	}
}

type racedInvites struct{ fakeInvites }

func (r *racedInvites) Consume(string, time.Time) (bool, error) { return false, nil }

func TestSignupInviteOnly_ACodeLostBetweenCheckAndRegisterCreatesNoAccount(t *testing.T) {
	h := setup(t, true)
	old := signupInvites
	signupInvites = &racedInvites{fakeInvites{codes: map[string]int{"GOOD-CODE": 1}}}
	config.Cfg.SignupInviteOnly = true
	t.Cleanup(func() { signupInvites = old })

	rec := post(handleSignup, signupBodyWithCode("a@example.com", "GOOD-CODE"))
	if rec.Code != 403 || !strings.Contains(rec.Body.String(), "invite_required") {
		t.Fatalf("got %d %s", rec.Code, rec.Body)
	}
	if len(h.store.users) != 0 {
		t.Fatal("no account may exist when the code could not be used")
	}
}
