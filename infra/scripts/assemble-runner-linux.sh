#!/usr/bin/env bash
set -euo pipefail

fail() {
  printf 'assemble-runner-linux: %s\n' "$1" >&2
  exit "${2:-1}"
}

deb="" engine="" ui="" version="" out=""
while [ $# -gt 0 ]; do
  [ $# -ge 2 ] || fail "$1 needs a value" 2
  case "$1" in
    --deb) deb="$2" ;;
    --engine) engine="$2" ;;
    --ui) ui="$2" ;;
    --version) version="$2" ;;
    --out) out="$2" ;;
    *) fail "unknown argument $1" 2 ;;
  esac
  shift 2
done
for pair in "deb:$deb" "engine:$engine" "ui:$ui" "version:$version" "out:$out"; do
  [ -n "${pair#*:}" ] || fail "--${pair%%:*} is required" 2
done
[ -f "$deb" ] || fail "$deb does not exist" 2
[ -f "$engine" ] || fail "$engine does not exist" 2
[ -f "$ui/editor/local/index.html" ] || fail "$ui is not an exported editor (editor/local/index.html is missing)" 2
case "$version" in
  *[!0-9A-Za-z.~+-]* | "") fail "version '$version' has unexpected characters" 2 ;;
esac

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT INT TERM
mkdir -p "$out"
out="$(cd "$out" && pwd)"

root="$work/root"
dpkg-deb -R "$deb" "$root"
runner_dir="$root/opt/reelbolt/runner"
[ -f "$runner_dir/reelbolt-runner-desktop" ] || fail "$deb has no reelbolt-runner-desktop" 1

mkdir "$work/engine"
tar -xzf "$engine" -C "$work/engine"
engine_bin="$(find "$work/engine" -type f -name reelbolt-engine | sed -n '1p')"
[ -n "$engine_bin" ] || fail "$engine holds no reelbolt-engine" 1
engine_license="$(find "$work/engine" -type f -name LICENSE | sed -n '1p')"

install -m 0755 "$engine_bin" "$runner_dir/reelbolt-engine"
mkdir "$runner_dir/editor-ui"
cp -R "$ui/." "$runner_dir/editor-ui/"
doc_dir="$root/usr/share/doc/reelbolt-runner"
mkdir -p "$doc_dir"
[ -z "$engine_license" ] || install -m 0644 "$engine_license" "$doc_dir/LICENSE"

cat > "$root/usr/bin/reelbolt-runner-desktop" <<'WRAPPER'
#!/bin/sh
set -eu

REELBOLT_ENGINE_PATH="${REELBOLT_ENGINE_PATH:-/opt/reelbolt/runner/reelbolt-engine}"
REELBOLT_EDITOR_UI_DIR="${REELBOLT_EDITOR_UI_DIR:-/opt/reelbolt/runner/editor-ui}"
export REELBOLT_ENGINE_PATH REELBOLT_EDITOR_UI_DIR

exec /opt/reelbolt/runner/reelbolt-runner-desktop "$@"
WRAPPER
chmod 0755 "$root/usr/bin/reelbolt-runner-desktop"

conffiles="$root/DEBIAN/conffiles"
if [ -f "$conffiles" ]; then
  sed -i '/^[[:space:]]*$/d' "$conffiles"
  [ -s "$conffiles" ] || rm -f "$conffiles"
fi
(cd "$root" && find . -type f ! -path './DEBIAN/*' -printf '%P\0' | sort -z | xargs -0 md5sum -- >DEBIAN/md5sums)

deb_out="$out/reelbolt-runner_${version}_amd64.deb"
dpkg-deb --root-owner-group -b "$root" "$deb_out" >/dev/null

folder="reelbolt-runner-desktop_${version}_linux-amd64"
mkdir "$work/$folder"
cp -R "$runner_dir/." "$work/$folder/"
[ ! -d "$doc_dir" ] || find "$doc_dir" -maxdepth 1 -type f -exec cp {} "$work/$folder/" \;
cat > "$work/$folder/start-desktop.sh" <<'LAUNCHER'
#!/bin/sh
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
REELBOLT_ENGINE_PATH="${REELBOLT_ENGINE_PATH:-$here/reelbolt-engine}"
REELBOLT_EDITOR_UI_DIR="${REELBOLT_EDITOR_UI_DIR:-$here/editor-ui}"
PATH="$here:$PATH"
export REELBOLT_ENGINE_PATH REELBOLT_EDITOR_UI_DIR PATH

exec "$here/reelbolt-runner-desktop" "$@"
LAUNCHER
chmod 0755 "$work/$folder/start-desktop.sh"
printf 'desktop\n' >"$work/$folder/.reelbolt-bundle"
tar --owner=0 --group=0 --numeric-owner -C "$work" -czf "$out/${folder}.tar.gz" "$folder"

printf '%s\n%s\n' "$deb_out" "$out/${folder}.tar.gz"
