#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
ci_file="${1:-$repo/.github/workflows/ci.yml}"
bundle_script="$repo/infra/scripts/gpl-source-bundle.sh"
fail=0

matrix_entries() {
  awk '
    /^          - name: / { if (file != "") print file "\t" target; file = ""; target = "" }
    /^            file: / { file = $2 }
    /^            target: / { target = $2 }
    END { if (file != "") print file "\t" target }
  ' "$ci_file" | sort -u
}

final_base() {
  local dockerfile="$1" target="$2"
  awk -v want="$target" '
    toupper($1) == "FROM" {
      image = $2; alias = ""
      if (NF >= 4 && toupper($3) == "AS") alias = $4
      images[++n] = image; aliases[n] = alias
    }
    END {
      pick = n
      if (want != "") { pick = 0; for (i = 1; i <= n; i++) if (aliases[i] == want) pick = i }
      if (pick == 0) { print "UNKNOWN-TARGET"; exit }
      while (1) {
        image = images[pick]; next_pick = 0
        for (i = 1; i < pick; i++) if (aliases[i] == image) next_pick = i
        if (next_pick == 0) { print image; exit }
        pick = next_pick
      }
    }
  ' "$dockerfile"
}

checked=""
entries=0
while IFS=$'\t' read -r file target; do
  file="${file#./}"
  entries=$((entries + 1))
  [ -f "$repo/$file" ] || { echo "check-gpl-helper-pins: $file is named in $ci_file but does not exist" >&2; fail=1; continue; }
  base="$(final_base "$repo/$file" "$target")"
  case "$base" in
    UNKNOWN-TARGET) echo "check-gpl-helper-pins: $file has no stage '$target'" >&2; fail=1; continue ;;
    scratch) continue ;;
    *'$'*) echo "check-gpl-helper-pins: $file final base '$base' is a variable; name the image literally" >&2; fail=1; continue ;;
  esac
  case " $checked " in *" $base "*) continue ;; esac
  checked="$checked $base"
  if ! "$bundle_script" --check-pin "$base" >&2; then
    echo "check-gpl-helper-pins: $file ($target) is based on $base, which has no pinned helper image" >&2
    fail=1
  fi
done < <(matrix_entries)

[ "$entries" -gt 0 ] || { echo "check-gpl-helper-pins: no image entries found in $ci_file" >&2; exit 1; }
[ "$fail" = 0 ] || exit 1
echo "check-gpl-helper-pins: every published image base has a pinned helper image"
