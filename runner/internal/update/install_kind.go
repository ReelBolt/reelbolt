package update

import (
	"fmt"
	"os"
	"path/filepath"
	"strings"
)

// InstallKind is how a release-updating build was installed. It is empty when
// ReleaseDownloadBase is not stamped.
type InstallKind string

// The installations a release-updating build recognises.
const (
	KindMSI            InstallKind = "msi"
	KindDaemonBundle   InstallKind = "linux-bundle"
	KindDesktopBundle  InstallKind = "linux-desktop-bundle"
	KindPackageManaged InstallKind = "package-managed"
	KindAppImage       InstallKind = "appimage"
	KindPortable       InstallKind = "portable"
	KindUnmarked       InstallKind = "unmarked"
)

// BundleMarker is the file the packaging writes into the root of a Linux
// bundle archive. Its first line is BundleMarkerDaemon or BundleMarkerDesktop.
const (
	BundleMarker        = ".reelbolt-bundle"
	BundleMarkerDaemon  = "daemon"
	BundleMarkerDesktop = "desktop"
)

// MSIInstallDir is where the per-user MSI installs, below %LOCALAPPDATA%.
var MSIInstallDir = filepath.Join("ReelBolt", "Runner")

// SelfUpdating reports whether the installation replaces itself.
func (k InstallKind) SelfUpdating() bool {
	switch k {
	case KindMSI, KindDaemonBundle, KindDesktopBundle:
		return true
	}
	return false
}

// Format is the only manifest format this installation applies.
func (k InstallKind) Format() string {
	switch k {
	case KindMSI:
		return FormatMSI
	case KindDaemonBundle:
		return FormatDaemonBundle
	case KindDesktopBundle:
		return FormatDesktopBundle
	}
	return ""
}

func (k InstallKind) mainExecutable() string {
	switch k {
	case KindDaemonBundle:
		return "reelbolt-runner"
	case KindDesktopBundle:
		return "reelbolt-runner-desktop"
	}
	return ""
}

// notice is what a person is told when this installation does not update
// itself.
func (k InstallKind) notice(version string) string {
	why := map[InstallKind]string{
		KindPackageManaged: "it was installed by the system package manager; upgrade it with the package manager or the new .deb",
		KindAppImage:       "AppImage builds are not published; install the Linux bundle or the .deb",
		KindPortable:       "it is not the installed MSI; run the new installer",
		KindUnmarked:       "it is a standalone binary, not one of the release bundles; download the new bundle",
	}[k]
	if why == "" {
		why = "this installation cannot replace itself"
	}
	return fmt.Sprintf("ReelBolt runner %s is available at %s. This copy does not update itself: %s.",
		version, GitHubReleasesPage, why)
}

// DetectReleaseInstall classifies an installation for a release-updating
// build. exe is the resolved executable, localAppData is %LOCALAPPDATA% on
// Windows and appImage is $APPIMAGE on Linux.
func DetectReleaseInstall(exe, goos, localAppData, appImage string) Install {
	dir := filepath.Dir(exe)
	in := Install{Path: exe, Root: dir}
	switch goos {
	case OSWindows:
		in.Kind = KindPortable
		if strings.TrimSpace(localAppData) != "" && samePath(dir, filepath.Join(localAppData, MSIInstallDir)) {
			in.Kind = KindMSI
		}
	case OSLinux:
		switch {
		case strings.TrimSpace(appImage) != "":
			in.Kind, in.AppImage, in.Path = KindAppImage, true, appImage
		case isPackageManaged(exe):
			in.Kind, in.Managed = KindPackageManaged, true
		default:
			in.Kind = readBundleMarker(dir)
		}
	default:
		in.Kind = KindUnmarked
	}
	return in
}

func readBundleMarker(dir string) InstallKind {
	info, err := os.Lstat(filepath.Join(dir, BundleMarker))
	if err != nil || !info.Mode().IsRegular() || info.Size() > 256 {
		return KindUnmarked
	}
	raw, err := os.ReadFile(filepath.Join(dir, BundleMarker))
	if err != nil {
		return KindUnmarked
	}
	first, _, _ := strings.Cut(strings.TrimSpace(string(raw)), "\n")
	switch strings.TrimSpace(first) {
	case BundleMarkerDaemon:
		return KindDaemonBundle
	case BundleMarkerDesktop:
		return KindDesktopBundle
	}
	return KindUnmarked
}

func samePath(a, b string) bool {
	clean := func(p string) string {
		return strings.TrimRight(strings.ReplaceAll(filepath.Clean(p), "\\", "/"), "/")
	}
	return strings.EqualFold(clean(a), clean(b))
}

// releaseFormats is the format preference of a release-updating installation.
// A self-updating kind gets exactly its own format; any other kind is offered
// every format, only so the check can say which release exists.
func releaseFormats(kind InstallKind, goos string) ([]string, bool) {
	if f := kind.Format(); f != "" {
		return []string{f}, true
	}
	switch goos {
	case OSWindows:
		return []string{FormatMSI, FormatExe}, false
	case OSLinux:
		return []string{FormatDaemonBundle, FormatDesktopBundle, FormatDeb, FormatTarGz, FormatAppImage}, false
	}
	return nil, false
}
