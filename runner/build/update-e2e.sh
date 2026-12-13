#!/usr/bin/env bash
# End-to-end check of the release self-update on Linux, offline.
#
#   runner/build/update-e2e.sh [--keep]
#
# Builds the real reelbolt-runner at 1.0.0 (A) and 1.1.0 (B) stamped with a
# throwaway Ed25519 key and a loopback release root, packages both as daemon
# bundles with stub ffmpeg/ffprobe, serves B and a signed manifest on
# 127.0.0.1, installs A from its archive and runs "update --apply". It asserts
# that a tampered manifest and a tampered archive are refused, that the update
# lands B, and that "update --rollback" brings A back. Needs go, python3, tar.
set -euo pipefail

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
runner=$(CDPATH='' cd -- "$here/.." && pwd)
keep=0
[ "${1:-}" = "--keep" ] && keep=1

work=$(mktemp -d)
server_pid=""
cleanup() {
	[ -n "$server_pid" ] && kill "$server_pid" 2>/dev/null || true
	if [ "$keep" = 1 ]; then echo "update-e2e: kept $work"; else rm -rf "$work"; fi
}
trap cleanup EXIT INT TERM

fail() {
	echo "update-e2e: FAIL: $*" >&2
	exit 1
}
step() { echo "update-e2e: $*"; }

arch=$(go env GOARCH)
port=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')
origin="http://127.0.0.1:$port"
release_base="$origin/ReelBolt/reelbolt/releases/download"
serve="$work/serve"
mkdir -p "$serve" "$work/bin" "$work/home"

GOPATH=$(go env GOPATH) GOMODCACHE=$(go env GOMODCACHE) GOCACHE=$(go env GOCACHE)
export GOPATH GOMODCACHE GOCACHE
export HOME="$work/home" XDG_CONFIG_HOME="$work/home/config" XDG_CACHE_HOME="$work/home/cache"
export GOFLAGS="${GOFLAGS:--buildvcs=false}"

step "build the manifest tool and a throwaway release key"
(cd "$runner" && go build -o "$work/bin/reelbolt-manifest" ./cmd/reelbolt-manifest)
manifest_tool="$work/bin/reelbolt-manifest"
"$manifest_tool" gen-key -out "$work/release.key" -id e2e >"$work/gen-key.txt"
stamp=$(sed -n 's/^ *RUNNER_RELEASE_PUBLIC_KEY_CURRENT = //p' "$work/gen-key.txt")
[ -n "$stamp" ] || fail "gen-key printed no public key"

build_version() {
	local version=$1 dist="$work/dist-$1"
	mkdir -p "$dist"
	local ldflags
	ldflags=$("$manifest_tool" ldflags -version "$version" -current-key "$stamp" \
		-release-download-base "$release_base" -telemetry-endpoint none | sed -n 's/^ldflags=//p')
	[ -n "$ldflags" ] || fail "no ldflags for $version"
	(cd "$runner" && go build -trimpath -ldflags "$ldflags" -o "$dist/reelbolt-runner" ./cmd/reelbolt-runner)
	printf '#!/bin/sh\necho stub ffmpeg %s\n' "$version" >"$dist/ffmpeg"
	printf '#!/bin/sh\necho stub ffprobe %s\n' "$version" >"$dist/ffprobe"
	chmod 0755 "$dist/ffmpeg" "$dist/ffprobe"
	"$here/package.sh" --target "linux/$arch" --version "$version" --dist "$dist" --out "$work/out-$version" --formats archive >/dev/null
}

step "build A (1.0.0) and B (1.1.0)"
build_version 1.0.0
build_version 1.1.0
archive_a="$work/out-1.0.0/reelbolt-runner-1.0.0-linux-$arch.tar.gz"
archive_b="$work/out-1.1.0/reelbolt-runner-1.1.0-linux-$arch.tar.gz"
[ -f "$archive_a" ] && [ -f "$archive_b" ] || fail "package.sh produced no archive"
grep -q '/.reelbolt-bundle$' <<<"$(tar -tzf "$archive_b")" || fail "the archive carries no bundle marker"

step "install A from its archive"
install="$work/install"
mkdir -p "$install"
tar -xzf "$archive_a" -C "$install" --strip-components=1
echo "my file" >"$install/user-file.txt"
runner_bin="$install/reelbolt-runner"
grep -q 1.0.0 <<<"$("$runner_bin" version)" || fail "A does not report 1.0.0"

asset_dir="$serve/ReelBolt/reelbolt/releases/download/runner/v1.1.0"
manifest_dir="$serve/ReelBolt/reelbolt/releases/download/runner-update-stable"
mkdir -p "$asset_dir" "$manifest_dir"
cp "$archive_b" "$asset_dir/"
if [ "$arch" = amd64 ]; then
	"$manifest_tool" assemble-release -dir "$asset_dir" -version 1.1.0 -channel stable \
		-url-base "$release_base/runner/v1.1.0" -out "$work/manifest.json" \
		-skip "linux/amd64/linux-desktop-bundle" -skip "windows/amd64/msi" >/dev/null
else
	"$manifest_tool" assemble -version 1.1.0 -channel stable -rollout-percent 100 \
		-url-base "$release_base/runner/v1.1.0" -out "$work/manifest.json" \
		-artifact "linux/$arch/linux-bundle=$archive_b" >/dev/null
fi
"$manifest_tool" sign -manifest "$work/manifest.json" -key-file "$work/release.key" >/dev/null

publish_manifest() {
	cp "$1" "$manifest_dir/manifest.json"
	cp "$work/manifest.json.sig" "$manifest_dir/manifest.json.sig"
}

(cd "$serve" && exec python3 -m http.server --bind 127.0.0.1 "$port" >"$work/server.log" 2>&1) &
server_pid=$!
for _ in $(seq 1 50); do
	curl -fs -o /dev/null "$origin/" 2>/dev/null && break
	sleep 0.1
done

step "a tampered manifest is refused"
sed 's/"rolloutPercent": 100/"rolloutPercent": 99/' "$work/manifest.json" >"$work/manifest.tampered.json"
cmp -s "$work/manifest.json" "$work/manifest.tampered.json" && fail "the manifest tamper did not change anything"
publish_manifest "$work/manifest.tampered.json"
if "$runner_bin" update --apply >"$work/tampered-manifest.txt" 2>&1; then
	fail "a tampered manifest was applied: $(cat "$work/tampered-manifest.txt")"
fi
grep -qi "signature" "$work/tampered-manifest.txt" || fail "unexpected refusal: $(cat "$work/tampered-manifest.txt")"
grep -q 1.0.0 <<<"$("$runner_bin" version)" || fail "the install changed after a tampered manifest"

step "a tampered archive is refused"
publish_manifest "$work/manifest.json"
cp "$archive_b" "$work/b.orig"
printf 'X' | dd of="$asset_dir/$(basename "$archive_b")" bs=1 seek=100 conv=notrunc 2>/dev/null
if "$runner_bin" update --apply >"$work/tampered-archive.txt" 2>&1; then
	fail "a tampered archive was applied: $(cat "$work/tampered-archive.txt")"
fi
grep -qi "does not match the signed manifest" "$work/tampered-archive.txt" || fail "unexpected refusal: $(cat "$work/tampered-archive.txt")"
grep -q 1.0.0 <<<"$("$runner_bin" version)" || fail "the install changed after a tampered archive"

step "the real release is applied"
cp "$work/b.orig" "$asset_dir/$(basename "$archive_b")"
"$runner_bin" update --check >"$work/check.txt"
grep -q "linux-bundle" "$work/check.txt" || fail "check: $(cat "$work/check.txt")"
"$runner_bin" update --apply >"$work/apply.txt" 2>&1 || fail "apply failed: $(cat "$work/apply.txt")"
grep -q 1.1.0 <<<"$("$runner_bin" version)" || fail "the install does not run B: $("$runner_bin" version)"
grep -q 1.1.0 <<<"$("$install/ffmpeg")" || fail "the bundled ffmpeg was not replaced"
[ "$(cat "$install/user-file.txt")" = "my file" ] || fail "a file the archive does not contain was touched"
grep -q "up-to-date" <<<"$("$runner_bin" update --check)" || fail "B still offers itself"

step "rollback brings A back"
"$runner_bin" update --rollback >/dev/null
grep -q 1.0.0 <<<"$("$runner_bin" version)" || fail "rollback did not restore A"

step "the restored A does not apply 1.1.0 a second time"
"$runner_bin" update --apply >"$work/again.txt" 2>&1 || fail "apply after rollback errored: $(cat "$work/again.txt")"
grep -q "skip-attempted" "$work/again.txt" || fail "the loop guard did not hold: $(cat "$work/again.txt")"
grep -q 1.0.0 <<<"$("$runner_bin" version)" || fail "the loop guard let 1.1.0 in again"

step "PASS"
