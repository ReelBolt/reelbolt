#!/bin/sh
set -eu
conf="$(cd "$(dirname "$0")/.." && pwd)/locations.conf"
fail=0
ok() { echo "ok   $1"; }
ko() { echo "FAIL $1"; fail=1; }

line() { grep -n "$1" "$conf" | sed -n '1p' | cut -d: -f1; }
block_at() { awk -v n="$1" 'NR > n && /^}/ { exit } NR > n { print }' "$conf"; }

adm="$(line '^location ~ \^/api/v1/admin/(suspensions|signup-invites)')"
catch="$(line '^location /api/v1/admin/ {')"
[ -n "$adm" ] && [ -n "$catch" ] && [ "$adm" -lt "$catch" ] && ok "inference admin routes precede the admin catch-all" || ko "inference admin location must precede the catch-all"
b="$(block_at "$adm")"
echo "$b" | grep 'proxy_pass \$inference_api;' >/dev/null && ok "admin routes go to the Inference API" || ko "admin routes must proxy to \$inference_api"
echo "$b" | grep 'Authorization \$auth_header' >/dev/null && ok "admin routes translate the session cookie" || ko "admin routes must set Authorization"
block_at "$catch" | grep 'proxy_pass \$go_api;' >/dev/null && ok "the admin catch-all stays on the Go API" || ko "the admin catch-all must stay on \$go_api"

dl_conf="$(cd "$(dirname "$0")/.." && pwd)/open-beta-downloads-locations.conf"
zone_conf="$(cd "$(dirname "$0")/.." && pwd)/open-beta-downloads-zone.conf"
nginx_conf="$(cd "$(dirname "$0")/.." && pwd)/nginx.conf"
render_sh="$(cd "$(dirname "$0")/.." && pwd)/render-config.sh"

grep -q 'limit_req' "$conf" && ! grep -q 'zone=project_downloads' "$conf" && ok "locations.conf carries no project_downloads limit of its own" || ko "locations.conf must not name project_downloads"
grep -q 'include /etc/nginx/conf.d/open-beta-downloads-locations\*.conf;' "$conf" && ok "locations.conf includes the open beta download locations by glob" || ko "locations.conf lacks the open beta include"
grep -q 'include /etc/nginx/conf.d/open-beta-downloads-zone\*.conf;' "$nginx_conf" && ok "nginx.conf includes the open beta zone by glob" || ko "nginx.conf lacks the open beta zone include"
! grep -q '^[[:space:]]*limit_req_zone.*project_downloads' "$nginx_conf" && ok "nginx.conf declares no project_downloads zone itself" || ko "nginx.conf must not declare project_downloads"
grep -q 'limit_req_zone \$client_ip_key zone=project_downloads:10m rate=60r/m;' "$zone_conf" && ok "zone file: 60r/m per address" || ko "zone file wrong"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
render() {
  flag="$1"; out="$2"; mkdir -p "$out"
  cp "$dl_conf" "$out/open-beta-downloads-locations.conf"; cp "$zone_conf" "$out/open-beta-downloads-zone.conf"
  mkdir -p "$out/conf.d"
  awk '/^rm -f \/etc\/nginx\/conf.d\/open-beta-downloads-zone.conf/ { on = 1 } on { print } on && /^fi$/ { exit }' "$render_sh" \
    | sed "s|/etc/nginx|$out|g" > "$out/block.sh"
  [ -s "$out/block.sh" ] || return 1
  if [ -n "$flag" ]; then OPEN_BETA_ENABLED="$flag" sh "$out/block.sh" >/dev/null; else env -u OPEN_BETA_ENABLED sh "$out/block.sh" >/dev/null; fi
}
render "" "$work/off" && render false "$work/false" && render true "$work/on" || ko "could not render the open beta block from render-config.sh"
for off in off false; do
  [ -z "$(ls "$work/$off/conf.d")" ] && ok "flag $off: nothing rendered, no limit_req_zone and no limit_req line" || ko "flag $off must render nothing"
done
[ -z "$(ls "$work/off/conf.d")" ] && cat "$conf" | grep -v 'open-beta-downloads-locations' | grep 'project_downloads' >/dev/null && ko "flag off: project_downloads must not appear" || ok "flag off: effective config has no project_downloads"
cmp -s "$work/on/conf.d/open-beta-downloads-zone.conf" "$zone_conf" && cmp -s "$work/on/conf.d/open-beta-downloads-locations.conf" "$dl_conf" && ok "flag true: zone and locations rendered verbatim" || ko "flag true must render both files"

on_conf="$work/on_effective.conf"
cat "$conf" "$dl_conf" > "$on_conf"
conf="$on_conf"
line() { grep -n "$1" "$conf" | sed -n '1p' | cut -d: -f1; }
block_at() { awk -v n="$1" 'NR > n && /^}/ { exit } NR > n { print }' "$conf"; }
for pat in '^location ~\* \^/api/v1/projects/\[\^/\]+/(files/\[\^/\]+/download' '^location ~\* \^/api/v1/org/design-libraries'; do
  n="$(line "$pat")"
  [ -n "$n" ] || { ko "download location missing: $pat"; continue; }
  b="$(block_at "$n")"
  echo "$b" | grep 'limit_req zone=project_downloads burst=30 nodelay;' >/dev/null && ok "limited with flag on: $pat" || ko "not limited: $pat"
  echo "$b" | grep 'proxy_pass \$inference_api;' >/dev/null && echo "$b" | grep 'Authorization \$auth_header' >/dev/null && ok "proxied with auth: $pat" || ko "proxy/auth wrong: $pat"
done
list="$(dirname "$0")/streaming-routes.txt"
ctl="$(cd "$(dirname "$0")/../.." && pwd)/inference/src/ReelBolt.Inference.Api/Controllers"
if [ -d "$ctl" ]; then
  detected="$(grep -rlE 'FileContentResult|FileStreamResult|PhysicalFile|enableRangeProcessing|\bFile\(|RangedObjectStreamer|Response\.Body|ResponseStream' "$ctl" | sed "s|^$ctl/||" | sort -u)"
  listed="$(cut -d'|' -f1 "$list" | sort -u)"
  unlisted="$(printf '%s\n' "$detected" | grep -vxF "$listed" || true)"
  [ -z "$unlisted" ] && ok "every streaming controller is listed in streaming-routes.txt" || ko "streaming controller not in streaming-routes.txt: $(echo $unlisted)"
else
  ko "controllers directory missing: $ctl"
fi
regexes="$(awk '/^location ~\*? / { print NR "\t" $1 "\t" $3 }' "$conf")"
while IFS='|' read -r file route mode; do
  [ "$route" = "-" ] && continue
  hit=""
  while IFS="$(printf '\t')" read -r n _ pat; do
    if printf '%s' "$route" | grep -Ei -- "$pat" >/dev/null; then hit="$n"; break; fi
  done <<EOT
$regexes
EOT
  if [ -z "$hit" ] && [ "$mode" = "open" ]; then ok "unlimited (default /api/v1/ proxy): $route"; continue; fi
  if [ -z "$hit" ]; then ko "no regex location matches $route ($file)"; continue; fi
  if [ "$mode" = "open" ]; then
    block_at "$hit" | grep 'limit_req zone=project_downloads' >/dev/null && ko "editor route must not use the download limit: $route" || ok "not download-limited: $route"
  else
    block_at "$hit" | grep 'limit_req zone=' >/dev/null && ok "limited: $route" || ko "matched location not rate limited: $route ($file)"
  fi
done < "$list"
[ "$fail" -eq 0 ]
