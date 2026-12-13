package update

import (
	"errors"
	"fmt"
	"net/http"
	"net/url"
	"path"
	"strings"
)

// ReleaseDownloadBase turns on updates from the project's GitHub releases. It
// is stamped at link time and nowhere else:
//
//	-X github.com/ReelBolt/reelbolt/runner/internal/update.ReleaseDownloadBase=https://github.com/ReelBolt/reelbolt/releases/download
//
// Empty, the default, leaves the update host, the formats and the install
// detection exactly as they are without it.
var ReleaseDownloadBase = ""

// GitHubReleaseBase is the value a published build is stamped with.
const GitHubReleaseBase = "https://github.com/ReelBolt/reelbolt/releases/download"

// GitHubReleasesPage is where a person downloads a release by hand.
const GitHubReleasesPage = "https://github.com/ReelBolt/reelbolt/releases"

const (
	githubHost              = "github.com"
	githubContentSuffix     = ".githubusercontent.com"
	githubReleasePathPrefix = "/ReelBolt/reelbolt/releases/download/"
	manifestTagPrefix       = "runner-update-"
	maxReleaseRedirects     = 5
)

// ErrTooManyRedirects is returned when a download is redirected more often than
// a release asset ever is.
var ErrTooManyRedirects = errors.New("update: too many redirects")

// ReleasesEnabled reports whether this build updates from GitHub releases.
func ReleasesEnabled() bool { return strings.TrimSpace(ReleaseDownloadBase) != "" }

// ManifestTag is the rolling release tag that holds a channel's manifest.
func ManifestTag(channel string) string { return manifestTagPrefix + channel }

func (h *Host) releaseMode() bool { return strings.TrimSpace(h.ReleaseBase) != "" }

func (h *Host) releaseManifestURL(channel string) (string, error) {
	base := strings.TrimRight(strings.TrimSpace(h.ReleaseBase), "/")
	raw := base + "/" + ManifestTag(channel) + "/manifest.json"
	u, err := url.Parse(raw)
	if err != nil {
		return "", fmt.Errorf("update: release base %q: %w", base, err)
	}
	if err := h.checkReleaseURL(u); err != nil {
		return "", err
	}
	return u.String(), nil
}

// checkReleaseURL admits only release assets of this repository on github.com.
// A non-release build also admits a loopback or named development host, with
// the same path rule, so the update path can be exercised without the network.
func (h *Host) checkReleaseURL(u *url.URL) error {
	if err := checkReleasePath(u); err != nil {
		return err
	}
	host := u.Hostname()
	if u.Scheme == "https" && strings.EqualFold(host, githubHost) && (u.Port() == "" || u.Port() == "443") {
		return nil
	}
	if (u.Scheme == "https" || u.Scheme == "http") && (isLoopbackHost(host) || h.isDevHost(u.Host)) {
		if devHostAllowed {
			return nil
		}
		return fmt.Errorf("%w: %q is a development host, which a release build refuses", ErrHostNotAllowed, u.Redacted())
	}
	return fmt.Errorf("%w: %q is not a release asset on https://%s", ErrHostNotAllowed, u.Redacted(), githubHost)
}

func checkReleasePath(u *url.URL) error {
	switch {
	case u.User != nil:
		return fmt.Errorf("%w: %q carries user information", ErrHostNotAllowed, u.Redacted())
	case u.Opaque != "" || u.RawQuery != "" || u.Fragment != "" || u.RawPath != "":
		return fmt.Errorf("%w: %q is not a plain asset path", ErrHostNotAllowed, u.Redacted())
	case path.Clean(u.Path) != u.Path || strings.Contains(u.Path, ".."):
		return fmt.Errorf("%w: %q is not a clean path", ErrHostNotAllowed, u.Redacted())
	case !strings.HasPrefix(u.Path, githubReleasePathPrefix) || len(u.Path) == len(githubReleasePathPrefix):
		return fmt.Errorf("%w: %q is not under %s", ErrHostNotAllowed, u.Redacted(), githubReleasePathPrefix)
	}
	return nil
}

// checkRedirect follows a release download only to GitHub's own hosts, over
// https, a bounded number of times.
func (h *Host) checkRedirect(req *http.Request, via []*http.Request) error {
	if len(via) >= maxReleaseRedirects {
		return fmt.Errorf("%w: more than %d", ErrTooManyRedirects, maxReleaseRedirects)
	}
	return h.checkRedirectTarget(req.URL)
}

func (h *Host) checkRedirectTarget(u *url.URL) error {
	host := strings.ToLower(u.Hostname())
	if u.User != nil {
		return fmt.Errorf("%w: a redirect to %q carries user information", ErrHostNotAllowed, u.Redacted())
	}
	if u.Scheme == "https" && (u.Port() == "" || u.Port() == "443") &&
		(host == githubHost || strings.HasSuffix(host, githubContentSuffix)) {
		return nil
	}
	if devHostAllowed && (u.Scheme == "https" || u.Scheme == "http") && (isLoopbackHost(host) || h.isDevHost(u.Host)) {
		return nil
	}
	return fmt.Errorf("%w: a redirect to %q is not a GitHub download host", ErrHostNotAllowed, u.Redacted())
}
