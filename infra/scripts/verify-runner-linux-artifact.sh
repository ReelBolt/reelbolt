#!/usr/bin/env bash
set -euo pipefail

fail() {
  printf 'verify-runner-linux-artifact: %s\n' "$1" >&2
  exit "${2:-1}"
}

[ $# -eq 1 ] || fail "usage: verify-runner-linux-artifact.sh <file.tar.gz | file.deb | directory>" 2
input="$1"
[ -e "$input" ] || fail "$input does not exist" 2

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT INT TERM

if [ -d "$input" ]; then
  tree="$input"
else
  tree="$work/tree"
  mkdir "$tree"
  case "$input" in
    *.deb) dpkg-deb -x "$input" "$tree" ;;
    *.tar.gz | *.tgz) tar -xzf "$input" -C "$tree" ;;
    *) fail "$input is not a .tar.gz, a .deb or a directory" 2 ;;
  esac
fi

problems=0
report() {
  if [ "$2" = ok ]; then
    printf 'ok   %s\n' "$1"
  else
    printf 'FAIL %s\n' "$1"
    problems=$((problems + 1))
  fi
}

is_elf() {
  [ "$(head -c 4 "$1" | od -An -c | tr -d ' ')" = '177ELF' ]
}

find_executable() {
  local name="$1" found
  while IFS= read -r found; do
    if [ -x "$found" ] && is_elf "$found"; then
      printf '%s' "$found"
      return 0
    fi
  done < <(find "$tree" -type f -name "$name" 2>/dev/null)
  return 1
}

if path="$(find_executable reelbolt-runner-desktop)"; then
  report "desktop binary (${path#"$tree"/})" ok
else
  report "desktop binary reelbolt-runner-desktop is missing or not an executable ELF" no
fi

if path="$(find_executable reelbolt-runner)"; then
  report "daemon binary (${path#"$tree"/})" ok
else
  report "daemon binary reelbolt-runner is missing or not an executable ELF" no
fi

if path="$(find_executable reelbolt-engine)"; then
  report "engine binary (${path#"$tree"/})" ok
else
  report "engine binary reelbolt-engine is missing: the runner cannot start the local editor without REELBOLT_ENGINE_PATH" no
fi

ui_index="$(find "$tree" -type f -path '*/editor/local/index.html' 2>/dev/null | sed -n '1p')"
if [ -n "$ui_index" ]; then
  ui_root="${ui_index%/editor/local/index.html}"
  if [ -d "$ui_root/_next" ]; then
    report "editor UI bundle (${ui_root#"$tree"/})" ok
  else
    report "editor UI bundle at ${ui_root#"$tree"/} has no _next/ assets" no
  fi
else
  report "editor UI bundle (editor/local/index.html) is missing: the runner cannot serve the local editor without REELBOLT_EDITOR_UI_DIR" no
fi

if [ "$problems" -ne 0 ]; then
  printf 'verify-runner-linux-artifact: %s is incomplete (%s problem(s))\n' "$input" "$problems" >&2
  exit 1
fi
printf 'verify-runner-linux-artifact: %s is complete\n' "$input"
