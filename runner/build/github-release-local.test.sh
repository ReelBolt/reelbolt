#!/bin/sh
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
script="$here/github-release-local.sh"
fail=0

rejects() {
	if sh "$script" "$@" --plan >/dev/null 2>&1; then
		echo "FAIL accepted: $*"
		fail=1
	else
		echo "PASS rejected: $*"
	fi
}

accepts() {
	if sh "$script" "$@" --plan >/dev/null 2>&1; then
		echo "PASS accepted: $*"
	else
		echo "FAIL rejected: $*"
		fail=1
	fi
}

accepts --version 0.6.0 --out /tmp/x
accepts --version 1.4.2-pre.3 --out /tmp/x
accepts --version 10.20.30 --out /tmp/x
rejects --version v0.6.0 --out /tmp/x
rejects --version 0.6 --out /tmp/x
rejects --version 0.6.0.1 --out /tmp/x
rejects --version 0.6.0-pre --out /tmp/x
rejects --version 0.6.0-pre.x --out /tmp/x
rejects --version 01.6.0 --out /tmp/x
rejects --version '0.6.0; rm -rf /' --out /tmp/x
rejects --version '' --out /tmp/x
rejects --out /tmp/x
rejects --version 0.6.0
rejects --version
rejects --version 0.6.0 --out
rejects --version 0.6.0 --out /tmp/x --bogus
rejects --version 0.6.0 --out /tmp/x --signing-key

plan=$(sh "$script" --version 0.6.0 --out /tmp/x --plan)
for name in \
	reelbolt-runner_0.6.0_amd64.deb \
	reelbolt-runner-0.6.0-linux-amd64.tar.gz \
	reelbolt-runner-0.6.0-windows-amd64.msi \
	reelbolt-runner-0.6.0-windows-amd64.zip \
	SHA256SUMS BUILD-INFO.txt; do
	if printf '%s\n' "$plan" | grep -qx "$name"; then
		echo "PASS plan lists $name"
	else
		echo "FAIL plan lacks $name"
		fail=1
	fi
done

if sh "$script" --help 2>&1 | grep -q "not the official channel"; then
	echo "PASS help says the build is not the official channel"
else
	echo "FAIL help does not state the limits"
	fail=1
fi
exit $fail
