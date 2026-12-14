#!/bin/sh
# Tests for the update-policy stamp checks in package.sh. Every case is decided
# before any packaging tool runs.
set -u
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT INT TERM
. "$here/pe-fixture.sh"
fail=0
. "$here/fonts-required.sh"
make_fonts() {
	mkdir -p "$1/fonts/captions"
	for f in $REQUIRED_FONTS $REQUIRED_FONT_LICENSES; do echo "$f" >"$1/fonts/$f"; done
}

make_dist() {
	d=$work/$1
	mkdir -p "$d"
	for f in reelbolt-runner.exe reelbolt-runner-desktop.exe reelbolt-engine.exe; do write_pe "$d/$f" 3 14; done
	for f in ffmpeg.exe ffprobe.exe THIRD_PARTY_NOTICES.md; do echo x >"$d/$f"; done
	mkdir -p "$d/editor-ui/editor/local" "$d/editor-ui/_next"
	echo '<html>' >"$d/editor-ui/editor/local/index.html"
	make_fonts "$d"
	echo licence >"$d/ENGINE_LICENSE.txt"
	(cd "$d" && { sha256sum reelbolt-engine.exe ENGINE_LICENSE.txt; find editor-ui fonts -type f | sort | xargs sha256sum; } >PAYLOAD.sha256)
	[ -z "${2:-}" ] || echo "authenticode-policy=$2" >"$d/.update-policy"
}
make_dist unsigned unsigned-release
make_dist strict strict
make_dist nostamp ""

expect_refused() {
	name=$1
	dist=$2
	shift 2
	if msg=$(env "$@" sh "$here/package.sh" --version 1.2.3 --dist "$work/$dist" --out "$work/out" 2>&1); then
		echo "FAIL $name: accepted"
		fail=1
		return
	fi
	case "$msg" in
	*"update policy"*) echo "ok   $name" ;;
	*) echo "FAIL $name: refused for another reason: $msg"; fail=1 ;;
	esac
}



for backend in pfx trusted-signing; do
	if msg=$(sh "$here/package.sh" --version 1.2.3 --dist "$work/unsigned" --out "$work/out" --signing $backend 2>&1); then
		echo "FAIL unsigned-option dist accepted for $backend"; fail=1
	else
		case "$msg" in *"update policy 'unsigned-release'"*) echo "ok   unsigned-option dist refused for $backend" ;; *) echo "FAIL $backend: $msg"; fail=1 ;; esac
	fi
	if msg=$(sh "$here/package.sh" --version 1.2.3 --dist "$work/nostamp" --out "$work/out" --signing $backend 2>&1); then
		echo "FAIL dist without a stamp accepted for $backend"; fail=1
	else
		case "$msg" in *"update policy 'unknown'"*) echo "ok   dist without a stamp refused for $backend" ;; *) echo "FAIL $backend nostamp: $msg"; fail=1 ;; esac
	fi
done
expect_code() {
	name=$1
	code=$2
	shift 2
	if msg=$(sh "$here/package.sh" "$@" 2>&1); then
		echo "FAIL $name: accepted"
		fail=1
		return
	fi
	case "$msg" in
	*"$code"*) echo "ok   $name" ;;
	*) echo "FAIL $name: expected $code, got: $msg"; fail=1 ;;
	esac
}
make_dist noengine unsigned-release
rm "$work/noengine/reelbolt-engine.exe"
make_dist noui unsigned-release
rm -r "$work/noui/editor-ui"
make_dist nosums unsigned-release
rm "$work/nosums/PAYLOAD.sha256"
make_dist nofonts unsigned-release
rm -r "$work/nofonts/fonts"
expect_code "dist without the fonts" PAYLOAD_MISSING --version 1.2.3 --dist "$work/nofonts" --out "$work/out"
make_dist nolicence unsigned-release
rm "$work/nolicence/ENGINE_LICENSE.txt"
expect_code "dist without the engine licence" PAYLOAD_MISSING --version 1.2.3 --dist "$work/nolicence" --out "$work/out"
make_dist tampered unsigned-release
echo tampered >>"$work/tampered/reelbolt-engine.exe"
expect_code "dist without the engine" PAYLOAD_MISSING --version 1.2.3 --dist "$work/noengine" --out "$work/out"
expect_code "dist without the editor UI" PAYLOAD_MISSING --version 1.2.3 --dist "$work/noui" --out "$work/out"
expect_code "dist without the checksum list" PAYLOAD_MISSING --version 1.2.3 --dist "$work/nosums" --out "$work/out"
expect_code "dist with a changed engine" PAYLOAD_INVALID --version 1.2.3 --dist "$work/tampered" --out "$work/out"
expect_code "arm64" WINDOWS_ARM64_UNSUPPORTED --version 1.2.3 --dist "$work/unsigned" --out "$work/out" --arch arm64
expect_code "unknown arch" WINDOWS_ARCH_UNSUPPORTED --version 1.2.3 --dist "$work/unsigned" --out "$work/out" --arch x86
make_dist strictpayload strict
expect_code "signing with an unsigned engine" ENGINE_SIGNING_UNSUPPORTED --version 1.2.3 --dist "$work/strictpayload" --out "$work/out" --signing pfx
expect_refused "option set but dist built strict" strict RUNNER_UNSIGNED_UPDATE=1
expect_refused "option set but dist has no stamp" nostamp RUNNER_UNSIGNED_UPDATE=1

exit "$fail"
