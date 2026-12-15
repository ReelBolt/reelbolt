#!/usr/bin/env bash
set -euo pipefail

fail() {
  printf 'check-engine-version: %s\n' "$1" >&2
  exit "${2:-1}"
}

[ $# -eq 2 ] || fail "usage: check-engine-version.sh ENGINE_ARCHIVE.tar.gz VERSION" 2
archive="$1"
expected="$2"
[ -f "$archive" ] || fail "$archive does not exist" 2

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT INT TERM
tar -xzf "$archive" -C "$work"
binary="$(find "$work" -type f -name reelbolt-engine | sed -n '1p')"
[ -n "$binary" ] || fail "$archive holds no reelbolt-engine"
chmod 755 "$binary"
reported="$("$binary" version)"
[ "$reported" = "$expected" ] || fail "the engine reports version '$reported', not '$expected'"
printf 'the engine reports version %s\n' "$reported"
