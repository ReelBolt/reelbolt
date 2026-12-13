#!/bin/sh
set -eu

usage() {
  printf 'usage: sh render.sh --version X.Y.Z --release-dir DIR [--out DIR]\n' >&2
  printf 'DIR holds SHA256SUMS and SHA256SUMS.sigstore.json; the bundle is verified with cosign.\n' >&2
  printf 'Pass --checksums-verified only if you verified SHA256SUMS yourself.\n' >&2
  exit 2
}

VERSION=""
RELEASE_DIR=""
OUT=""
VERIFIED=0
while [ $# -gt 0 ]; do
  case "$1" in
    --version) [ $# -ge 2 ] || usage; VERSION="${2#v}"; shift 2 ;;
    --release-dir) [ $# -ge 2 ] || usage; RELEASE_DIR="$2"; shift 2 ;;
    --checksums-verified) VERIFIED=1; shift ;;
    --out) [ $# -ge 2 ] || usage; OUT="$2"; shift 2 ;;
    *) usage ;;
  esac
done
[ -n "$VERSION" ] && [ -n "$RELEASE_DIR" ] || usage
if ! printf '%s' "$VERSION" | grep -E '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?$' >/dev/null; then
  printf 'render.sh: version must be strict semver (X.Y.Z)\n' >&2
  exit 2
fi

HERE="$(cd "$(dirname "$0")" && pwd)"
OUT="${OUT:-$HERE/out/$VERSION}"
ASSET="reelbolt_${VERSION}_windows_amd64.zip"
SUMS="$RELEASE_DIR/SHA256SUMS"
[ -f "$SUMS" ] || { printf 'render.sh: %s not found\n' "$SUMS" >&2; exit 1; }

if [ "$VERIFIED" -ne 1 ]; then
  command -v cosign >/dev/null 2>&1 || { printf 'render.sh: cosign is required (or pass --checksums-verified)\n' >&2; exit 1; }
  cosign verify-blob \
    --bundle "$RELEASE_DIR/SHA256SUMS.sigstore.json" \
    --certificate-identity "https://github.com/ReelBolt/reelbolt/.github/workflows/cli-release.yml@refs/tags/cli/v${VERSION}" \
    --certificate-oidc-issuer "https://token.actions.githubusercontent.com" \
    "$SUMS" || { printf 'render.sh: signature verification failed\n' >&2; exit 1; }
fi

SHA="$(awk -v name="$ASSET" '$2 == name { print $1 }' "$SUMS")"
[ -n "$SHA" ] || { printf 'render.sh: %s is not listed in SHA256SUMS\n' "$ASSET" >&2; exit 1; }
printf '%s' "$SHA" | grep -E '^[0-9a-fA-F]{64}$' >/dev/null || { printf 'render.sh: checksum is not 64 hex characters\n' >&2; exit 1; }
SHA="$(printf '%s' "$SHA" | tr 'a-f' 'A-F')"
URL="https://github.com/ReelBolt/reelbolt/releases/download/cli/v${VERSION}/${ASSET}"

mkdir -p "$OUT"
for template in "$HERE"/ReelBolt.reelbolt*.yaml; do
  sed -e "s|{{VERSION}}|${VERSION}|g" -e "s|{{URL}}|${URL}|g" -e "s|{{SHA256}}|${SHA}|g" \
    "$template" > "$OUT/$(basename "$template")"
done
printf 'Rendered %s\n' "$OUT"
