#!/usr/bin/env bash
set -uo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
scripts="$here/.."
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT INT TERM

failures=0
check() {
  if [ "$2" = ok ]; then
    printf 'ok   %s\n' "$1"
  else
    printf 'FAIL %s\n' "$1"
    failures=$((failures + 1))
  fi
}

mkdir -p "$root/bin"
cat > "$root/bin/cosign" <<'COSIGN'
#!/bin/sh
printf '%s\n' "$*" >> "$COSIGN_LOG"
case "$1" in
  sign-blob)
    while [ $# -gt 0 ]; do
      if [ "$1" = --bundle ]; then printf 'bundle\n' > "$2"; fi
      shift
    done
    ;;
esac
[ "${FAKE_COSIGN:-ok}" = ok ]
COSIGN
chmod 755 "$root/bin/cosign"
export COSIGN_LOG="$root/cosign.log"
export PATH="$root/bin:$PATH"

assets="$root/assets"
mkdir "$assets"
printf 'one\n' > "$assets/a.tar.gz"
printf 'two\n' > "$assets/b.zip"

bash "$scripts/release-tools.sh" sums "$assets" >/dev/null
if [ "$(wc -l < "$assets/SHA256SUMS")" -eq 2 ] && grep -q ' a.tar.gz$' "$assets/SHA256SUMS" && grep -q ' b.zip$' "$assets/SHA256SUMS"; then
  check "sums lists every asset by relative name" ok
else
  check "sums lists every asset by relative name" no
fi

bash "$scripts/release-tools.sh" sign "$assets" && [ -s "$assets/SHA256SUMS.sigstore.bundle" ]
rc=$?
[ "$rc" -eq 0 ] && check "sign writes the sigstore bundle" ok || check "sign writes the sigstore bundle" no

: > "$COSIGN_LOG"
bash "$scripts/release-tools.sh" verify "$assets" engine-release.yml refs/tags/engine/v1.2.3-rc.1 >/dev/null
rc=$?
if [ "$rc" -eq 0 ] \
  && grep -q -- '--certificate-oidc-issuer https://token.actions.githubusercontent.com' "$COSIGN_LOG" \
  && grep -q -- 'ReelBolt/reelbolt/\\.github/workflows/engine-release\\.yml@refs/tags/engine/v1\\.2\\.3-rc\\.1\$' "$COSIGN_LOG"; then
  check "verify pins the workflow, the tag and the issuer" ok
else
  check "verify pins the workflow, the tag and the issuer" no
fi

FAKE_COSIGN=fail bash "$scripts/release-tools.sh" verify "$assets" engine-release.yml refs/tags/engine/v1.2.3 >/dev/null 2>&1
[ "$?" -ne 0 ] && check "a failing cosign verification fails verify" ok || check "a failing cosign verification fails verify" no

printf 'three\n' >> "$assets/a.tar.gz"
bash "$scripts/release-tools.sh" verify "$assets" engine-release.yml refs/tags/engine/v1.2.3 >/dev/null 2>&1
[ "$?" -ne 0 ] && check "a tampered asset fails verify even when cosign passes" ok || check "a tampered asset fails verify even when cosign passes" no

engine_notes="$(bash "$scripts/release-tools.sh" notes engine engine/v1.2.3 engine-release.yml)"
if grep -q "linux-x64, linux-arm64, linux-musl-x64 and win-x64" <<<"$engine_notes" && grep -q "no macOS engine" <<<"$engine_notes" \
  && grep -q "UNSIGNED" <<<"$engine_notes" && ! grep -q "Linux first" <<<"$engine_notes"; then
  check "engine notes list the Linux and Windows x64 builds" ok
else
  check "engine notes list the Linux and Windows x64 builds" no
fi
cli_notes="$(bash "$scripts/release-tools.sh" notes "command line" cli/v1.2.3 cli-release.yml)"
if grep -q "macOS, Linux and Windows" <<<"$cli_notes" && ! grep -qi "no macOS\|macOS is not included" <<<"$cli_notes"; then
  check "cli notes say macOS, Linux and Windows are shipped" ok
else
  check "cli notes say macOS, Linux and Windows are shipped" no
fi
runner_notes="$(bash "$scripts/release-tools.sh" notes runner runner/v1.2.3 runner-github-release.yml)"
for n in "$cli_notes" "$engine_notes" "$runner_notes"; do
  grep -q -- "--certificate-github-workflow-trigger push" <<<"$n" && grep -q -- "--certificate-github-workflow-repository ReelBolt/reelbolt" <<<"$n" && grep -q -- "--certificate-identity .https://github.com/ReelBolt/reelbolt/.github/workflows/" <<<"$n" && grep -q -- "--certificate-oidc-issuer https://token.actions.githubusercontent.com" <<<"$n" || notes_flags_missing=1
done
[ -z "${notes_flags_missing:-}" ] && check "all notes carry the exact identity, issuer, repository and push trigger flags" ok || check "all notes carry the exact identity, issuer, repository and push trigger flags" no

notes="$(bash "$scripts/release-tools.sh" notes runner runner/v1.2.3 runner-github-release.yml)"
if grep -q 'UNSIGNED' <<<"$notes" && grep -q 'SmartScreen' <<<"$notes" && grep -q 'no macOS runner or engine' <<<"$notes" && grep -q 'updates itself' <<<"$notes" && grep -q 'runner-update-stable' <<<"$notes" && ! grep -q 'does not update itself' <<<"$notes" \
  && grep -q 'sha256sum -c' <<<"$notes" && grep -q 'cosign verify-blob' <<<"$notes" && grep -q 'SHA256SUMS.sigstore.bundle' <<<"$notes"; then
  check "release notes state unsigned Windows, no macOS and both verification commands" ok
else
  check "release notes state unsigned Windows, no macOS and both verification commands" no
fi

if grep -q 'local engine and local editor' <<<"$notes" && ! grep -qE 'Linux first|compute runner only' <<<"$notes"; then
  check "runner notes say the Windows package holds the local engine and editor" ok
else
  check "runner notes say the Windows package holds the local engine and editor" no
fi

git_repo="$root/git"
git init -q -b master "$git_repo"
(
  cd "$git_repo" || exit 1
  git -c user.name=t -c user.email=t@t commit -q --allow-empty -m one
  git clone -q --bare . "$root/origin.git"
  git remote add origin "$root/origin.git"
  git -c user.name=t -c user.email=t@t commit -q --allow-empty -m two
  git checkout -q -b side
  git -c user.name=t -c user.email=t@t commit -q --allow-empty -m side
)
base_sha="$(git -C "$git_repo" rev-parse master~1)"
side_sha="$(git -C "$git_repo" rev-parse side)"
git -C "$git_repo" -c user.name=t -c user.email=t@t checkout -q -b main master~1
git -C "$git_repo" -c user.name=t -c user.email=t@t commit -q --allow-empty -m onmain
main_sha="$(git -C "$git_repo" rev-parse main)"
git -C "$git_repo" push -q origin main side
gate() { (cd "$git_repo" && DEFAULT_BRANCH="$1" bash "$scripts/release-tools.sh" default-branch "$2" >/dev/null 2>&1); }
gate master "$base_sha"
[ "$?" -eq 0 ] && check "a commit on the default branch is accepted" ok || check "a commit on the default branch is accepted" no
gate master "$side_sha"
[ "$?" -ne 0 ] && check "a commit on a non-default branch is refused" ok || check "a commit on a non-default branch is refused" no
gate master "$main_sha"
[ "$?" -ne 0 ] && check "a branch named main that is not the default is refused" ok || check "a branch named main that is not the default is refused" no
gate "" "$base_sha"
[ "$?" -ne 0 ] && check "an empty default branch is refused" ok || check "an empty default branch is refused" no

for f in cli-release engine-release runner-github-release; do
  wf="$here/../../../.github/workflows/$f.yml"
  grep -q 'DEFAULT_BRANCH: ${{ github.event.repository.default_branch }}' "$wf" && grep -q 'refs/tags/\*) echo' "$wf" && grep -q 'is not a .*/v tag; refusing to sign' "$wf" \
    && check "$f passes the default branch and guards the signing identity" ok || check "$f passes the default branch and guards the signing identity" no
  first="$(awk '/id-token: write/{f=1} f&&/- name:/{print; exit}' "$wf")"
  case "$first" in *"outside its own tag family"*) check "$f sign job starts with the tag-family guard" ok ;; *) check "$f sign job starts with the tag-family guard" no ;; esac
done
awk '/^ +path: web\/\.local-editor-out$/ { getline; if ($0 ~ /include-hidden-files: true$/) ok = 1 } END { exit !ok }' "$here/../../../.github/workflows/runner-github-release.yml" \
  && check "the editor UI upload includes its hidden directory" ok || check "the editor UI upload includes its hidden directory" no
grep -q -- "--certificate-identity '" "$scripts/release-tools.sh" \
  && check "notes use an exact certificate identity" ok || check "notes use an exact certificate identity" no

step_script() {
  awk -v id="$2" '
    $0 ~ "^ +id: " id "$" { found = 1; next }
    found && /^ +run: \|$/ { match($0, /^ +/); indent = RLENGTH + 2; inside = 1; next }
    inside && NF && match($0, /^ */) && RLENGTH < indent { exit }
    inside { print substr($0, indent + 1) }
  ' "$1"
}

outputs_are_well_formed() {
  awk '
    delimiter != "" { if ($0 == delimiter) delimiter = ""; next }
    /^[A-Za-z_][A-Za-z0-9_-]*<<./ { delimiter = substr($0, index($0, "<<") + 2); next }
    !/^[A-Za-z_][A-Za-z0-9_-]*=/ { bad = 1 }
    END { exit (bad || delimiter != "" || NR == 0) ? 1 : 0 }
  ' "$1"
}

step_script "$here/../../../.github/workflows/runner-github-release.yml" stamp >"$root/stamp.sh"
: >"$root/github-output"
(cd "$here/../../../runner" && env -u CURRENT_KEY -u NEXT_KEY -u MLDSA_KEY VERSION=1.2.3 GITHUB_OUTPUT="$root/github-output" bash -e "$root/stamp.sh") >"$root/out" 2>&1
rc=$?
if [ "$rc" -eq 0 ] && outputs_are_well_formed "$root/github-output" && grep -qx 'has_key=false' "$root/github-output" \
  && grep -q '^ldflags=-X main.Version=1.2.3' "$root/github-output" && grep -q 'must not be published' "$root/out"; then
  check "the runner stamp step without a release key writes only workflow outputs and keeps the warning in the log" ok
else
  cat "$root/out" "$root/github-output"
  check "the runner stamp step without a release key writes only workflow outputs and keeps the warning in the log" no
fi

linux_tags="$(awk '/^  [a-z-]+:$/ { job=$1 } job == "build-linux:" && /^ +TAGS: / { print $2 }' "$here/../../../.github/workflows/runner-github-release.yml")"
linux_ldflags="$(sed -n 's/^ldflags=//p' "$root/github-output")"
rc=1
if [ "$linux_tags" = release ]; then
  (cd "$here/../../../runner" && go build -tags "$linux_tags" -ldflags "$linux_ldflags" -o "$root/reelbolt-runner" ./cmd/reelbolt-runner) >"$root/out" 2>&1 \
    && env HOME="$root/home" XDG_CONFIG_HOME="$root/home" REELBOLT_UPDATE_TRUST_KEY="dev:$(printf 'ab%.0s' {1..32})" "$root/reelbolt-runner" update --check >"$root/out" 2>&1
  grep -q 'no release public key' "$root/out" && version="$(env HOME="$root/home" "$root/reelbolt-runner" version)" && grep -q '1\.2\.3' <<<"$version" && rc=0
fi
if [ "$rc" -eq 0 ]; then
  check "build-linux builds with the release tag, and that build ignores a development update key" ok
else
  cat "$root/out"
  check "build-linux builds with the release tag, and that build ignores a development update key" no
fi

elf="$(command -v ls)"
build_tree() {
  local dir="$1"
  mkdir -p "$dir/opt/reelbolt/runner" "$dir/usr/bin"
  cp "$elf" "$dir/opt/reelbolt/runner/reelbolt-runner"
  cp "$elf" "$dir/opt/reelbolt/runner/reelbolt-runner-desktop"
  printf '#!/bin/sh\n' > "$dir/usr/bin/reelbolt-runner-desktop"
  chmod 755 "$dir/usr/bin/reelbolt-runner-desktop"
}

old="$root/old"
build_tree "$old/DEB"
mkdir -p "$old/DEB/DEBIAN"
printf 'Package: reelbolt-runner\nVersion: 1.0.0\nArchitecture: amd64\nMaintainer: t <t@t>\nDescription: fake\n' > "$old/DEB/DEBIAN/control"
printf '\n' > "$old/DEB/DEBIAN/conffiles"
dpkg-deb --nocheck --root-owner-group -b "$old/DEB" "$root/runner.deb" >/dev/null 2>&1

bash "$scripts/verify-runner-linux-artifact.sh" "$root/runner.deb" >"$root/out" 2>&1
if [ "$?" -ne 0 ] && grep -q 'FAIL engine binary' "$root/out" && grep -q 'FAIL editor UI bundle' "$root/out" && grep -q 'ok   desktop binary' "$root/out"; then
  check "verify-runner-linux-artifact refuses a runner deb without engine and editor UI" ok
else
  check "verify-runner-linux-artifact refuses a runner deb without engine and editor UI" no
fi

mkdir -p "$root/engine-src/reelbolt-engine_1.0.0_linux-x64" "$root/ui/editor/local" "$root/ui/_next/static"
cp "$elf" "$root/engine-src/reelbolt-engine_1.0.0_linux-x64/reelbolt-engine"
printf 'licence\n' > "$root/engine-src/reelbolt-engine_1.0.0_linux-x64/LICENSE"
tar -czf "$root/engine.tar.gz" -C "$root/engine-src" reelbolt-engine_1.0.0_linux-x64
printf '<html></html>\n' > "$root/ui/editor/local/index.html"

bash "$scripts/assemble-runner-linux.sh" --deb "$root/runner.deb" --engine "$root/engine.tar.gz" --ui "$root/ui" --version 1.0.0 --out "$root/out-assets" >"$root/out" 2>&1
rc=$?
[ "$rc" -eq 0 ] && check "assemble-runner-linux writes the deb and the tarball" ok || { cat "$root/out"; check "assemble-runner-linux writes the deb and the tarball" no; }

for artifact in "$root/out-assets/reelbolt-runner_1.0.0_amd64.deb" "$root/out-assets/reelbolt-runner-desktop_1.0.0_linux-amd64.tar.gz"; do
  bash "$scripts/verify-runner-linux-artifact.sh" "$artifact" >"$root/out" 2>&1
  [ "$?" -eq 0 ] && check "assembled $(basename "$artifact") passes the artifact check" ok || { cat "$root/out"; check "assembled $(basename "$artifact") passes the artifact check" no; }
done

mkdir "$root/unpacked"
dpkg-deb -x "$root/out-assets/reelbolt-runner_1.0.0_amd64.deb" "$root/unpacked"
if grep -q 'REELBOLT_ENGINE_PATH' "$root/unpacked/usr/bin/reelbolt-runner-desktop" && grep -q 'REELBOLT_EDITOR_UI_DIR' "$root/unpacked/usr/bin/reelbolt-runner-desktop"; then
  check "the desktop wrapper points the runner at the bundled engine and editor UI" ok
else
  check "the desktop wrapper points the runner at the bundled engine and editor UI" no
fi

printf 'not an artifact' > "$root/x.txt"
bash "$scripts/verify-runner-linux-artifact.sh" "$root/x.txt" >/dev/null 2>&1
[ "$?" -ne 0 ] && check "an unsupported input is refused" ok || check "an unsupported input is refused" no

repo_root="$(cd "$scripts/../.." && pwd)"
identities="$repo_root/infra/release-identities.txt"
scanned=("$repo_root/cli/install.sh" "$repo_root/cli/install.ps1" "$scripts/release-tools.sh" "$repo_root/docs/cli.md" "$repo_root/docs/user-guide/cli/install.md" "$repo_root/docs/user-guide/runner/verify-download.md" "$repo_root/docs/user-guide/local-editor.md" "$repo_root/site/components/pages/DownloadPage.tsx")
while IFS= read -r f; do scanned+=("$f"); done < <(find "$repo_root/site/messages" -type f 2>/dev/null)
broad=0
disagree=0
for f in "${scanned[@]}"; do
  [ -f "$f" ] || continue
  while IFS= read -r hit; do
    wf="$(printf '%s' "$hit" | sed -E 's#^workflows/([A-Za-z-]+)\\?\.yml@.*#\1.yml#')"
    prefix="$(printf '%s' "$hit" | sed -E 's#.*@refs/tags/([a-z]+/v).*#\1#')"
    want="$(awk -v wf="$wf" '$2 == wf { print $3 }' "$identities")"
    if [ -z "$want" ] || [ "$want" != "$prefix" ]; then
      printf '  %s: %s does not match %s\n' "$f" "$hit" "$identities"
      disagree=$((disagree + 1))
    fi
  done < <(grep -oE 'workflows/[A-Za-z-]+\\?\.yml@refs/tags/[a-z]+/v' "$f")
  if grep -q . <<<"$(grep -E 'certificate-identity-regexp' "$f" | grep -vE 'workflows/|IDENTITY|identity|\$')"; then
    broad=$((broad + 1))
  fi
  if grep -q . <<<"$(grep -E "github\\\\?\.com/ReelBolt/reelbolt/'" "$f")"; then
    printf '  %s pins the whole repository\n' "$f"
    broad=$((broad + 1))
  fi
done
[ "$disagree" -eq 0 ] && check "every pinned identity in installers, scripts, docs and site agrees with infra/release-identities.txt" ok || check "every pinned identity in installers, scripts, docs and site agrees with infra/release-identities.txt" no
[ "$broad" -eq 0 ] && check "no identity pins the whole repository" ok || check "no identity pins the whole repository" no

unsigned_wf="$repo_root/.github/workflows/runner-github-release.yml"
signed_wf="$repo_root/.github/workflows/runner-release.yml"
step_hits="$(awk '/^  [a-z-]+:$/ { job=$1 } /RUNNER_UNSIGNED_UPDATE: / { print job }' "$unsigned_wf" | sort -u | tr '\n' ' ')"
tags_hits="$(awk '/^  [a-z-]+:$/ { job=$1 } /^ +TAGS: release$/ { print job }' "$unsigned_wf" | sort -u | tr '\n' ' ')"
top_env="$(awk '/^env:/ { on=1; next } /^[a-z]/ { on=0 } on' "$unsigned_wf")"
if [ "$step_hits" = "build-windows: " ] && [ "$tags_hits" = "build-linux: build-windows: " ] && ! grep -q 'UNSIGNED\|TAGS' <<<"$top_env" \
  && ! grep -q 'RUNNER_UNSIGNED_UPDATE' "$signed_wf" && grep -q -- '--signing none' "$unsigned_wf"; then
  check "the unsigned update policy is set only on the Windows build step and never in the signed runner workflow" ok
else
  check "the unsigned update policy is set only on the Windows build step and never in the signed runner workflow" no
fi

mkdir -p "$root/eng/pkg"
printf '#!/bin/sh\necho 1.2.3\n' > "$root/eng/pkg/reelbolt-engine"
tar -czf "$root/eng.tar.gz" -C "$root/eng/pkg" reelbolt-engine
bash "$scripts/check-engine-version.sh" "$root/eng.tar.gz" 1.2.3 >/dev/null 2>&1
[ "$?" -eq 0 ] && check "the engine version check accepts a matching version" ok || check "the engine version check accepts a matching version" no
bash "$scripts/check-engine-version.sh" "$root/eng.tar.gz" 1.2.4 >/dev/null 2>&1
[ "$?" -ne 0 ] && check "the engine version check refuses a different version" ok || check "the engine version check refuses a different version" no
grep -q 'check-engine-version.sh' "$repo_root/.github/workflows/engine-release.yml" && check "engine-release.yml runs the engine version check" ok || check "engine-release.yml runs the engine version check" no

unsigned_names="$(grep -c -- '-windows-amd64-unsigned\.\(msi\|zip\)' "$unsigned_wf")"
if [ "$unsigned_names" -ge 2 ] && grep -q 'name="$name-unsigned"' "$repo_root/runner/build/windows/package.sh" \
  && grep -q 'name="reelbolt-runner-$version-windows-amd64"' "$repo_root/runner/build/windows/package.sh"; then
  check "the Windows asset names match what package.sh writes for --signing none" ok
else
  check "the Windows asset names match what package.sh writes for --signing none" no
fi

doc_files=()
while IFS= read -r f; do doc_files+=("$f"); done < <(
  { printf '%s\n' "$repo_root/README.md"
    find "$repo_root/docs" "$repo_root/site" \( -name node_modules -o -name .next -o -name build -o -name out \) -prune -o -type f \( -name '*.md' -o -name '*.mdx' -o -name '*.json' -o -name '*.ts' -o -name '*.tsx' -o -name '*.html' \) -print 2>/dev/null
  } | grep -vE '/(docs-site|site)/(node_modules|\.next)/|/versioned_docs/|/version-[0-9.]+/|/\.docusaurus/' )
regexp_docs=0
missing_flags=0
for f in "${doc_files[@]}"; do
  [ -f "$f" ] || continue
  verifies="$(grep -cE '^[[:space:]]*[^[:alnum:][:space:]]?cosign verify-blob' "$f" || true)"
  [ "$verifies" -gt 0 ] || continue
  if grep -q . <<<"$(grep -nE 'certificate-identity-regexp|\[0-9\]\+\\?\.\[0-9\]\+' "$f")"; then
    printf '  %s uses a regexp or a wildcard version pattern for a cosign identity\n' "$f"
    regexp_docs=$((regexp_docs + 1))
  fi
  if [ "$verifies" -gt 0 ]; then
    for flag in 'certificate-oidc-issuer https://token.actions.githubusercontent.com' 'certificate-github-workflow-repository ReelBolt/reelbolt' 'certificate-github-workflow-trigger push'; do
      have="$(grep -c -- "--$flag" "$f" || true)"
      if [ "$have" -lt "$verifies" ]; then
        printf '  %s: %s verify command(s) but %s with --%s\n' "$f" "$verifies" "$have" "$flag"
        missing_flags=$((missing_flags + 1))
      fi
    done
  fi
done
[ "$regexp_docs" -eq 0 ] && check "no doc, README or site string pins a cosign identity with a regexp or wildcard version" ok || check "no doc, README or site string pins a cosign identity with a regexp or wildcard version" no
[ "$missing_flags" -eq 0 ] && check "every documented cosign verify command carries the issuer, repository and trigger flags" ok || check "every documented cosign verify command carries the issuer, repository and trigger flags" no

tools="$scripts/release-tools.sh"
[ "$(bash "$tools" channels 1.2.3)" = "stable beta" ] && [ "$(bash "$tools" channels 1.2.3-rc.1)" = beta ] \
  && check "a release goes to stable and beta, a pre-release to beta only" ok || check "a release goes to stable and beta, a pre-release to beta only" no

cmp_bad=0
while read -r a b want; do
  got="$(bash "$tools" version-cmp "$a" "$b")"
  [ "$got" = "$want" ] || { printf '  version-cmp %s %s = %s, want %s\n' "$a" "$b" "$got" "$want"; cmp_bad=1; }
done <<'PAIRS'
1.2.3 1.2.3 0
1.2.10 1.2.9 1
1.10.0 1.9.9 1
2.0.0 10.0.0 -1
1.2.3 1.2.3-rc.1 1
1.2.3-rc.1 1.2.3 -1
1.2.3-rc.2 1.2.3-rc.10 -1
1.2.3-rc.1 1.2.3-rc.1.1 -1
1.2.3-1 1.2.3-alpha -1
1.2.3-beta 1.2.3-alpha 1
PAIRS
[ "$cmp_bad" -eq 0 ] && check "version-cmp follows semantic version precedence" ok || check "version-cmp follows semantic version precedence" no
bash "$tools" version-cmp 1.2 1.2.3 >/dev/null 2>&1
[ "$?" -ne 0 ] && check "version-cmp refuses a version that is not dotted" ok || check "version-cmp refuses a version that is not dotted" no

d_none="$(bash "$tools" feed-decision 1.2.0)"
d_missing="$(bash "$tools" feed-decision 1.2.0 "$root/nothing.json")"
[ "$d_none $d_missing" = "replace replace" ] && check "an empty feed is filled" ok || check "an empty feed is filled" no

notes_feed="$(bash "$tools" feed-notes stable)"
grep -q 'update feed, not a product release' <<<"$notes_feed" && grep -q 'manifest.json.sig' <<<"$notes_feed" \
  && check "the rolling release notes say it is the update feed" ok || check "the rolling release notes say it is the update feed" no

manifest_bin="$root/reelbolt-manifest"
if (cd "$repo_root/runner" && go build -o "$manifest_bin" ./cmd/reelbolt-manifest) >"$root/out" 2>&1; then
  export REELBOLT_MANIFEST="$manifest_bin"
  "$manifest_bin" gen-key -out "$root/feed.key" -id test >"$root/feed-gen.txt"
  "$manifest_bin" gen-key -out "$root/other.key" -id other >"$root/other-gen.txt"
  "$manifest_bin" gen-mldsa-key -out "$root/feed-mldsa.key" >"$root/feed-mldsa-gen.txt"
  feed_pub="$(sed -n 's/^ *RUNNER_RELEASE_PUBLIC_KEY_CURRENT = //p' "$root/feed-gen.txt")"
  other_pub="$(sed -n 's/^ *RUNNER_RELEASE_PUBLIC_KEY_CURRENT = //p' "$root/other-gen.txt")"
  mldsa_pub="$(awk 'f && NF { print $1; exit } /update.ReleaseMLDSAKeyHex/ { f=1 }' "$root/feed-mldsa-gen.txt")"
  feed_key="$(cat "$root/feed.key")"
  mldsa_key="$(cat "$root/feed-mldsa.key")"

  make_dist() {
    local dir="$1" v="$2"
    mkdir -p "$dir"
    printf 'daemon %s\n' "$v" >"$dir/reelbolt-runner-$v-linux-amd64.tar.gz"
    printf 'desktop %s\n' "$v" >"$dir/reelbolt-runner-desktop_${v}_linux-amd64.tar.gz"
    printf 'msi %s\n' "$v" >"$dir/reelbolt-runner-$v-windows-amd64-unsigned.msi"
    printf 'deb %s\n' "$v" >"$dir/reelbolt-runner_${v}_amd64.deb"
    bash "$tools" sums "$dir" >/dev/null
  }

  make_dist "$root/feed-dist" 1.4.2
  bash "$tools" feed-assemble "$root/feed-dist" "$root/feed" 1.4.2 runner/v1.4.2 >/dev/null 2>"$root/out"
  if [ -f "$root/feed/stable/manifest.json" ] && [ -f "$root/feed/beta/manifest.json" ] \
    && jq -e '.artifacts | length == 3' "$root/feed/stable/manifest.json" >/dev/null \
    && jq -e '[.artifacts[].url] | all(startswith("https://github.com/ReelBolt/reelbolt/releases/download/runner/v1.4.2/"))' "$root/feed/beta/manifest.json" >/dev/null \
    && jq -e '.channel == "beta"' "$root/feed/beta/manifest.json" >/dev/null; then
    check "feed-assemble writes a stable and a beta manifest over the published assets" ok
  else
    cat "$root/out"
    check "feed-assemble writes a stable and a beta manifest over the published assets" no
  fi

  env -u RUNNER_MANIFEST_SIGNING_KEY RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" bash "$tools" feed-sign "$root/feed" >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-sign refuses to run without the signing key" ok || check "feed-sign refuses to run without the signing key" no
  RUNNER_MANIFEST_SIGNING_KEY="$feed_key" RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$other_pub" bash "$tools" feed-sign "$root/feed" >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-sign refuses a signing key that is not the stamped public key" ok || check "feed-sign refuses a signing key that is not the stamped public key" no
  RUNNER_MANIFEST_SIGNING_KEY="$feed_key" RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" RUNNER_RELEASE_PUBLIC_KEY_MLDSA="$mldsa_pub" \
    bash "$tools" feed-sign "$root/feed" >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-sign refuses an ML-DSA public key without its signing key" ok || check "feed-sign refuses an ML-DSA public key without its signing key" no

  RUNNER_MANIFEST_SIGNING_KEY="$feed_key" RUNNER_MANIFEST_MLDSA_SIGNING_KEY="$mldsa_key" RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" \
    RUNNER_RELEASE_PUBLIC_KEY_MLDSA="$mldsa_pub" bash "$tools" feed-sign "$root/feed" >"$root/sign-out" 2>&1
  rc=$?
  if [ "$rc" -eq 0 ] && [ -s "$root/feed/stable/manifest.json.sig" ] && [ -s "$root/feed/beta/manifest.json.mldsa.sig" ] \
    && ! grep -qF "$feed_key" "$root/sign-out"; then
    check "feed-sign signs every channel with both keys and prints neither" ok
  else
    cat "$root/sign-out"
    check "feed-sign signs every channel with both keys and prints neither" no
  fi

  RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" RUNNER_RELEASE_PUBLIC_KEY_MLDSA="$mldsa_pub" \
    bash "$tools" feed-verify "$root/feed-dist" "$root/feed" 1.4.2 >"$root/out" 2>&1
  [ "$?" -eq 0 ] && check "feed-verify accepts the manifests against the public keys and SHA256SUMS" ok || { cat "$root/out"; check "feed-verify accepts the manifests against the public keys and SHA256SUMS" no; }
  RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$other_pub" bash "$tools" feed-verify "$root/feed-dist" "$root/feed" 1.4.2 >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-verify refuses a manifest signed by another key" ok || check "feed-verify refuses a manifest signed by another key" no
  RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" bash "$tools" feed-verify "$root/feed-dist" "$root/feed" 1.4.3 >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-verify refuses a manifest of another version" ok || check "feed-verify refuses a manifest of another version" no
  cp "$root/feed-dist/SHA256SUMS" "$root/sums.orig"
  sed -i 's/^[0-9a-f]\{4\}\(.*-windows-amd64-unsigned.msi\)$/0000\1/' "$root/feed-dist/SHA256SUMS"
  RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" bash "$tools" feed-verify "$root/feed-dist" "$root/feed" 1.4.2 >"$root/out" 2>&1
  if [ "$?" -ne 0 ] && grep -q 'SHA256SUMS says' "$root/out"; then
    check "feed-verify refuses a manifest whose digest is not the published one" ok
  else
    check "feed-verify refuses a manifest whose digest is not the published one" no
  fi
  cp "$root/sums.orig" "$root/feed-dist/SHA256SUMS"
  printf 'X' >>"$root/feed/stable/manifest.json"
  RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" bash "$tools" feed-verify "$root/feed-dist" "$root/feed" 1.4.2 >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-verify refuses a tampered manifest" ok || check "feed-verify refuses a tampered manifest" no

  make_dist "$root/pre-dist" 1.5.0-rc.1
  bash "$tools" feed-assemble "$root/pre-dist" "$root/pre-feed" 1.5.0-rc.1 runner/v1.5.0-rc.1 >/dev/null 2>&1
  [ -f "$root/pre-feed/beta/manifest.json" ] && [ ! -e "$root/pre-feed/stable" ] \
    && check "a pre-release feed holds the beta manifest only" ok || check "a pre-release feed holds the beta manifest only" no
  rm -rf "$root/missing-dist" && mkdir -p "$root/missing-dist" && printf 'deb\n' >"$root/missing-dist/reelbolt-runner_1.4.2_amd64.deb"
  bash "$tools" feed-assemble "$root/missing-dist" "$root/missing-feed" 1.4.2 runner/v1.4.2 >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-assemble refuses a release that lacks an updatable asset" ok || check "feed-assemble refuses a release that lacks an updatable asset" no
  mkdir -p "$root/pub-dist" "$root/pub"
  make_dist "$root/pub-dist" 1.3.0
  bash "$tools" feed-assemble "$root/pub-dist" "$root/pub-feed" 1.3.0 runner/v1.3.0 >/dev/null 2>&1
  RUNNER_MANIFEST_SIGNING_KEY="$feed_key" RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" bash "$tools" feed-sign "$root/pub-feed" >/dev/null 2>&1
  pub="$root/pub/published.json"
  cp "$root/pub-feed/stable/manifest.json" "$pub"
  cp "$root/pub-feed/stable/manifest.json.sig" "$pub.sig"
  decide() { RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$feed_pub" bash "$tools" feed-decision "$@" 2>"$root/decide.err"; }
  d_older="$(decide 1.2.0 "$pub")"
  grep -q '::warning::' "$root/decide.err" && older_warned=1
  d_same="$(decide 1.3.0 "$pub")"
  d_newer="$(decide 1.3.1 "$pub")"
  d_pre="$(decide 1.3.0-rc.1 "$pub")"
  if [ "$d_older $d_same $d_newer $d_pre" = "keep replace replace keep" ] && [ -n "${older_warned:-}" ]; then
    check "the feed never moves back: an older version keeps the signed published manifest with a warning" ok
  else
    printf '  %s\n' "$d_older $d_same $d_newer $d_pre"
    check "the feed never moves back: an older version keeps the signed published manifest with a warning" no
  fi

  mkdir -p "$root/planted"
  printf '{"version":"999.0.0","channel":"stable"}' >"$root/planted/published.json"
  d_unsigned="$(decide 1.2.0 "$root/planted/published.json")"
  grep -q '::warning::.*does not verify' "$root/decide.err" && unsigned_warned=1
  cp "$pub.sig" "$root/planted/published.json.sig"
  d_badsig="$(decide 1.2.0 "$root/planted/published.json")"
  d_otherkey="$(RUNNER_RELEASE_PUBLIC_KEY_CURRENT="$other_pub" bash "$tools" feed-decision 1.2.0 "$pub" 2>/dev/null)"
  if [ "$d_unsigned $d_badsig $d_otherkey" = "replace replace replace" ] && [ -n "${unsigned_warned:-}" ]; then
    check "a planted or unverifiable published manifest is replaced with a warning, never trusted" ok
  else
    printf '  %s\n' "$d_unsigned $d_badsig $d_otherkey"
    check "a planted or unverifiable published manifest is replaced with a warning, never trusted" no
  fi
  env -u RUNNER_RELEASE_PUBLIC_KEY_CURRENT bash "$tools" feed-decision 1.2.0 "$pub" >/dev/null 2>&1
  [ "$?" -ne 0 ] && check "feed-decision refuses to judge a published manifest without the public key" ok || check "feed-decision refuses to judge a published manifest without the public key" no
  unset REELBOLT_MANIFEST
else
  cat "$root/out"
  check "the manifest tool builds for the feed checks" no
fi

value_uses="$(grep -c 'secrets\.RUNNER_MANIFEST_SIGNING_KEY }}' "$unsigned_wf")"
mldsa_uses="$(grep -c 'secrets\.RUNNER_MANIFEST_MLDSA_SIGNING_KEY }}' "$unsigned_wf")"
sign_step="$(awk '/^      - name: Sign the update manifests with the release key$/ { f=1; next } f && /^      - / { exit } f' "$unsigned_wf")"
if [ "$value_uses" -eq 1 ] && [ "$mldsa_uses" -eq 1 ] && grep -q 'secrets\.RUNNER_MANIFEST_SIGNING_KEY }}' <<<"$sign_step" \
  && grep -q "if: needs.prepare.outputs.mode == 'release'" <<<"$sign_step"; then
  check "the manifest signing key reaches one step, and only in a release run" ok
else
  check "the manifest signing key reaches one step, and only in a release run" no
fi
if grep -q -- '--prerelease' <<<"$(awk '/^      - name: Update the rolling update feed$/ { f=1; next } f && /^      - / { exit } f' "$unsigned_wf")" \
  && grep -q -- '--clobber' "$unsigned_wf" && grep -q 'feed-decision' "$unsigned_wf"; then
  check "the rolling feed release is a pre-release, uploaded with --clobber and never moved back" ok
else
  check "the rolling feed release is a pre-release, uploaded with --clobber and never moved back" no
fi

job_block() { awk -v j="  $2:" '$0 == j { f=1; print; next } f && /^  [a-z0-9-]+:$/ { exit } f' "$1"; }
publish_job="$(job_block "$unsigned_wf" publish)"
e2e_ok=1
for j in e2e-linux e2e-windows-build e2e-windows e2e-editor-analysis e2e-editor-derivatives; do
  block="$(job_block "$unsigned_wf" "$j")"
  [ -n "$block" ] || e2e_ok=0
  grep -qE '^    if:|secrets\.|environment:' <<<"$block" && e2e_ok=0
done
for want in 'needs: \[prepare, sign, e2e-linux, e2e-windows, e2e-editor-analysis, e2e-editor-derivatives\]' "needs.e2e-linux.result == 'success'" "needs.e2e-windows.result == 'success'" "needs.e2e-editor-analysis.result == 'success'" "needs.e2e-editor-derivatives.result == 'success'" "needs.sign.result == 'success'"; do
  grep -qE "$want" <<<"$publish_job" || e2e_ok=0
done
grep -qE 'always\(\)|!cancelled\(\)|failure\(\)' <<<"$publish_job" && e2e_ok=0
[ "$e2e_ok" -eq 1 ] && check "publish waits for both update E2E jobs and the editor analysis and lighter-copy E2Es, which run on every event without secrets" ok || check "publish waits for both update E2E jobs and the editor analysis and lighter-copy E2Es, which run on every event without secrets" no

[ "$failures" -eq 0 ]
