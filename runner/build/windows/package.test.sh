#!/bin/sh
# Tests for the update-policy stamp checks in package.sh. Every case is decided
# before any packaging tool runs.
set -u
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT INT TERM
fail=0

make_dist() {
	d=$work/$1
	mkdir -p "$d"
	for f in reelbolt-runner.exe reelbolt-runner-desktop.exe ffmpeg.exe ffprobe.exe THIRD_PARTY_NOTICES.md; do echo x >"$d/$f"; done
	[ -z "${2:-}" ] || echo "authenticode-policy=$2" >"$d/.update-policy"
}
make_dist unsigned unsigned-release
make_dist strict strict
make_dist nostamp ""

expect_refused() {
	name=$1
	dist=$2
	shift 2
	if msg=$(env "$@" sh "$here/package.sh" --version 1.2.3 --dist "$work/$dist" --out "$work/out" 2>&1); then
		echo "FAIL $name: accepted"
		fail=1
		return
	fi
	case "$msg" in
	*"update policy"*) echo "ok   $name" ;;
	*) echo "FAIL $name: refused for another reason: $msg"; fail=1 ;;
	esac
}



for backend in pfx trusted-signing; do
	if msg=$(sh "$here/package.sh" --version 1.2.3 --dist "$work/unsigned" --out "$work/out" --signing $backend 2>&1); then
		echo "FAIL unsigned-option dist accepted for $backend"; fail=1
	else
		case "$msg" in *"update policy 'unsigned-release'"*) echo "ok   unsigned-option dist refused for $backend" ;; *) echo "FAIL $backend: $msg"; fail=1 ;; esac
	fi
	if msg=$(sh "$here/package.sh" --version 1.2.3 --dist "$work/nostamp" --out "$work/out" --signing $backend 2>&1); then
		echo "FAIL dist without a stamp accepted for $backend"; fail=1
	else
		case "$msg" in *"update policy 'unknown'"*) echo "ok   dist without a stamp refused for $backend" ;; *) echo "FAIL $backend nostamp: $msg"; fail=1 ;; esac
	fi
done
expect_refused "option set but dist built strict" strict RUNNER_UNSIGNED_UPDATE=1
expect_refused "option set but dist has no stamp" nostamp RUNNER_UNSIGNED_UPDATE=1

exit "$fail"
