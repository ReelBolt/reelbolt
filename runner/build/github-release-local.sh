#!/bin/sh
set -eu

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
repo=$(CDPATH='' cd -- "$here/../.." && pwd)

usage() {
	cat <<'EOF'
Usage: runner/build/github-release-local.sh --version X.Y.Z[-pre.N] --out DIR [--signing-key PATH] [--plan]

Builds the desktop runner for Linux x64 and Windows x64 with the existing
recipes, WITHOUT any signing material, and writes the files a public GitHub
Release can carry into DIR, with SHA256SUMS and BUILD-INFO.txt.

These builds are not the official channel: they carry no release public key
(the runner refuses self-update) and the Windows files are not Authenticode
signed. See "Publishing a build to GitHub Releases without the signing
pipeline" in runner/build/README.md.

  --version V   plain X.Y.Z, or X.Y.Z-pre.N for a prerelease
  --out DIR     where the release files are written (created if missing)
  --signing-key PATH  OpenSSH private key: signs SHA256SUMS (namespace reelbolt-release)
                and checks it against the pinned release public key. Only the path
                is handed to ssh-keygen. Without it, SHA256SUMS.sig is not produced.
  --plan        print the file names that would be produced and exit

Needs docker, go, and zip on the host. Takes a long time: the Windows ffmpeg is built from
source.
EOF
}

fail() {
	echo "github-release-local.sh: $*" >&2
	exit 2
}

version=""
out=""
plan=no
signing_key=""
while [ $# -gt 0 ]; do
	case "$1" in
	--version)
		[ $# -ge 2 ] || fail "--version needs a value"
		version=$2
		shift 2
		;;
	--out)
		[ $# -ge 2 ] || fail "--out needs a value"
		out=$2
		shift 2
		;;
	--signing-key)
		[ $# -ge 2 ] || fail "--signing-key needs a path"
		signing_key=$2
		shift 2
		;;
	--plan)
		plan=yes
		shift
		;;
	-h | --help)
		usage
		exit 0
		;;
	*)
		fail "unknown argument $1 (try --help)"
		;;
	esac
done

[ -n "$version" ] || fail "--version is required"
[ -n "$out" ] || fail "--out is required"
if ! printf '%s\n' "$version" | grep -Eq '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[a-z]+\.[0-9]+)?$'; then
	fail "--version '$version' must be X.Y.Z or X.Y.Z-pre.N (digits only, no leading 'v')"
fi

deb_name="reelbolt-runner_${version}_amd64.deb"
tarball_name="reelbolt-runner-${version}-linux-amd64.tar.gz"
msi_name="reelbolt-runner-${version}-windows-amd64.msi"
zip_name="reelbolt-runner-${version}-windows-amd64.zip"
release_files="$deb_name $tarball_name $msi_name $zip_name"

if [ "$plan" = yes ]; then
	for f in $release_files SHA256SUMS BUILD-INFO.txt; do
		printf '%s\n' "$f"
	done
	[ -z "$signing_key" ] || printf '%s\n' SHA256SUMS.sig
	exit 0
fi

if [ -n "$signing_key" ]; then
	[ -f "$signing_key" ] || fail "--signing-key $signing_key is not a file"
	command -v ssh-keygen >/dev/null 2>&1 || fail "ssh-keygen is required for --signing-key"
fi

for t in docker go zip sha256sum git; do
	command -v "$t" >/dev/null 2>&1 || fail "$t is required on PATH"
done

mkdir -p "$out"
out=$(CDPATH='' cd -- "$out" && pwd)
work_rel="runner/build/out/github-release-$version"
work="$repo/$work_rel"
rm -rf "$work"
mkdir -p "$work"

. "$here/ci/pins.env"

stamp=$(cd "$repo/runner" && go run ./cmd/reelbolt-manifest ldflags -version "$version" -no-release-key)
LDFLAGS=$(printf '%s\n' "$stamp" | sed -n 's/^ldflags=//p')
[ -n "$LDFLAGS" ] || fail "reelbolt-manifest printed no ldflags"
export LDFLAGS
HAS_KEY=false
export HAS_KEY

echo "github-release-local.sh: [1/4] Linux x64 (container build: daemon, tray, deb, tarball)"
sh "$here/desktop-local.sh" --version "$version" --out "$work/linux" --engine docker
linux_art="$work/linux"

echo "github-release-local.sh: [2/4] Windows x64 binaries (cross build in the toolchain container)"
sh "$here/windows/run-in-container.sh" -- sh runner/build/windows/build-binaries.sh --version "$version" --out "$work_rel/windows-dist"

echo "github-release-local.sh: [3/4] Windows x64 MSI (wixl, --signing none)"
sh "$here/windows/run-in-container.sh" -- sh runner/build/windows/package.sh --version "$version" --dist "$work_rel/windows-dist" --out "$work_rel/windows-out" --signing none

win_dir="reelbolt-runner-${version}-windows-amd64"
zip_stage="$work/zip-stage/$win_dir"
mkdir -p "$zip_stage"
for f in reelbolt-runner.exe reelbolt-runner-desktop.exe ffmpeg.exe ffprobe.exe THIRD_PARTY_NOTICES.md; do
	cp "$work/windows-dist/$f" "$zip_stage/$f"
done
cat >"$zip_stage/README.txt" <<EOF
ReelBolt Runner $version for Windows x64 - portable files

reelbolt-runner-desktop.exe   the tray and window (pairing, folder sync, settings)
reelbolt-runner.exe           the same daemon, headless, with the command line
ffmpeg.exe, ffprobe.exe       the bundled GPL ffmpeg, run as separate programs
THIRD_PARTY_NOTICES.md        licences and sources of what is bundled

These files are NOT signed with a code-signing certificate, so Windows
SmartScreen warns when you first run them. This build carries no update
trust key, so it never updates itself: install a newer release by hand.
The window needs the Microsoft Edge WebView2 runtime (present on current
Windows 10 and 11).

Quick start: keep this folder together, run reelbolt-runner-desktop.exe,
or from a terminal: reelbolt-runner.exe pair, then reelbolt-runner.exe run.
EOF
(cd "$work/zip-stage" && zip -qr -X "$work/$zip_name" "$win_dir")

echo "github-release-local.sh: [4/4] verify the Windows files are unsigned, collect, checksum"
unsigned_report=""
for f in "$work/windows-dist/reelbolt-runner.exe" "$work/windows-dist/reelbolt-runner-desktop.exe" "$work/windows-out/$msi_name"; do
	rel=${f#"$repo"/}
	res=$(sh "$here/windows/run-in-container.sh" -- osslsigncode verify -in "$rel" 2>&1 || true)
	printf '%s\n' "$res" | grep -Eq "No signature found|has no signature" || fail "$rel does not report an absent signature: $res"
	unsigned_report="$unsigned_report $(basename "$f")"
done

cp "$linux_art/$deb_name" "$linux_art/$tarball_name" "$out/"
cp "$work/windows-out/$msi_name" "$work/$zip_name" "$out/"
for f in $release_files; do
	[ -s "$out/$f" ] || fail "$f is missing or empty in $out"
done

windows_image=${REELBOLT_WINDOWS_TOOLCHAIN_IMAGE:-reelbolt-windows-toolchain:local}
windows_image_id=$(docker image inspect --format '{{.Id}}' "$windows_image" 2>/dev/null || echo unknown)
linux_image_digest=$(docker image inspect --format '{{index .RepoDigests 0}}' docker.io/library/ubuntu:24.04 2>/dev/null || echo unknown)
commit=$(git -C "$repo" rev-parse HEAD)
dirty=""
if [ -n "$(git -C "$repo" status --porcelain --untracked-files=no)" ]; then
	dirty=" (working tree had uncommitted changes)"
fi
cat >"$out/BUILD-INFO.txt" <<EOF
ReelBolt Runner $version - local build, not the official signed channel
commit:            $commit$dirty
build date (UTC):  $(date -u +%Y-%m-%dT%H:%M:%SZ)
go (linux build):  1.27.0 (desktop-local.sh)
go (windows):      $GO_VERSION (toolchain image pin)
node (windows):    $NODE_VERSION (toolchain image pin)
linux base image:  $linux_image_digest
windows toolchain: $windows_image_id
update trust key:  none (the runner refuses self-update)
windows signing:   none (unsigned:$unsigned_report)
EOF

(cd "$out" && sha256sum $release_files BUILD-INFO.txt >SHA256SUMS && sha256sum -c SHA256SUMS)

signer="release@reelbolt.ai"
namespace="reelbolt-release"
sig_state="SHA256SUMS.sig is MISSING: the checksums are not signed"
rm -f "$out/SHA256SUMS.sig"
if [ -n "$signing_key" ]; then
	allowed=$(mktemp)
	printf '%s namespaces="%s" ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIPm+Wac8Fj6ql5JxU6jqFuR1qJgh9X8HjU13UCo1Neci\n' "$signer" "$namespace" >"$allowed"
	(cd "$out" && ssh-keygen -Y sign -f "$signing_key" -n "$namespace" SHA256SUMS >/dev/null)
	if ! (cd "$out" && ssh-keygen -Y verify -f "$allowed" -I "$signer" -n "$namespace" -s SHA256SUMS.sig <SHA256SUMS >/dev/null); then
		rm -f "$allowed" "$out/SHA256SUMS.sig"
		fail "SHA256SUMS.sig does not verify against the pinned release public key; the key given is not the release key"
	fi
	rm -f "$allowed"
	sig_state="SHA256SUMS.sig verified against the pinned release public key"
fi

echo
echo "github-release-local.sh: release files in $out"
echo "github-release-local.sh: $sig_state"
(cd "$out" && for f in $release_files BUILD-INFO.txt SHA256SUMS $([ -f SHA256SUMS.sig ] && echo SHA256SUMS.sig); do
	printf '%-52s %12s  %s\n' "$f" "$(wc -c <"$f")" "$(sha256sum "$f" | cut -c1-64)"
done)
