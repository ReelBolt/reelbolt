#!/bin/sh
# Verify a Windows runner package: the dist tree (or the .zip made from it) must carry the daemon,
# the window host, the local engine and its licence, its fonts and their licences, the editor UI, and PAYLOAD.sha256 must match every payload file.
#
#   verify-package.sh <dist-directory | package.zip | package.msi>
#
# Each problem prints "FAIL <CODE>: <reason>"; the exit status is 1 when there is any. An .msi is
# checked for its file table and its Installed-apps icon only (needs msiinfo), since the checksum list lives in the zip/dist.
# The first-party executables of a tree or zip must each carry an icon resource (needs perl).
set -u

. "$(dirname -- "$0")/fonts-required.sh"

[ $# -eq 1 ] || { echo "usage: verify-package.sh <dist-directory | package.zip | package.msi>" >&2; exit 2; }
input=$1
[ -e "$input" ] || { echo "verify-package.sh: $input does not exist" >&2; exit 2; }

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT INT TERM
problems=0
fail() {
	echo "FAIL $1: $2"
	problems=$((problems + 1))
}

case "$input" in
*.msi)
	command -v msiinfo >/dev/null 2>&1 || { echo "verify-package.sh: msiinfo is not on PATH" >&2; exit 2; }
	files=$(msiinfo export "$input" File 2>/dev/null)
	for f in reelbolt-runner.exe reelbolt-runner-desktop.exe reelbolt-engine.exe PAYLOAD.sha256; do
		case "$f" in
		reelbolt-engine.exe) code=ENGINE_MISSING ;;
		*) code=PACKAGE_FILE_MISSING ;;
		esac
		printf '%s\n' "$files" | grep "$f" >/dev/null || fail "$code" "$f is not in the MSI file table"
	done
	printf '%s\n' "$files" | grep -F ENGINE_LICENSE.txt >/dev/null || fail ENGINE_LICENSE_MISSING "ENGINE_LICENSE.txt is not in the MSI file table"
	for f in $REQUIRED_FONTS; do
		printf '%s\n' "$files" | grep -qF "${f##*/}" || fail FONTS_MISSING "fonts/$f is not in the MSI file table"
	done
	for f in $REQUIRED_FONT_LICENSES; do
		printf '%s\n' "$files" | grep -qF "${f##*/}" || fail FONT_LICENSES_MISSING "fonts/$f is not in the MSI file table"
	done
	printf '%s\n' "$files" | grep -q "index.html" || fail EDITOR_UI_MISSING "no editor UI file (index.html) in the MSI file table"
	case "$input" in /*) msi=$input ;; *) msi=$PWD/$input ;; esac
	icon=$(msiinfo export "$input" Property 2>/dev/null | tr -d '\r' | awk -F '\t' '$1 == "ARPPRODUCTICON" { print $2 }')
	if [ -z "$icon" ] || ! (cd "$work" && msiinfo export "$msi" Icon 2>/dev/null) | cut -f1 | grep -xF "$icon" >/dev/null; then
		fail INSTALLER_ICON_MISSING "the MSI has no ARPPRODUCTICON naming an entry of its Icon table"
	fi
	if [ "$problems" -ne 0 ]; then
		echo "verify-package.sh: $input is incomplete ($problems problem(s))" >&2
		exit 1
	fi
	echo "verify-package.sh: $input is complete"
	exit 0
	;;
*.zip)
	unzip -q "$input" -d "$work/tree" || { echo "verify-package.sh: $input cannot be unpacked" >&2; exit 2; }
	tree=$work/tree
	;;
*)
	[ -d "$input" ] || { echo "verify-package.sh: $input is not a directory, .zip or .msi" >&2; exit 2; }
	tree=$input
	;;
esac

is_pe() { [ "$(head -c 2 "$1" 2>/dev/null)" = MZ ]; }

for f in reelbolt-runner.exe reelbolt-runner-desktop.exe; do
	if [ -f "$tree/$f" ] && is_pe "$tree/$f"; then echo "ok   $f"; else fail PACKAGE_FILE_MISSING "$f is missing or not a Windows executable"; fi
done
if [ -f "$tree/reelbolt-engine.exe" ] && is_pe "$tree/reelbolt-engine.exe"; then
	echo "ok   reelbolt-engine.exe"
else
	fail ENGINE_MISSING "reelbolt-engine.exe is missing or not a Windows executable: the runner cannot start the local editor"
fi
command -v perl >/dev/null 2>&1 || { echo "verify-package.sh: perl is not on PATH" >&2; exit 2; }
for f in reelbolt-runner.exe reelbolt-runner-desktop.exe reelbolt-engine.exe; do
	[ -f "$tree/$f" ] && is_pe "$tree/$f" || continue
	if perl "$(dirname -- "$0")/pe-has-icon.pl" "$tree/$f"; then echo "ok   $f icon"; else fail ICON_MISSING "$f has no icon resource"; fi
done
if [ -s "$tree/ENGINE_LICENSE.txt" ]; then echo "ok   ENGINE_LICENSE.txt"; else fail ENGINE_LICENSE_MISSING "ENGINE_LICENSE.txt is missing or empty: the engine (AGPL) cannot ship without its licence"; fi
fonts_bad=0
for f in $REQUIRED_FONTS; do
	[ -s "$tree/fonts/$f" ] || { fail FONTS_MISSING "fonts/$f is missing or empty: the engine refuses to render text (FONT_NOT_AVAILABLE)"; fonts_bad=1; }
done
for f in $REQUIRED_FONT_LICENSES; do
	[ -s "$tree/fonts/$f" ] || { fail FONT_LICENSES_MISSING "fonts/$f is missing or empty: a font cannot ship without its licence"; fonts_bad=1; }
done
[ "$fonts_bad" -ne 0 ] || echo "ok   fonts"
if [ -f "$tree/editor-ui/editor/local/index.html" ]; then
	if [ -d "$tree/editor-ui/_next" ]; then echo "ok   editor-ui"; else fail EDITOR_UI_INCOMPLETE "editor-ui has no _next/ assets"; fi
else
	fail EDITOR_UI_MISSING "editor-ui/editor/local/index.html is missing: the runner cannot serve the local editor"
fi

if [ ! -f "$tree/PAYLOAD.sha256" ]; then
	fail CHECKSUM_LIST_MISSING "PAYLOAD.sha256 is missing"
else
	needed="reelbolt-engine.exe ENGINE_LICENSE.txt editor-ui/editor/local/index.html"
	for f in $REQUIRED_FONTS $REQUIRED_FONT_LICENSES; do needed="$needed fonts/$f"; done
	for need in $needed; do
		grep -q "  $need\$" "$tree/PAYLOAD.sha256" || fail CHECKSUM_NOT_LISTED "$need is not listed in PAYLOAD.sha256"
	done
	bad=$(cd "$tree" && sha256sum -c PAYLOAD.sha256 2>&1 | grep -v ': OK$' || true)
	if [ -n "$bad" ]; then
		printf '%s\n' "$bad" | while IFS= read -r line; do echo "FAIL CHECKSUM_MISMATCH: $line"; done
		problems=$((problems + 1))
	else
		echo "ok   PAYLOAD.sha256"
	fi
fi

if [ "$problems" -ne 0 ]; then
	echo "verify-package.sh: $input is incomplete ($problems problem(s))" >&2
	exit 1
fi
echo "verify-package.sh: $input is complete"
