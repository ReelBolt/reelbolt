#!/bin/sh
# Tests for stage-engine.sh: every refusal is named and the staged tree passes verify-package.sh.
set -u
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT INT TERM
. "$here/pe-fixture.sh"
fail=0

mkdir -p "$work/ui/editor/local" "$work/ui/_next" "$work/e"
echo '<html>' >"$work/ui/editor/local/index.html"
write_pe "$work/e/reelbolt-engine.exe" 3 14
echo licence >"$work/e/LICENSE"
. "$here/fonts-required.sh"
make_fonts() {
	mkdir -p "$1/fonts/captions"
	for f in $REQUIRED_FONTS $REQUIRED_FONT_LICENSES; do echo "$f" >"$1/fonts/$f"; done
}
make_fonts "$work/e"
(cd "$work/e" && zip -qr "$work/reelbolt-engine_1.2.3_win-x64.zip" reelbolt-engine.exe LICENSE fonts)
(cd "$work" && sha256sum reelbolt-engine_1.2.3_win-x64.zip >reelbolt-engine_1.2.3_win-x64.zip.sha256)
mkdir "$work/dist"

stage() { sh "$here/stage-engine.sh" --version 1.2.3 --dist "$work/dist" --engine-zip "$work/reelbolt-engine_1.2.3_win-x64.zip" --ui "$work/ui" 2>&1; }

expect_code() {
	name=$1
	code=$2
	shift 2
	if msg=$(sh "$here/stage-engine.sh" "$@" 2>&1); then
		echo "FAIL $name: accepted"
		fail=1
		return
	fi
	case "$msg" in *"$code"*) echo "ok   $name" ;; *) echo "FAIL $name: expected $code, got: $msg"; fail=1 ;; esac
}

zip_ok=$work/reelbolt-engine_1.2.3_win-x64.zip
expect_code "no ui" EDITOR_UI_MISSING --version 1.2.3 --dist "$work/dist" --engine-zip "$zip_ok" --ui "$work/nope"
expect_code "no archive" ENGINE_ARCHIVE_MISSING --version 1.2.3 --dist "$work/dist" --engine-zip "$work/nope.zip" --ui "$work/ui"
expect_code "wrong version" ENGINE_VERSION_MISMATCH --version 1.2.4 --dist "$work/dist" --engine-zip "$zip_ok" --ui "$work/ui"

cp "$zip_ok" "$work/reelbolt-engine_1.2.4_win-x64.zip"
expect_code "no checksum file" ENGINE_CHECKSUM_MISSING --version 1.2.4 --dist "$work/dist" --engine-zip "$work/reelbolt-engine_1.2.4_win-x64.zip" --ui "$work/ui"
echo "$(printf 0%.0s $(seq 64))  x" >"$work/reelbolt-engine_1.2.4_win-x64.zip.sha256"
expect_code "checksum mismatch" ENGINE_CHECKSUM_MISMATCH --version 1.2.4 --dist "$work/dist" --engine-zip "$work/reelbolt-engine_1.2.4_win-x64.zip" --ui "$work/ui"

mkdir "$work/noexe"
echo x >"$work/noexe/other.txt"
(cd "$work/noexe" && zip -q "$work/reelbolt-engine_1.2.5_win-x64.zip" other.txt)
(cd "$work" && sha256sum reelbolt-engine_1.2.5_win-x64.zip >reelbolt-engine_1.2.5_win-x64.zip.sha256)
expect_code "archive without the engine" ENGINE_BINARY_MISSING --version 1.2.5 --dist "$work/dist" --engine-zip "$work/reelbolt-engine_1.2.5_win-x64.zip" --ui "$work/ui"

bad_archive() {
	name=$1
	code=$2
	version=$3
	remove=$4
	rm -rf "$work/bad"
	cp -R "$work/e" "$work/bad"
	rm -r "$work/bad/$remove"
	(cd "$work/bad" && zip -qr "$work/reelbolt-engine_${version}_win-x64.zip" .)
	(cd "$work" && sha256sum "reelbolt-engine_${version}_win-x64.zip" >"reelbolt-engine_${version}_win-x64.zip.sha256")
	expect_code "$name" "$code" --version "$version" --dist "$work/dist" --engine-zip "$work/reelbolt-engine_${version}_win-x64.zip" --ui "$work/ui"
}
bad_archive "archive without fonts" FONTS_MISSING 1.2.6 fonts
bad_archive "archive without a caption font" FONTS_MISSING 1.2.7 fonts/captions/Anton-Regular.ttf
bad_archive "archive without a font licence" FONT_LICENSES_MISSING 1.2.8 fonts/LICENSE-DejaVu.txt

bad_archive "archive without the engine licence" ENGINE_LICENSE_MISSING 1.2.9 LICENSE

if msg=$(stage); then
	if grep -q "  ENGINE_LICENSE.txt\$" "$work/dist/PAYLOAD.sha256" && cmp -s "$work/e/LICENSE" "$work/dist/ENGINE_LICENSE.txt"; then echo "ok   engine licence staged and listed"; else echo "FAIL engine licence not staged or not listed"; fail=1; fi
	if diff -r "$work/e/fonts" "$work/dist/fonts" >/dev/null 2>&1; then echo "ok   fonts staged beside the engine"; else echo "FAIL fonts are not staged beside the engine"; fail=1; fi
	write_pe "$work/dist/reelbolt-runner.exe" 3 14
	cp "$work/dist/reelbolt-engine.exe" "$work/dist/reelbolt-runner-desktop.exe"
	if sh "$here/verify-package.sh" "$work/dist" >/dev/null 2>&1; then echo "ok   a staged dist verifies"; else echo "FAIL a staged dist does not verify"; fail=1; fi
else
	echo "FAIL staging a good engine: $msg"
	fail=1
fi

exit "$fail"
