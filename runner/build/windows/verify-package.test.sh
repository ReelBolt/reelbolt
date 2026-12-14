#!/bin/sh
# Tests for verify-package.sh: the Windows package must carry the engine and the editor UI, and match PAYLOAD.sha256.
set -u
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT INT TERM
. "$here/pe-fixture.sh"
fail=0
. "$here/fonts-required.sh"
make_fonts() {
	mkdir -p "$1/fonts/captions"
	for f in $REQUIRED_FONTS $REQUIRED_FONT_LICENSES; do echo "$f" >"$1/fonts/$f"; done
}

make_tree() {
	d=$work/$1
	mkdir -p "$d/editor-ui/editor/local" "$d/editor-ui/_next"
	for f in reelbolt-runner.exe reelbolt-runner-desktop.exe reelbolt-engine.exe; do write_pe "$d/$f" 3 14; done
	echo '<html>' >"$d/editor-ui/editor/local/index.html"
	make_fonts "$d"
	echo licence >"$d/ENGINE_LICENSE.txt"
	(cd "$d" && { sha256sum reelbolt-engine.exe ENGINE_LICENSE.txt; find editor-ui fonts -type f | sort | xargs sha256sum; } >PAYLOAD.sha256)
}

expect() {
	name=$1
	want=$2
	target=$3
	if out=$(sh "$here/verify-package.sh" "$target" 2>&1); then
		got=PASS
	else
		got=FAIL
	fi
	if [ "$want" = PASS ]; then
		[ "$got" = PASS ] && echo "ok   $name" || { echo "FAIL $name: $out"; fail=1; }
		return
	fi
	case "$out" in
	*"FAIL $want"*) [ "$got" = FAIL ] && echo "ok   $name" || { echo "FAIL $name: accepted"; fail=1; } ;;
	*) echo "FAIL $name: expected $want, got: $out"; fail=1 ;;
	esac
}

make_tree good
expect "a complete package" PASS "$work/good"

make_tree noengine
rm "$work/noengine/reelbolt-engine.exe"
expect "engine missing" ENGINE_MISSING "$work/noengine"

make_tree notpe
echo text >"$work/notpe/reelbolt-engine.exe"
expect "engine that is not a Windows executable" ENGINE_MISSING "$work/notpe"

make_tree noui
rm -r "$work/noui/editor-ui"
expect "editor UI missing" EDITOR_UI_MISSING "$work/noui"

make_tree nonext
rm -r "$work/nonext/editor-ui/_next"
expect "editor UI without assets" EDITOR_UI_INCOMPLETE "$work/nonext"

make_tree nosums
rm "$work/nosums/PAYLOAD.sha256"
expect "checksum list missing" CHECKSUM_LIST_MISSING "$work/nosums"

make_tree badengine
echo more >>"$work/badengine/reelbolt-engine.exe"
expect "engine checksum mismatch" CHECKSUM_MISMATCH "$work/badengine"

make_tree badui
echo more >>"$work/badui/editor-ui/editor/local/index.html"
expect "editor UI checksum mismatch" CHECKSUM_MISMATCH "$work/badui"

make_tree unlisted
grep -v 'reelbolt-engine.exe' "$work/unlisted/PAYLOAD.sha256" >"$work/unlisted/p" && mv "$work/unlisted/p" "$work/unlisted/PAYLOAD.sha256"
expect "engine not listed in the checksums" CHECKSUM_NOT_LISTED "$work/unlisted"

make_tree noenginelicence
rm "$work/noenginelicence/ENGINE_LICENSE.txt"
expect "engine licence missing" ENGINE_LICENSE_MISSING "$work/noenginelicence"

make_tree emptyenginelicence
: >"$work/emptyenginelicence/ENGINE_LICENSE.txt"
expect "an empty engine licence" ENGINE_LICENSE_MISSING "$work/emptyenginelicence"

(cd "$work/noenginelicence" && zip -qr "$work/nolicence.zip" .)
expect "a zip without the engine licence" ENGINE_LICENSE_MISSING "$work/nolicence.zip"

mkdir "$work/bin"
cat >"$work/bin/msiinfo" <<'STUB'
#!/bin/sh
case "$3" in
Property) [ -z "${MSI_NO_ARP:-}" ] && printf 'ARPPRODUCTICON\tReelBoltIcon.ico\r\n' ;;
Icon) mkdir -p Icon && [ -z "${MSI_NO_ICON_ROW:-}" ] && printf 'ReelBoltIcon.ico\tIcon.ReelBoltIcon.ico\r\n' ;;
*) cat "$MSI_FILES" ;;
esac
STUB
chmod +x "$work/bin/msiinfo"
: >"$work/fake.msi"
{
	printf '%s\n' reelbolt-runner.exe reelbolt-runner-desktop.exe reelbolt-engine.exe PAYLOAD.sha256 index.html
	for f in $REQUIRED_FONTS $REQUIRED_FONT_LICENSES; do echo "${f##*/}"; done
} >"$work/msi-files"
export MSI_FILES="$work/msi-files"
saved_path=$PATH
PATH=$work/bin:$PATH
expect "an MSI without the engine licence" ENGINE_LICENSE_MISSING "$work/fake.msi"
echo ENGINE_LICENSE.txt >>"$work/msi-files"
expect "a complete MSI file table" PASS "$work/fake.msi"
mkdir "$work/cwd"
(cd "$work/cwd" && sh "$here/verify-package.sh" ../fake.msi >/dev/null 2>&1)
if [ -z "$(ls -A "$work/cwd")" ]; then echo "ok   an MSI check leaves the current directory alone"; else echo "FAIL an MSI check wrote into the current directory"; fail=1; fi
export MSI_NO_ARP=1
expect "an MSI without ARPPRODUCTICON" INSTALLER_ICON_MISSING "$work/fake.msi"
unset MSI_NO_ARP
export MSI_NO_ICON_ROW=1
expect "an MSI whose ARPPRODUCTICON has no Icon row" INSTALLER_ICON_MISSING "$work/fake.msi"
unset MSI_NO_ICON_ROW
PATH=$saved_path

for exe in reelbolt-runner reelbolt-runner-desktop reelbolt-engine; do
	make_tree "noicon-$exe"
	write_pe "$work/noicon-$exe/$exe.exe" 16 24
	expect "$exe.exe without an icon" ICON_MISSING "$work/noicon-$exe"
done

make_tree nogroup
write_pe "$work/nogroup/reelbolt-runner.exe" 3
expect "icon images without an icon group" ICON_MISSING "$work/nogroup"

make_tree bare
printf 'MZ' >"$work/bare/reelbolt-runner.exe"
expect "a truncated executable" ICON_MISSING "$work/bare"

make_tree nofonts
rm -r "$work/nofonts/fonts"
expect "fonts folder missing" FONTS_MISSING "$work/nofonts"

make_tree nocaption
rm "$work/nocaption/fonts/captions/Inter-Bold.ttf"
expect "a caption font missing" FONTS_MISSING "$work/nocaption"

make_tree emptyfont
: >"$work/emptyfont/fonts/DejaVuSans.ttf"
expect "an empty font" FONTS_MISSING "$work/emptyfont"

make_tree nolicence
rm "$work/nolicence/fonts/captions/OFL-Poppins.txt"
expect "a font licence missing" FONT_LICENSES_MISSING "$work/nolicence"

make_tree unlistedfont
grep -v 'fonts/DejaVuSans.ttf' "$work/unlistedfont/PAYLOAD.sha256" >"$work/unlistedfont/p" && mv "$work/unlistedfont/p" "$work/unlistedfont/PAYLOAD.sha256"
expect "font not listed in the checksums" CHECKSUM_NOT_LISTED "$work/unlistedfont"

make_tree badfont
echo more >>"$work/badfont/fonts/DejaVuSans.ttf"
expect "font checksum mismatch" CHECKSUM_MISMATCH "$work/badfont"

shipped=$(cd "$here/../../../inference/fonts" && { cd dejavu && find . -type f ! -name UPSTREAM.md | sed 's|^\./||'; cd ../captions && find . -type f ! -name UPSTREAM.md | sed 's|^\./|captions/|'; } | LC_ALL=C sort)
required=$(printf '%s\n' $REQUIRED_FONTS $REQUIRED_FONT_LICENSES | LC_ALL=C sort)
if [ "$shipped" = "$required" ]; then echo "ok   the required list matches inference/fonts"; else echo "FAIL fonts-required.sh differs from inference/fonts: $shipped"; fail=1; fi

(cd "$work/good" && zip -qr "$work/good.zip" .)
expect "a complete package as a zip" PASS "$work/good.zip"
(cd "$work/badengine" && zip -qr "$work/bad.zip" .)
expect "a zip with a changed engine" CHECKSUM_MISMATCH "$work/bad.zip"

exit "$fail"
