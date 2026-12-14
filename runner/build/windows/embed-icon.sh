#!/bin/sh
# Write the brand icon resource (ID 3, the one the window host loads) into Go package directories, so that
# "go build" links it into the Windows executable.
#
#   embed-icon.sh <go-package-dir>...
#
# Each directory gets rsrc_windows_amd64.syso; the caller removes it after building. Needs windres.
set -eu

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
icons=$(CDPATH='' cd -- "$here/../../assets/icons" && pwd)
[ $# -gt 0 ] || { echo "usage: embed-icon.sh <go-package-dir>..." >&2; exit 2; }

for dir in "$@"; do
	echo '3 ICON "app.ico"' | x86_64-w64-mingw32-windres --include-dir "$icons" -O coff -o "$dir/rsrc_windows_amd64.syso"
done
