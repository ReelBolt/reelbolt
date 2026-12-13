#!/bin/sh
# Tests for the RUNNER_UNSIGNED_UPDATE guard in build-binaries.sh. Every case is
# refused before any compiler runs.
set -u
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT INT TERM
fail=0

expect_refused() {
	name=$1
	shift
	if msg=$(env "$@" sh "$here/build-binaries.sh" --version 1.2.3 --out "$out" 2>&1); then
		echo "FAIL $name: accepted"
		fail=1
		return
	fi
	echo "ok   $name: ${msg##*
}"
}

expect_refused "with a signing backend" RUNNER_UNSIGNED_UPDATE=1 TAGS=release SIGNING=pfx
expect_refused "with pfx credentials" RUNNER_UNSIGNED_UPDATE=1 TAGS=release WINDOWS_SIGNING_PFX_BASE64=x
expect_refused "with a signing token" RUNNER_UNSIGNED_UPDATE=1 TAGS=release AZURE_TRUSTED_SIGNING_TOKEN=x
expect_refused "without the release tag" RUNNER_UNSIGNED_UPDATE=1 TAGS=
expect_refused "with a value other than 1" RUNNER_UNSIGNED_UPDATE=yes TAGS=release
expect_refused "with a value of true" RUNNER_UNSIGNED_UPDATE=true TAGS=release
expect_refused "with a tag list around release" RUNNER_UNSIGNED_UPDATE=1 "TAGS=foo release"
expect_refused "with LDFLAGS already setting the policy" RUNNER_UNSIGNED_UPDATE=1 TAGS=release "LDFLAGS=-X x/update.authenticodePolicy=unsigned-release"
expect_refused "with LDFLAGS setting the policy and no option" "LDFLAGS=-X x/update.authenticodePolicy=unsigned-release"

for arch_case in "arm64:WINDOWS_ARM64_UNSUPPORTED" "x86:WINDOWS_ARCH_UNSUPPORTED"; do
	if msg=$(sh "$here/build-binaries.sh" --version 1.2.3 --out "$out" --arch "${arch_case%%:*}" 2>&1); then
		echo "FAIL --arch ${arch_case%%:*} accepted"
		fail=1
	else
		case "$msg" in *"${arch_case#*:}"*) echo "ok   --arch ${arch_case%%:*} refused" ;; *) echo "FAIL --arch ${arch_case%%:*}: $msg"; fail=1 ;; esac
	fi
done

if grep -q 'RUNNER_UNSIGNED_UPDATE' "$here/run-in-container.sh" && grep -q 'LDFLAGS TAGS' "$here/run-in-container.sh"; then
	echo "ok   run-in-container.sh forwards the build options"
else
	echo "FAIL run-in-container.sh does not forward RUNNER_UNSIGNED_UPDATE, LDFLAGS and TAGS"
	fail=1
fi

if msg=$(env RUNNER_UNSIGNED_UPDATE=1 TAGS=release SIGNING=pfx sh "$here/build-binaries.sh" --version 1.2.3 --out "$out" 2>&1) || [ -e "$out/.update-policy" ]; then
	echo "FAIL a refused build left an update policy stamp"
	fail=1
else
	echo "ok   a refused build writes no stamp"
fi

exit "$fail"
