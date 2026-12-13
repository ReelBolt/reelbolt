package update

// authenticodePolicy is stamped at link time and nowhere else:
//
//	-X github.com/ReelBolt/reelbolt/runner/internal/update.authenticodePolicy=unsigned-release
//
// Empty, and every value other than PolicyUnsignedRelease, means strict: a
// Windows executable or installer must pass WinVerifyTrust before it is applied.
// No environment variable, configuration file or manifest field is read here.
var authenticodePolicy = ""

// PolicyUnsignedRelease is the one link-time value that skips the Authenticode
// check, for a release that is published without a code-signing certificate.
const PolicyUnsignedRelease = "unsigned-release"

// AuthenticodeSkippedNotice is the fixed sentence shown wherever the runner
// reports that the Authenticode check is off.
const AuthenticodeSkippedNotice = "authenticode: skipped (unsigned release build)"

func skipAuthenticode(policy string, releaseBuild bool, goos string, format string) bool {
	if policy != PolicyUnsignedRelease || !releaseBuild || goos != OSWindows {
		return false
	}
	return format == FormatExe || format == FormatMSI
}

// AuthenticodeSkipped reports whether this build was linked to skip the
// Authenticode check. It is true only in a release build stamped with
// PolicyUnsignedRelease.
func AuthenticodeSkipped() bool {
	return authenticodePolicy == PolicyUnsignedRelease && releaseBuild
}

// AuthenticodeStatus is the one-line fact "version" and "status" print.
func AuthenticodeStatus() string {
	if AuthenticodeSkipped() {
		return AuthenticodeSkippedNotice
	}
	return "authenticode: required"
}

func (u *Updater) authenticodeSkippedFor(a Artifact) bool {
	return skipAuthenticode(authenticodePolicy, releaseBuild, u.Platform.GOOS, a.Format)
}

func (u *Updater) logAuthenticodeSkipped(a Artifact) {
	u.logf("update: %s for %s; the manifest signature and SHA-256 were still verified", AuthenticodeSkippedNotice, a.Format)
}
