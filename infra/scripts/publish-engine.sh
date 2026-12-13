#!/usr/bin/env bash
# Publishes reelbolt-engine as a self-contained single-file binary per runtime identifier. Per rid it
# writes DIR/<rid>/reelbolt-engine[.exe] with the appsettings*.json that must sit beside it, and
# DIR/reelbolt-engine_<version>_<rid>.tar.gz (.zip for win-*) holding the binary, the appsettings files
# and LICENSE, plus a .sha256 per archive. win-* also gets the fonts/ folder the engine renders text with,
# beside the binary and in the archive. Nothing is signed or notarised.
#
#   infra/scripts/publish-engine.sh [--out DIR] [--version X.Y.Z[-pre]] [rid ...]
#
# rids: linux-x64 linux-arm64 linux-musl-x64 win-x64 osx-arm64 osx-x64 (default: all). Without --version the
# build reports 0.0.0-dev. Output goes into a fresh private directory (mktemp -d, mode 700) whose path is
# printed unless --out is given. An existing --out must be a real directory owned by the caller; every
# existing ancestor must be owned by root or the caller, and sticky if group or others can write to it.
set -euo pipefail

scripts_dir="$(cd "$(dirname "$0")" && pwd)"
repo_root="$(cd "$scripts_dir/../.." && pwd)"
project="$repo_root/inference/src/ReelBolt.Engine.Host/ReelBolt.Engine.Host.csproj"
all_rids=(linux-x64 linux-arm64 linux-musl-x64 win-x64 osx-arm64 osx-x64)
unstamped_version="0.0.0-dev"

out=""
version=""
rids=()
while [ $# -gt 0 ]; do
  case "$1" in
    --out)
      [ $# -ge 2 ] || { echo "publish-engine: --out needs a directory" >&2; exit 2; }
      out="$2"
      shift 2
      ;;
    --version)
      [ $# -ge 2 ] || { echo "publish-engine: --version needs X.Y.Z[-pre]" >&2; exit 2; }
      version="$2"
      shift 2
      ;;
    -h | --help)
      sed -n 2,12p "$0" | sed 's/^# \{0,1\}//'
      exit 0
      ;;
    -*)
      echo "publish-engine: unknown option $1" >&2
      exit 2
      ;;
    *)
      rids+=("$1")
      shift
      ;;
  esac
done
if [ -n "$version" ] && ! [[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]]; then
  echo "publish-engine: invalid --version $version (expected X.Y.Z or X.Y.Z-prerelease)" >&2
  exit 2
fi
[ "${#rids[@]}" -gt 0 ] || rids=("${all_rids[@]}")

for rid in "${rids[@]}"; do
  case " ${all_rids[*]} " in
    *" $rid "*) ;;
    *) echo "publish-engine: unsupported rid $rid (supported: ${all_rids[*]})" >&2; exit 2 ;;
  esac
done

refuse() {
  echo "publish-engine: $1: $2" >&2
  exit 2
}

check_directory() {
  [ ! -L "$1" ] || refuse OUT_IS_SYMLINK "$1 is a symbolic link"
  [ -d "$1" ] || refuse OUT_NOT_A_DIRECTORY "$1 exists and is not a directory"
  [ -O "$1" ] || refuse OUT_NOT_OWNED "$1 is not owned by the current user"
}

check_ancestor() {
  local owner mode
  read -r owner mode < <(stat -c '%u %a' -- "$1")
  if [ "$owner" -ne 0 ] && [ "$owner" -ne "$(id -u)" ]; then
    refuse OUT_ANCESTOR_NOT_TRUSTED "$1 is owned by neither root nor the current user"
  fi
  if [ $(( 8#$mode & 8#022 )) -ne 0 ] && [ $(( 8#$mode & 8#1000 )) -eq 0 ]; then
    refuse OUT_ANCESTOR_NOT_TRUSTED "$1 is writable by group or others without the sticky bit (mode $mode)"
  fi
}

prepare_out() {
  local requested="$1" current component
  case "/$requested/" in
    */../*) refuse OUT_INVALID_PATH "$requested contains .." ;;
  esac
  case "$requested" in
    /*) ;;
    *) requested="$(pwd -P)/$requested" ;;
  esac
  current=""
  local rest="$requested"
  while [ -n "$rest" ]; do
    component="${rest%%/*}"
    if [ "$component" = "$rest" ]; then rest=""; else rest="${rest#*/}"; fi
    case "$component" in
      "" | ".") continue ;;
      "..") refuse OUT_INVALID_PATH "$requested contains .." ;;
    esac
    current="$current/$component"
    [ ! -L "$current" ] || refuse OUT_IS_SYMLINK "$current is a symbolic link"
    if [ -n "$rest" ] && [ -e "$current" ]; then
      check_ancestor "$current"
    fi
    if [ ! -e "$current" ]; then
      mkdir -m 700 -- "$current" 2>/dev/null || refuse OUT_CREATE_FAILED "cannot create $current"
      check_directory "$current"
    fi
  done
  [ -n "$current" ] || current="/"
  check_directory "$current"
  check_ancestor "/"
  local mode
  mode="$(stat -c %a -- "$current")"
  if [ $(( 8#$mode & 8#022 )) -ne 0 ]; then
    refuse OUT_WRITABLE_BY_OTHERS "$current is writable by group or others (mode $mode)"
  fi
  out="$current"
}

if [ -z "$out" ]; then
  out="$(mktemp -d)"
  echo "publish-engine: output directory $out"
else
  prepare_out "$out"
fi

inference_dir="$repo_root/inference"
echo "publish-engine: sdk $(cd "$inference_dir" && dotnet --version)"

archive_version="${version:-$unstamped_version}"
version_args=()
if [ -n "$version" ]; then
  version_args=("-p:Version=$version" "-p:InformationalVersion=$version")
fi
[ -f "$repo_root/LICENSE" ] || refuse LICENSE_MISSING "$repo_root/LICENSE does not exist"

for rid in "${rids[@]}"; do
  work="$out/obj-$rid"
  stage="$out/$rid"
  pack="$out/pack-$rid"
  rm -rf -- "$work" "$stage" "$pack"
  (cd "$inference_dir" && dotnet publish "$project" -c Release -r "$rid" "${version_args[@]}" -o "$work")

  ext=""
  case "$rid" in win-*) ext=".exe" ;; esac
  mkdir -m 755 -- "$stage" "$pack"
  cp -- "$work/reelbolt-engine$ext" "$stage/reelbolt-engine$ext"
  chmod +x -- "$stage/reelbolt-engine$ext"
  settings=()
  for f in "$work"/appsettings*.json; do
    [ -f "$f" ] || continue
    cp -- "$f" "$stage/"
    settings+=("$(basename "$f")")
  done
  [ "${#settings[@]}" -gt 0 ] || refuse APPSETTINGS_MISSING "publish of $rid produced no appsettings*.json"
  cp -- "$stage/reelbolt-engine$ext" "${settings[@]/#/$stage/}" "$pack/"
  cp -- "$repo_root/LICENSE" "$pack/LICENSE"
  extra=()
  case "$rid" in
    win-*)
      [ -f "$work/fonts/DejaVuSans.ttf" ] || refuse FONTS_MISSING "publish of $rid produced no fonts/DejaVuSans.ttf"
      cp -R -- "$work/fonts" "$stage/fonts"
      cp -R -- "$work/fonts" "$pack/fonts"
      extra=(fonts)
      ;;
  esac

  base="reelbolt-engine_${archive_version}_${rid}"
  case "$rid" in
    win-*) archive="$out/$base.zip" ;;
    *) archive="$out/$base.tar.gz" ;;
  esac
  rm -f -- "$archive" "$archive.sha256"
  case "$rid" in
    win-*) (cd "$pack" && zip -q -X -r "$archive" -- reelbolt-engine.exe "${settings[@]}" LICENSE "${extra[@]}") ;;
    *) tar --sort=name --owner=0 --group=0 --numeric-owner -C "$pack" -czf "$archive" reelbolt-engine "${settings[@]}" LICENSE ;;
  esac
  (cd "$out" && sha256sum -- "$(basename "$archive")" > "$(basename "$archive").sha256")
  rm -rf -- "$work" "$pack"
  printf '%s  %s bytes\n' "$archive" "$(stat -c %s -- "$archive")"
done
