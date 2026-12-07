#!/bin/sh
set -eu

HERE="$(cd "$(dirname "$0")" && pwd)"
CLI="$HERE/.."
SITE="$CLI/../site/public"
status=0

for name in install.sh install.ps1; do
  if [ ! -f "$SITE/$name" ]; then
    printf 'skip %s: site/public/%s does not exist yet\n' "$name" "$name"
    continue
  fi
  if cmp -s "$CLI/$name" "$SITE/$name"; then
    printf 'ok   site/public/%s matches cli/%s\n' "$name" "$name"
  else
    printf 'FAIL site/public/%s differs from cli/%s\n' "$name" "$name"
    status=1
  fi
done

exit "$status"
