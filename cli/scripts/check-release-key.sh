#!/bin/sh
set -eu

CLI_DIR="$(cd "$(dirname "$0")/.." && pwd)"
MARK="ssh-ed25519 PLACEHOLDER_REPLACE_WITH_RELEASE_PUBLIC_KEY"
status=0

for file in release-signing.pub install.sh install.ps1; do
  if grep -q "$MARK" "$CLI_DIR/$file"; then
    printf 'check-release-key.sh: %s still has the placeholder signing key\n' "$file" >&2
    status=1
  fi
done

KEY_LINE="$(grep -v '^#' "$CLI_DIR/release-signing.pub" | head -n 1)"
[ -n "$KEY_LINE" ] || { printf 'check-release-key.sh: release-signing.pub is empty\n' >&2; exit 1; }
for file in install.sh install.ps1; do
  if ! grep -qF "$KEY_LINE" "$CLI_DIR/$file"; then
    printf 'check-release-key.sh: %s does not embed the line of release-signing.pub\n' "$file" >&2
    status=1
  fi
done

[ "$status" -eq 0 ] && printf 'release signing key is set and embedded in both installers\n'
exit "$status"
