package ui

import (
	"net/url"
	"sync"
)

type GuardAction int

const (
	GuardAllow GuardAction = iota
	GuardGoHome
)

type NavGuard struct {
	mu       sync.Mutex
	loads    int
	ownLoads int
	homeURL  string
}

func NewNavGuard(launchURL string) (*NavGuard, bool) {
	u, err := url.Parse(launchURL)
	if err != nil || !ValidEditorLaunchURL(launchURL) {
		return nil, false
	}
	next := u.Query().Get("next")
	if next == "" {
		next = editorPath
	}
	return &NavGuard{homeURL: u.Scheme + "://" + u.Host + next}, true
}

func (g *NavGuard) HomeURL() string { return g.homeURL }

func (g *NavGuard) OnLoadStarted() GuardAction {
	g.mu.Lock()
	defer g.mu.Unlock()
	g.loads++
	if g.loads == 1 {
		return GuardAllow
	}
	if g.ownLoads > 0 {
		g.ownLoads--
		return GuardAllow
	}
	g.ownLoads = 1
	return GuardGoHome
}
