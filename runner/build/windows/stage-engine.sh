#!/bin/sh
# Stage the local engine, its fonts and the editor UI into the Windows dist directory, in the layout the Linux
# package uses: reelbolt-engine.exe, fonts/ and editor-ui/ sit beside reelbolt-runner-desktop.exe, where the
# runner finds them (runner/internal/ui/engine.go).
#
#   stage-engine.sh --version 1.4.2 --dist <dir> --engine-zip <reelbolt-engine_<v>_win-x64.zip> --ui <web/.local-editor-out>
#
# --engine-zip is infra/scripts/publish-engine.sh's win-x64 archive; its .sha256 must sit beside it.
# Writes into --dist: reelbolt-engine.exe, fonts/, editor-ui/, ENGINE_LICENSE.txt
# and PAYLOAD.sha256 (sha256sum -c format: the engine, its licence, every font file and every UI file). Like the Linux package, the
# engine's appsettings files are not copied.
# Every refusal prints "stage-engine.sh: <CODE>: <reason>" and exits non-zero; nothing falls back.
set -eu

. "$(dirname -- "$0")/fonts-required.sh"

refuse() {
	echo "stage-engine.sh: $1: $2" >&2
	exit "${3:-1}"
}

version=""
dist=""
zip=""
ui=""
while [ $# -gt 0 ]; do
	case "$1" in
	--version) version=${2:-}; shift 2 ;;
	--dist) dist=${2:-}; shift 2 ;;
	--engine-zip) zip=${2:-}; shift 2 ;;
	--ui) ui=${2:-}; shift 2 ;;
	*) refuse UNKNOWN_ARGUMENT "$1" 2 ;;
	esac
done
case "$version" in
[0-9]*.[0-9]*.[0-9]*) ;;
*) refuse BAD_VERSION "'$version' is not a dotted version (1.4.2)" 2 ;;
esac
[ -n "$dist" ] && [ -d "$dist" ] || refuse DIST_MISSING "--dist must be an existing directory" 2
[ -n "$zip" ] || refuse ENGINE_ARCHIVE_MISSING "--engine-zip is required" 2
[ -f "$zip" ] || refuse ENGINE_ARCHIVE_MISSING "$zip does not exist" 2
[ -n "$ui" ] || refuse EDITOR_UI_MISSING "--ui is required" 2
[ -f "$ui/editor/local/index.html" ] || refuse EDITOR_UI_MISSING "$ui is not an exported editor (editor/local/index.html is missing)" 2
[ -d "$ui/_next" ] || refuse EDITOR_UI_INCOMPLETE "$ui has no _next/ assets" 2

zip_name=$(basename "$zip")
[ "$zip_name" = "reelbolt-engine_${version}_win-x64.zip" ] ||
	refuse ENGINE_VERSION_MISMATCH "$zip_name is not reelbolt-engine_${version}_win-x64.zip (wrong version or not the win-x64 build)"
[ -f "$zip.sha256" ] || refuse ENGINE_CHECKSUM_MISSING "$zip.sha256 does not exist"
want=$(awk '{print $1; exit}' "$zip.sha256")
got=$(sha256sum "$zip" | awk '{print $1}')
[ "$want" = "$got" ] || refuse ENGINE_CHECKSUM_MISMATCH "$zip_name is $got, its .sha256 says $want"

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT INT TERM
unzip -q "$zip" -d "$work" || refuse ENGINE_ARCHIVE_UNREADABLE "$zip_name cannot be unpacked"
engine=$(find "$work" -type f -name reelbolt-engine.exe | sed -n '1p')
[ -n "$engine" ] && [ -s "$engine" ] || refuse ENGINE_BINARY_MISSING "$zip_name holds no reelbolt-engine.exe"
[ "$(head -c 2 "$engine")" = MZ ] || refuse ENGINE_NOT_WINDOWS "reelbolt-engine.exe in $zip_name is not a Windows executable"

fonts=$(dirname -- "$engine")/fonts
for f in $REQUIRED_FONTS; do
	[ -s "$fonts/$f" ] || refuse FONTS_MISSING "$zip_name has no fonts/$f: the engine could not render text"
done
for f in $REQUIRED_FONT_LICENSES; do
	[ -s "$fonts/$f" ] || refuse FONT_LICENSES_MISSING "$zip_name has no fonts/$f"
done

license=$(dirname -- "$engine")/LICENSE
[ -s "$license" ] || refuse ENGINE_LICENSE_MISSING "$zip_name has no LICENSE: the engine (AGPL) cannot ship without it"

dist=$(CDPATH='' cd -- "$dist" && pwd)
rm -rf "$dist/editor-ui" "$dist/fonts" "$dist/ENGINE_LICENSE.txt" "$dist/PAYLOAD.sha256"
cp -R "$fonts" "$dist/fonts"
cp "$engine" "$dist/reelbolt-engine.exe"
cp "$license" "$dist/ENGINE_LICENSE.txt"
mkdir "$dist/editor-ui"
cp -R "$ui/." "$dist/editor-ui/"

(
	cd "$dist"
	{
		sha256sum reelbolt-engine.exe ENGINE_LICENSE.txt
		find editor-ui fonts -type f | LC_ALL=C sort | while IFS= read -r f; do sha256sum "$f"; done
	} >PAYLOAD.sha256
)
echo "stage-engine.sh: staged engine $version the fonts and the editor UI into $dist (PAYLOAD.sha256 written)"
