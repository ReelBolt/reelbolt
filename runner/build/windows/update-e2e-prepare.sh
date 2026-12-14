#!/bin/sh
# Prepare the inputs of update-e2e.ps1 on Linux (inside the toolchain container).
#
#   run-in-container.sh -- runner/build/windows/update-e2e-prepare.sh --out <dir> --port <port> \
#       [--version-a 1.0.0] [--version-b 1.1.0] [--channel stable]
#
# Builds reelbolt-runner.exe at A and B WITHOUT -tags release, stamped with a
# throwaway Ed25519 key and the loopback release root
# http://127.0.0.1:<port>/ReelBolt/reelbolt/releases/download. The desktop app
# is e2e-stub (a real exe, stamped the same way, that publishes "idle" and keeps
# running), so the relaunch after the update is real; the engine is a copy of it,
# because the package check wants a real executable with the brand icon. The other
# files the MSI carries (ffmpeg, fonts, editor UI) are text stubs: the test
# exercises the update path, not the payload. Both MSIs are built by package.sh
# --signing none and then signed with a throwaway self-signed code-signing
# certificate, because a non-release build keeps the Authenticode check.
#
# Writes, in --out:
#   reelbolt-runner-<A>-windows-amd64.msi   install this first (-MsiA)
#   update-test-signing.cer                 trust this (-TrustCertificate)
#   serve/                                  serve this (-ServeRoot)
#   e2e.env                                 VERSION_B, PORT and CHANNEL for the caller
# Both private keys live in a 0700 temp directory and are removed on exit; no
# private key is ever written to --out.
set -eu

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
runner=$(CDPATH='' cd -- "$here/../.." && pwd)

out=""
port=""
version_a=1.0.0
version_b=1.1.0
channel=stable
while [ $# -gt 0 ]; do
	case "$1" in
	--out) out=${2:-}; shift 2 ;;
	--port) port=${2:-}; shift 2 ;;
	--version-a) version_a=${2:-}; shift 2 ;;
	--version-b) version_b=${2:-}; shift 2 ;;
	--channel) channel=${2:-}; shift 2 ;;
	*) echo "update-e2e-prepare.sh: unknown argument $1" >&2; exit 2 ;;
	esac
done
[ -n "$out" ] || { echo "update-e2e-prepare.sh: --out is required" >&2; exit 2; }
case "$port" in '' | *[!0-9]*) echo "update-e2e-prepare.sh: --port must be a number" >&2; exit 2 ;; esac
case "$channel" in stable | beta) ;; *) echo "update-e2e-prepare.sh: --channel must be stable or beta" >&2; exit 2 ;; esac
for t in go openssl osslsigncode wixl msiinfo x86_64-w64-mingw32-windres; do
	command -v "$t" >/dev/null 2>&1 || { echo "update-e2e-prepare.sh: $t is not on PATH (use the toolchain container)" >&2; exit 1; }
done

mkdir -p "$out"
out=$(CDPATH='' cd -- "$out" && pwd)
secret=$(mktemp -d)
chmod 0700 "$secret"
work=$(mktemp -d)
cleanup() {
	for f in "$secret"/*; do
		[ -f "$f" ] && { shred -u "$f" 2>/dev/null || rm -f "$f"; }
	done
	rm -rf "$secret" "$work"
	rm -f "$runner/cmd/reelbolt-runner/rsrc_windows_amd64.syso" "$here/e2e-stub/rsrc_windows_amd64.syso"
}
trap cleanup EXIT INT TERM

step() { echo "update-e2e-prepare: $*"; }

release_base="http://127.0.0.1:$port/ReelBolt/reelbolt/releases/download"
manifest_tool="$work/reelbolt-manifest"

step "build the manifest tool and a throwaway release key"
(cd "$runner" && go build -o "$manifest_tool" ./cmd/reelbolt-manifest)
"$manifest_tool" gen-key -out "$secret/release.key" -id e2e >"$work/gen-key.txt"
stamp=$(sed -n 's/^ *RUNNER_RELEASE_PUBLIC_KEY_CURRENT = //p' "$work/gen-key.txt")
[ -n "$stamp" ] || { echo "update-e2e-prepare.sh: gen-key printed no public key" >&2; exit 1; }

step "create a throwaway code-signing authority and certificate"
openssl rand -hex 24 >"$secret/pfx.pass"
openssl req -x509 -newkey rsa:3072 -nodes -sha256 -days 7 \
	-subj "/CN=ReelBolt update test authority" \
	-addext "basicConstraints=critical,CA:TRUE" \
	-addext "keyUsage=critical,keyCertSign,cRLSign" \
	-keyout "$secret/ca.key" -out "$work/ca.pem" 2>/dev/null
openssl req -newkey rsa:3072 -nodes -sha256 -subj "/CN=ReelBolt update test" \
	-keyout "$secret/sign.key" -out "$work/sign.csr" 2>/dev/null
printf '%s\n' \
	"basicConstraints=critical,CA:FALSE" \
	"keyUsage=critical,digitalSignature" \
	"extendedKeyUsage=codeSigning" >"$work/sign.ext"
openssl x509 -req -sha256 -days 7 -in "$work/sign.csr" -CA "$work/ca.pem" -CAkey "$secret/ca.key" \
	-set_serial "0x$(openssl rand -hex 16)" -extfile "$work/sign.ext" -out "$work/sign.pem" 2>/dev/null
openssl verify -CAfile "$work/ca.pem" "$work/sign.pem" >/dev/null || {
	echo "update-e2e-prepare.sh: the test code-signing chain does not verify" >&2
	exit 1
}
openssl pkcs12 -export -inkey "$secret/sign.key" -in "$work/sign.pem" -certfile "$work/ca.pem" \
	-passout "file:$secret/pfx.pass" -out "$secret/sign.pfx"
openssl x509 -in "$work/ca.pem" -outform DER -out "$out/update-test-signing.cer"

sh "$here/embed-icon.sh" "$runner/cmd/reelbolt-runner" "$here/e2e-stub"

stub_pe() { printf 'MZ update-e2e stub %s\n' "$2" >"$1"; }

stage() {
	version=$1
	dist="$work/dist-$version"
	mkdir -p "$dist/fonts/captions" "$dist/editor-ui/editor/local" "$dist/editor-ui/_next"
	ldflags=$("$manifest_tool" ldflags -version "$version" -current-key "$stamp" \
		-release-download-base "$release_base" -telemetry-endpoint none | sed -n 's/^ldflags=//p')
	[ -n "$ldflags" ] || { echo "update-e2e-prepare.sh: no ldflags for $version" >&2; exit 1; }
	(cd "$runner" && CGO_ENABLED=0 GOOS=windows GOARCH=amd64 go build -mod=readonly -trimpath \
		-ldflags "$ldflags" -o "$dist/reelbolt-runner.exe" ./cmd/reelbolt-runner)
	(cd "$runner" && CGO_ENABLED=0 GOOS=windows GOARCH=amd64 go build -mod=readonly -trimpath \
		-ldflags "$ldflags -H=windowsgui" -o "$dist/reelbolt-runner-desktop.exe" ./build/windows/e2e-stub)
	cp "$dist/reelbolt-runner-desktop.exe" "$dist/reelbolt-engine.exe"
	stub_pe "$dist/ffmpeg.exe" "ffmpeg $version"
	stub_pe "$dist/ffprobe.exe" "ffprobe $version"
	printf 'stub notices\n' >"$dist/THIRD_PARTY_NOTICES.md"
	printf 'stub licence\n' >"$dist/ENGINE_LICENSE.txt"
	# shellcheck disable=SC1091
	. "$here/fonts-required.sh"
	for f in $REQUIRED_FONTS $REQUIRED_FONT_LICENSES; do printf 'stub %s\n' "$f" >"$dist/fonts/$f"; done
	printf '<html></html>\n' >"$dist/editor-ui/editor/local/index.html"
	printf '\n' >"$dist/editor-ui/_next/stub.js"
	(
		cd "$dist"
		{
			sha256sum reelbolt-engine.exe ENGINE_LICENSE.txt
			find editor-ui fonts -type f | LC_ALL=C sort | while IFS= read -r f; do sha256sum "$f"; done
		} >PAYLOAD.sha256
	)
	env -u RUNNER_UNSIGNED_UPDATE sh "$here/package.sh" --version "$version" --dist "$dist" --out "$work/pkg-$version" --signing none >/dev/null
	unsigned="$work/pkg-$version/reelbolt-runner-$version-windows-amd64-unsigned.msi"
	signed="$work/reelbolt-runner-$version-windows-amd64.msi"
	osslsigncode sign -pkcs12 "$secret/sign.pfx" -readpass "$secret/pfx.pass" -h sha256 \
		-n "ReelBolt update test" -in "$unsigned" -out "$signed" >/dev/null
	osslsigncode verify -in "$signed" -CAfile "$work/ca.pem" >"$work/verify-$version.txt" 2>&1 || {
		cat "$work/verify-$version.txt" >&2
		echo "update-e2e-prepare.sh: the signed MSI $version does not verify" >&2
		exit 1
	}
}

step "build and sign A ($version_a)"
stage "$version_a"
step "build and sign B ($version_b)"
stage "$version_b"

step "lay out the release root and sign the $channel manifest"
serve="$out/serve"
asset_dir="$serve/ReelBolt/reelbolt/releases/download/runner/v$version_b"
feed_dir="$serve/ReelBolt/reelbolt/releases/download/runner-update-$channel"
rm -rf "$serve"
mkdir -p "$asset_dir" "$feed_dir"
cp "$work/reelbolt-runner-$version_a-windows-amd64.msi" "$out/"
cp "$work/reelbolt-runner-$version_b-windows-amd64.msi" "$asset_dir/"
"$manifest_tool" assemble-release -dir "$asset_dir" -version "$version_b" -channel "$channel" \
	-url-base "$release_base/runner/v$version_b" -out "$feed_dir/manifest.json" \
	-skip "linux/amd64/linux-bundle" -skip "linux/amd64/linux-desktop-bundle" >/dev/null
"$manifest_tool" sign -manifest "$feed_dir/manifest.json" -key-file "$secret/release.key" -expect-public "$stamp" >/dev/null
"$manifest_tool" verify -manifest "$feed_dir/manifest.json" -public-key "$stamp" \
	-expect-version "$version_b" -expect-channel "$channel" >/dev/null
printf 'VERSION_A=%s\nVERSION_B=%s\nPORT=%s\nCHANNEL=%s\n' "$version_a" "$version_b" "$port" "$channel" >"$out/e2e.env"

if [ -n "$(find "$out" -type f \( -name '*.key' -o -name '*.pfx' -o -name '*.pass' \))" ]; then
	echo "update-e2e-prepare.sh: a private key reached $out" >&2
	exit 1
fi
step "done -> $out"
