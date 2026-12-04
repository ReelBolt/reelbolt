#!/usr/bin/env bash
# Checks the documented example prompts of each MCP directory listing against what that listing serves
# (docs/mcp-directories.md, "Submission material"). Pure data, no server, no model call: for every prompt it
# confirms that every tool the prompt needs is served by the listing's catalog, using the same rule the Inference
# API enforces (McpListingPolicy): a tool is served iff it has a classification entry, none of its categories is
# excluded at the listing, and it is not in excludeTools. A run-gated tool (runGate: true) is not judged on the
# generate-video / generate-audio / generate-image / likeness / library-voice categories here, because the run-time
# gate judges the actual workflow at call time. Also confirms every "mustNotServe" tool is NOT served.
#
#   mcp/check-listing-prompts.sh <listing|all>
#
# Exit 0 when every prompt passes, 1 when a prompt needs a tool its listing does not serve, 2 on bad input.
# The same rule is a test: ListingExamplePromptsDocTests in inference/tests (it also reads the policy code itself).
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
repo_root="$(cd "$here/.." && pwd)"
data="$repo_root/inference/src/ReelBolt.Inference.Api/Services/Assistant/McpListings"
prompts="${MCP_PROMPTS_FILE:-$here/test-fixtures/listing-example-prompts.json}"

command -v jq >/dev/null 2>&1 || { echo "error: jq is required" >&2; exit 2; }
for f in "$data/mcp-tool-classification.json" "$data/mcp-listings.json" "$prompts"; do
  [ -f "$f" ] || { echo "error: missing $f" >&2; exit 2; }
done

listing="${1:-}"
[ -n "$listing" ] || { echo "usage: $0 <listing|all>" >&2; exit 2; }

if [ "$listing" = "all" ]; then
  listings="$(jq -r '.listings | keys[]' "$prompts")"
else
  jq -e --arg l "$listing" '.listings[$l]' "$prompts" >/dev/null 2>&1 \
    || { echo "error: no documented prompts for listing '$listing' (documented: $(jq -r '.listings | keys | join(", ")' "$prompts"))" >&2; exit 2; }
  listings="$listing"
fi

failures=0
for l in $listings; do
  jq -e --arg l "$l" '.listings[$l]' "$data/mcp-listings.json" >/dev/null 2>&1 \
    || { echo "error: '$l' is not a listing in mcp-listings.json" >&2; exit 2; }

  # served TOOL -> "yes" or the reason it is not.
  served() {
    jq -r --arg l "$l" --arg t "$1" --slurpfile c "$data/mcp-tool-classification.json" '
      . as $all
      | ($all.listings[$l]) as $rule
      | ($c[0].tools[$t]) as $entry
      | if $entry == null then "no classification entry"
        elif ($rule.excludeTools | index($t)) != null then "listed in excludeTools"
        else
          ($entry.runGate // false) as $gated
          | ["generate-video","generate-audio","generate-image","likeness","library-voice"] as $runGated
          | [ $entry.categories[] | select(. as $cat | ($rule.excludeCategories | index($cat)) != null)
              | select(($gated and (. as $cat | $runGated | index($cat) != null)) | not) ] as $blocked
          | if ($blocked | length) > 0 then "excluded category: " + ($blocked | join(", ")) else "yes" end
        end' "$data/mcp-listings.json"
  }

  count="$(jq -r --arg l "$l" '.listings[$l].prompts | length' "$prompts")"
  echo "== $l: $count prompt(s)"
  while IFS= read -r row; do
    text="$(jq -r '.text' <<<"$row")"
    bad=""
    for tool in $(jq -r '.tools[]' <<<"$row"); do
      why="$(served "$tool")"
      [ "$why" = "yes" ] || bad="$bad $tool($why)"
    done
    if [ -z "$bad" ]; then
      echo "  ok   $text"
    else
      echo "  FAIL $text -> not served:$bad"
      failures=$((failures + 1))
    fi
  done < <(jq -c --arg l "$l" '.listings[$l].prompts[]' "$prompts")

  for tool in $(jq -r --arg l "$l" '.listings[$l].mustNotServe[]' "$prompts"); do
    why="$(served "$tool")"
    if [ "$why" = "yes" ]; then
      echo "  FAIL $tool must NOT be served at $l, but is"
      failures=$((failures + 1))
    else
      echo "  ok   $tool is not served ($why)"
    fi
  done
done

[ "$failures" -eq 0 ] || { echo "$failures problem(s)" >&2; exit 1; }
echo "all documented prompts are served"
