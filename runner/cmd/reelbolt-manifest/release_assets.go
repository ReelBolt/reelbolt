package main

import (
	"errors"
	"fmt"
	"io"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"

	"github.com/ReelBolt/reelbolt/runner/internal/update"
)

// checkReleaseDownloadBase accepts the GitHub release root, and for a
// non-release dry run also a loopback root with the same path.
func checkReleaseDownloadBase(raw string, release bool) error {
	if raw == update.GitHubReleaseBase {
		return nil
	}
	u, err := url.Parse(raw)
	if err == nil && !release && u.Scheme == "http" && isLoopbackHost(u.Hostname()) &&
		strings.HasSuffix(u.Path, "/ReelBolt/reelbolt/releases/download") {
		return nil
	}
	return fmt.Errorf("-release-download-base %q must be %s (a loopback copy of that path is accepted only without -release)",
		raw, update.GitHubReleaseBase)
}

// releaseAsset is one file a release publishes and the manifest entry it
// becomes. Names lists the accepted file names, first match wins.
type releaseAsset struct {
	key   string
	names []string
}

func expectedReleaseAssets(version string) []releaseAsset {
	return []releaseAsset{
		{key: "linux/amd64/" + update.FormatDaemonBundle, names: []string{"reelbolt-runner-" + version + "-linux-amd64.tar.gz"}},
		{key: "linux/amd64/" + update.FormatDesktopBundle, names: []string{"reelbolt-runner-desktop_" + version + "_linux-amd64.tar.gz"}},
		{key: "windows/amd64/" + update.FormatMSI, names: []string{
			"reelbolt-runner-" + version + "-windows-amd64.msi",
			"reelbolt-runner-" + version + "-windows-amd64-unsigned.msi",
		}},
	}
}

// cmdAssembleRelease writes the manifest of a GitHub release from the
// directory its assets were collected in.
func cmdAssembleRelease(args []string, stdout io.Writer) error {
	var (
		dir, version, channel, urlBase, outPath, minSup, notes, published string
		rollout                                                           int
		skip                                                              artifactList
	)
	fs := newFlagSet("assemble-release",
		"Write manifest.json from a directory of release assets.\n\n"+
			"Every asset a release-updating runner applies must be in -dir: the Linux daemon\n"+
			"bundle, the Linux desktop bundle and the Windows MSI. A missing one is an error.", stdout)
	fs.StringVar(&dir, "dir", "", "the directory holding the release assets (required)")
	fs.StringVar(&version, "version", "", "the release version (required)")
	fs.StringVar(&channel, "channel", "", "stable or beta (required)")
	fs.IntVar(&rollout, "rollout-percent", 100, "how much of the fleet this is offered to, 0-100")
	fs.StringVar(&urlBase, "url-base", "", "where the assets are downloaded from, e.g. "+update.GitHubReleaseBase+"/runner/v1.4.2 (required)")
	fs.StringVar(&outPath, "out", "manifest.json", "where to write the manifest document")
	fs.StringVar(&minSup, "min-supported", "", "the oldest version the platform still supports")
	fs.StringVar(&published, "published-at", "", "RFC 3339 timestamp; default is now, UTC")
	fs.StringVar(&notes, "notes", "", "free text shown to a user who asks what changed")
	fs.Var(&skip, "skip", "os/arch/format to leave out on purpose, repeatable")
	if err := fs.Parse(args); err != nil {
		return err
	}
	if strings.TrimSpace(dir) == "" {
		return errors.New("-dir is required")
	}
	if strings.TrimSpace(version) == "" {
		return errors.New("-version is required")
	}
	skipped := map[string]bool{}
	for _, k := range skip {
		skipped[strings.TrimSpace(k)] = true
	}
	forward := []string{
		"-version", version, "-channel", channel, "-rollout-percent", strconv.Itoa(rollout),
		"-url-base", urlBase, "-out", outPath,
	}
	if minSup != "" {
		forward = append(forward, "-min-supported", minSup)
	}
	if published != "" {
		forward = append(forward, "-published-at", published)
	}
	if notes != "" {
		forward = append(forward, "-notes", notes)
	}
	var missing []string
	for _, a := range expectedReleaseAssets(version) {
		if skipped[a.key] {
			continue
		}
		found := ""
		for _, name := range a.names {
			if info, err := os.Stat(filepath.Join(dir, name)); err == nil && info.Mode().IsRegular() {
				found = filepath.Join(dir, name)
				break
			}
		}
		if found == "" {
			missing = append(missing, a.key+" ("+strings.Join(a.names, " or ")+")")
			continue
		}
		forward = append(forward, "-artifact", a.key+"="+found)
	}
	if len(missing) > 0 {
		return fmt.Errorf("%s is missing release assets: %s", dir, strings.Join(missing, "; "))
	}
	return cmdAssemble(forward, stdout)
}
