#!/usr/bin/env bash
# Smoke test for the published linux-x64 reelbolt-engine binary: `version`, `doctor` and an
# `rpc` session (initialize, timeline.validate, shutdown) over real stdio. Pass an existing
# binary with ENGINE_BIN, or let the test publish one with infra/scripts/publish-engine.sh.
#
#   infra/scripts/tests/publish-engine.test.sh
set -euo pipefail

tests_dir="$(cd "$(dirname "$0")" && pwd)"
scripts_dir="$(cd "$tests_dir/.." && pwd)"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

passed=0
failed=0
ok() { printf '  ok   %s\n' "$1"; passed=$((passed + 1)); }
ko() {
  printf '  FAIL %s\n' "$1"
  if [ $# -gt 1 ]; then printf '%s\n' "$2" | sed 's/^/       /'; fi
  failed=$((failed + 1))
}

expect_refused() {
  local label="$1" code="$2"
  shift 2
  local output
  output="$("$scripts_dir/publish-engine.sh" "$@" 2>&1)" && status=0 || status=$?
  if [ "$status" -eq 2 ] && grep -q "$code" <<<"$output"; then
    ok "$label"
  else
    ko "$label (got $status)" "$output"
  fi
}

echo "0. output directory"
ln -s "$work" "$work/link"
expect_refused "a symlink --out is refused with exit 2" OUT_IS_SYMLINK --out "$work/link" linux-x64
expect_refused "a symlink --out with a trailing slash is refused" OUT_IS_SYMLINK --out "$work/link/" linux-x64
mkdir "$work/real"
ln -s "$work/real" "$work/parentlink"
expect_refused "a symlinked parent of --out is refused" OUT_IS_SYMLINK --out "$work/parentlink/sub" linux-x64
if [ ! -e "$work/real/sub" ]; then ok "nothing is created through a symlinked parent"; else ko "nothing is created through a symlinked parent"; fi
touch "$work/file"
expect_refused "a file --out is refused with exit 2" OUT_NOT_A_DIRECTORY --out "$work/file" linux-x64
expect_refused "an --out with .. is refused" OUT_INVALID_PATH --out "$work/real/../x" linux-x64
mkdir "$work/open"
chmod 775 "$work/open"
expect_refused "a group-writable --out is refused" OUT_WRITABLE_BY_OTHERS --out "$work/open" linux-x64
if [ "$(id -u)" -ne 0 ]; then
  expect_refused "an --out owned by another user is refused" OUT_NOT_OWNED --out / linux-x64
else
  ok "an --out owned by another user is refused (skipped as root)"
fi

mkdir -p "$work/stub" "$work/tmp"
cat > "$work/stub/dotnet" <<'STUB'
#!/usr/bin/env bash
pwd >> "$STUB_LOG"
if [ "$1" = "--version" ]; then echo 10.0.400; exit 0; fi
printf '%s\n' "$*" >> "$STUB_ARGS"
while [ $# -gt 0 ]; do
  if [ "$1" = "-o" ]; then mkdir -p "$2" && : > "$2/reelbolt-engine" && : > "$2/reelbolt-engine.exe" && echo '{}' > "$2/appsettings.json" && echo '{}' > "$2/appsettings.Development.json" && mkdir -p "$2/fonts/captions" && : > "$2/fonts/DejaVuSans.ttf" && : > "$2/fonts/captions/Anton-Regular.ttf"; fi
  shift
done
STUB
chmod +x "$work/stub/dotnet"
export STUB_LOG="$work/stub.log"
export STUB_ARGS="$work/stub.args"
printed="$(PATH="$work/stub:$PATH" TMPDIR="$work/tmp" "$scripts_dir/publish-engine.sh" linux-x64)"
default_dir="$(printf '%s\n' "$printed" | sed -n 's/^publish-engine: output directory //p')"
if [ -d "$default_dir" ] && [ ! -L "$default_dir" ] && [ "$(stat -c %a "$default_dir")" = "700" ] && [ -O "$default_dir" ] && [ "$(dirname "$default_dir")" = "$work/tmp" ]; then
  ok "default output is a fresh private directory (mode 700) and its path is printed"
else
  ko "default output is a fresh private directory (mode 700) and its path is printed" "$printed"
fi
if [ -f "$default_dir/linux-x64/reelbolt-engine" ]; then ok "default output holds the artifact"; else ko "default output holds the artifact" "$printed"; fi

inference_dir="$(cd "$scripts_dir/../../inference" && pwd)"
if [ -s "$work/stub.log" ] && [ "$(sort -u "$work/stub.log")" = "$inference_dir" ]; then
  ok "dotnet runs from the inference directory"
else
  ko "dotnet runs from the inference directory" "$(cat "$work/stub.log")"
fi

nested="$(PATH="$work/stub:$PATH" "$scripts_dir/publish-engine.sh" --out "$work/n1/n2/n3" linux-x64)" || true
if [ -f "$work/n1/n2/n3/linux-x64/reelbolt-engine" ] && [ "$(stat -c %a "$work/n1" "$work/n1/n2" "$work/n1/n2/n3" | sort -u)" = "700" ]; then
  ok "missing --out components are created one by one with mode 700"
else
  ko "missing --out components are created one by one with mode 700" "$nested"
fi
mkdir "$work/shared"
chmod 775 "$work/shared"
expect_refused "a group-writable ancestor without the sticky bit is refused" OUT_ANCESTOR_NOT_TRUSTED --out "$work/shared/sub" linux-x64
if [ ! -e "$work/shared/sub" ]; then ok "nothing is created under an untrusted ancestor"; else ko "nothing is created under an untrusted ancestor"; fi
(cd "$work/shared" && output="$(PATH="$work/stub:$PATH" "$scripts_dir/publish-engine.sh" --out relative linux-x64 2>&1)" && status=0 || status=$?; [ "$status" -eq 2 ] && grep -q OUT_ANCESTOR_NOT_TRUSTED <<<"$output") && ok "a relative --out under an untrusted working directory is refused" || ko "a relative --out under an untrusted working directory is refused"
chmod 1775 "$work/shared"
PATH="$work/stub:$PATH" "$scripts_dir/publish-engine.sh" --out "$work/shared/sub" linux-x64 >/dev/null 2>&1 || true
if [ -f "$work/shared/sub/linux-x64/reelbolt-engine" ]; then ok "a group-writable ancestor with the sticky bit is accepted"; else ko "a group-writable ancestor with the sticky bit is accepted"; fi
real_stat="$(command -v stat)"
mkdir -p "$work/statstub" "$work/foreign"
cat > "$work/statstub/stat" <<STATSTUB
#!/usr/bin/env bash
if [ "\$1" = "-c" ] && [ "\$2" = "%u %a" ] && [ "\${@: -1}" = "\$FAKE_OWNED_PATH" ]; then
  echo "\$FAKE_OWNER_UID 755"
  exit 0
fi
exec "$real_stat" "\$@"
STATSTUB
chmod +x "$work/statstub/stat"
export FAKE_OWNED_PATH="$work/foreign"
export FAKE_OWNER_UID=4242
PATH="$work/statstub:$PATH" expect_refused "an ancestor owned by neither root nor the caller is refused (stubbed stat reports uid 4242)" OUT_ANCESTOR_NOT_TRUSTED --out "$work/foreign/sub" linux-x64
output="$(PATH="$work/statstub:$PATH" "$scripts_dir/publish-engine.sh" --out "$work/foreign/sub" linux-x64 2>&1)" && status=0 || status=$?
if [ "$status" -eq 2 ] && grep -q OUT_ANCESTOR_NOT_TRUSTED <<<"$output" && [ ! -e "$work/foreign/sub" ]; then ok "a foreign-owned ancestor is refused and nothing is created under it"; else ko "a foreign-owned ancestor is refused and nothing is created under it (got $status)" "$output"; fi
export FAKE_OWNER_UID=0
PATH="$work/statstub:$work/stub:$PATH" "$scripts_dir/publish-engine.sh" --out "$work/foreign/sub" linux-x64 >/dev/null 2>&1 || true
if [ -f "$work/foreign/sub/linux-x64/reelbolt-engine" ]; then ok "an ancestor owned by root is accepted (stubbed stat reports uid 0)"; else ko "an ancestor owned by root is accepted (stubbed stat reports uid 0)"; fi
unset FAKE_OWNED_PATH FAKE_OWNER_UID
(cd "$work" && PATH="$work/stub:$PATH" "$scripts_dir/publish-engine.sh" --out -dash linux-x64 >/dev/null)
if [ -f "$work/-dash/linux-x64/reelbolt-engine" ]; then ok "an --out starting with a dash is a path"; else ko "an --out starting with a dash is a path"; fi

echo "0b. layout, version and archives (stubbed dotnet)"
: > "$work/stub.log"
PATH="$work/stub:$PATH" "$scripts_dir/publish-engine.sh" --out "$work/all" --version 0.7.0-rc.1 > "$work/all.log" 2>&1 && ok "all six rids publish with --version" || ko "all six rids publish with --version" "$(cat "$work/all.log")"
for rid in linux-x64 linux-arm64 linux-musl-x64 win-x64 osx-arm64 osx-x64; do
  ext=""; archive="reelbolt-engine_0.7.0-rc.1_$rid.tar.gz"
  case "$rid" in win-*) ext=".exe"; archive="reelbolt-engine_0.7.0-rc.1_$rid.zip" ;; esac
  if [ -f "$work/all/$rid/reelbolt-engine$ext" ] && [ -f "$work/all/$rid/appsettings.json" ] && [ -f "$work/all/$rid/appsettings.Development.json" ]; then ok "$rid: binary and appsettings beside it"; else ko "$rid: binary and appsettings beside it" "$(ls "$work/all/$rid" 2>&1)"; fi
  if [ -f "$work/all/$archive" ] && (cd "$work/all" && sha256sum -c "$archive.sha256" >/dev/null 2>&1); then ok "$rid: $archive has a verifying .sha256"; else ko "$rid: $archive has a verifying .sha256" "$(ls "$work/all")"; fi
  case "$rid" in
    win-*) listing="$(unzip -Z1 "$work/all/$archive" 2>&1)" ;;
    *) listing="$(tar -tzf "$work/all/$archive" 2>&1)" ;;
  esac
  want="$(printf 'LICENSE\nappsettings.Development.json\nappsettings.json\nreelbolt-engine%s\n' "$ext")"
  case "$rid" in
    win-*) want="$(printf '%s\nfonts/\nfonts/DejaVuSans.ttf\nfonts/captions/\nfonts/captions/Anton-Regular.ttf\n' "$want")" ;;
  esac
  if [ "$(printf '%s\n' "$listing" | sort)" = "$(printf '%s\n' "$want" | sort)" ]; then ok "$rid: archive holds binary, appsettings and LICENSE"; else ko "$rid: archive holds binary, appsettings and LICENSE" "$listing"; fi
done
if cmp -s "$scripts_dir/../../LICENSE" <(tar -xzOf "$work/all/reelbolt-engine_0.7.0-rc.1_linux-x64.tar.gz" LICENSE); then ok "the archived LICENSE is the repository LICENSE"; else ko "the archived LICENSE is the repository LICENSE"; fi
if [ -z "$(find "$work/all" -maxdepth 1 \( -name 'obj-*' -o -name 'pack-*' \))" ]; then ok "no temporary directories are left behind"; else ko "no temporary directories are left behind"; fi
if grep -q -- '-p:Version=0.7.0-rc.1' "$work/stub.args" && grep -q -- '-p:InformationalVersion=0.7.0-rc.1' "$work/stub.args"; then ok "--version is passed as Version and InformationalVersion"; else ko "--version is passed as Version and InformationalVersion" "$(cat "$work/stub.args")"; fi
: > "$work/stub.args"
PATH="$work/stub:$PATH" "$scripts_dir/publish-engine.sh" --out "$work/dev" linux-x64 > /dev/null 2>&1
if [ -f "$work/dev/reelbolt-engine_0.0.0-dev_linux-x64.tar.gz" ] && ! grep -q -- '-p:Version' "$work/stub.args"; then ok "without --version the archive is named 0.0.0-dev and no Version is passed"; else ko "without --version the archive is named 0.0.0-dev and no Version is passed" "$(cat "$work/stub.args")"; fi
for bad in 1.0 v1.0.0 01.0.0 1.0.0+sha 1.0.0- "1.0.0 -x"; do
  expect_refused "--version $bad is refused" "invalid --version" --out "$work/badver" --version "$bad" linux-x64
done
expect_refused "an unknown rid is refused" "unsupported rid" --out "$work/badrid" linux-riscv

bin="${ENGINE_BIN:-}"
if [ -z "$bin" ]; then
  "$scripts_dir/publish-engine.sh" --out "$work/artifacts" linux-x64 > "$work/publish.log"
  bin="$work/artifacts/linux-x64/reelbolt-engine"
  used="$(sed -n 's/^publish-engine: sdk //p' "$work/publish.log")"
  pinned="$(cd "$inference_dir" && dotnet --version)"
  if [[ "$used" =~ ^10\.0\.[4-9][0-9][0-9]$ ]] && [ "$used" = "$pinned" ] && grep -q "inference/global.json" <<<"$(cd "$inference_dir" && dotnet --info)"; then
    ok "publish used SDK $used, selected by inference/global.json"
  else
    ko "publish used SDK $used, selected by inference/global.json" "$(cat "$work/publish.log")"
  fi
fi

if [ -z "${ENGINE_BIN:-}" ]; then
  echo "0c. the win-x64 zip holds the fonts and their licences (real publish)"
  "$scripts_dir/publish-engine.sh" --out "$work/win" win-x64 > "$work/win.log" 2>&1 || ko "win-x64 publishes" "$(tail -n 20 "$work/win.log")"
  listing="$(unzip -Z1 "$work/win/reelbolt-engine_0.0.0-dev_win-x64.zip" 2>&1)"
  for f in DejaVuSans.ttf LICENSE-DejaVu.txt captions/Anton-Regular.ttf captions/OFL-Anton.txt captions/BebasNeue-Regular.ttf captions/OFL-BebasNeue.txt captions/Inter-Bold.ttf captions/OFL-Inter.txt captions/Montserrat-Bold.ttf captions/OFL-Montserrat.txt captions/Poppins-Bold.ttf captions/OFL-Poppins.txt; do
    if printf '%s\n' "$listing" | grep -qx "fonts/$f"; then ok "win-x64 zip holds fonts/$f"; else ko "win-x64 zip holds fonts/$f" "$listing"; fi
  done
fi

echo "1. artifact"
if [ -x "$bin" ]; then ok "binary is executable"; else ko "binary is executable" "$bin"; fi
archive_dir="$(dirname "$(dirname "$bin")")"
archive="$(ls "$archive_dir"/reelbolt-engine_*_linux-x64.tar.gz 2>/dev/null | head -n 1)"
if [ -n "$archive" ] && (cd "$archive_dir" && sha256sum -c "$(basename "$archive").sha256" >/dev/null 2>&1); then
  ok "archive sha256 file verifies"
else
  ko "archive sha256 file verifies"
fi

echo "2. version"
version="$(timeout 30 "$bin" version 2>&1)" && status=0 || status=$?
if [ "$status" -eq 0 ] && [ -n "$version" ]; then ok "version prints and exits 0"; else ko "version prints and exits 0 (got $status)" "$version"; fi

echo "3. doctor"
report="$(timeout 60 "$bin" doctor 2>/dev/null)" || true
if printf '%s' "$report" | python3 -c 'import json,sys; sys.exit(0 if json.load(sys.stdin)["protocolVersion"] == 1 else 1)'; then
  ok "doctor prints JSON with protocolVersion 1"
else
  ko "doctor prints JSON with protocolVersion 1" "$report"
fi

echo "4. rpc over stdio"
mkdir -m 700 "$work/rpc-scratch" "$work/rpc-fonts"
: > "$work/rpc-fonts/f.ttf"
chmod 644 "$work/rpc-fonts/f.ttf"
python3 - "$bin" "$work/rpc-scratch" "$work/rpc-fonts/f.ttf" "$work/rpc-fonts" <<'PY' && ok "initialize, timeline.validate, shutdown" || ko "initialize, timeline.validate, shutdown"
import json, subprocess, sys

proc = subprocess.Popen([sys.argv[1], "rpc"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)


def send(message):
    body = json.dumps(message).encode()
    proc.stdin.write(b"Content-Length: %d\r\n\r\n" % len(body) + body)
    proc.stdin.flush()


def receive():
    length = None
    while True:
        line = proc.stdout.readline()
        if not line:
            raise SystemExit("engine closed stdout")
        line = line.strip()
        if not line:
            break
        name, _, value = line.partition(b":")
        if name.lower() == b"content-length":
            length = int(value)
    return json.loads(proc.stdout.read(length))


def call(identifier, method, params=None):
    message = {"jsonrpc": "2.0", "id": identifier, "method": method}
    if params is not None:
        message["params"] = params
    send(message)
    return receive()


try:
    init = call(1, "initialize", {"hostName": "smoke", "scratchRoot": sys.argv[2], "fontFile": sys.argv[3], "captionFontsDir": sys.argv[4], "threads": 1})
    assert init["result"]["protocolVersion"] == 1, init
    assert call(2, "timeline.validate", {"document": {}})["result"]["ok"] is True
    refused = call(4, "timeline.validate", {"document": 5})
    assert refused["error"]["data"]["code"] == "ENGINE_INVALID_PARAMS", refused
    assert call(3, "shutdown")["result"] is None
    assert proc.wait(timeout=30) == 0
finally:
    if proc.poll() is None:
        proc.kill()
PY

printf '\n%d passed, %d failed\n' "$passed" "$failed"
[ "$failed" -eq 0 ] || exit 1
