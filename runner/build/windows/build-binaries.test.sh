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

exit "$fail"
