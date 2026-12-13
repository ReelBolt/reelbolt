#!/bin/sh
set -u
cd "$(dirname "$0")/.." || exit 1
DIR=$(pwd)
FAIL=0
GROUP=X25519MLKEM768
TEMPLATE="$DIR/https-server.conf.template"

grep -Eq '^[[:space:]]*(ssl_ecdh_curve|ssl_conf_command)' "$TEMPLATE" "$DIR"/*.conf "$DIR"/*.template 2>/dev/null \
    && { echo "FAIL nginx config pins ssl_ecdh_curve or ssl_conf_command (group lists must stay at the OpenSSL default)"; FAIL=1; }
grep -q '"tls_group":"\$ssl_curve"' "$DIR/nginx.conf" || { echo "FAIL analytics log_format lacks tls_group (\$ssl_curve)"; FAIL=1; }
grep -Eq '^[[:space:]]*ssl_protocols[[:space:]].*TLSv1\.3' "$TEMPLATE" || { echo "FAIL template does not enable TLSv1.3"; FAIL=1; }

if [ "${1:-}" = "--static-only" ]; then
    [ "$FAIL" -eq 0 ] && echo "pq-kex: static ok"
    exit "$FAIL"
fi

command -v docker >/dev/null 2>&1 || { echo "FAIL docker is required for the live half"; exit 1; }
if [ -n "${PQ_KEX_IMAGE:-}" ]; then
    IMAGE="$PQ_KEX_IMAGE"
else
    IMAGE="pq-kex-nginx:$$"
    docker build -q -t "$IMAGE" "$DIR" >/dev/null || { echo "FAIL nginx image build"; exit 1; }
    trap 'docker rmi -f "$IMAGE" >/dev/null 2>&1' EXIT
fi

TLS_LINES=$(grep -E '^[[:space:]]*ssl_(protocols|ciphers|prefer_server_ciphers)[[:space:]]' "$TEMPLATE")
OUT=$(docker run --rm --entrypoint sh -e "TLS_LINES=$TLS_LINES" -e "GROUP=$GROUP" "$IMAGE" -c '
set -e
v=$(openssl version | cut -d" " -f2)
case "$v" in 3.[5-9]*|3.[1-9][0-9]*|[4-9].*) ;; *) echo "NO_OPENSSL35 $v"; exit 0 ;; esac
openssl req -x509 -newkey rsa:2048 -nodes -keyout /tmp/k.pem -out /tmp/c.pem -subj /CN=pq.test -days 1 >/dev/null 2>&1
cat > /tmp/n.conf <<EOF
pid /tmp/n.pid;
events {}
http {
  access_log off;
  error_log /tmp/err.log;
  server {
    listen 8443 ssl;
    ssl_certificate /tmp/c.pem;
    ssl_certificate_key /tmp/k.pem;
$TLS_LINES
    location / { return 204; }
  }
}
EOF
nginx -c /tmp/n.conf
sleep 1
echo "OPENSSL $v"
echo "NGINX $(nginx -v 2>&1)"
openssl s_client -connect 127.0.0.1:8443 -tls1_3 -groups "$GROUP" </dev/null 2>&1
echo "---DEFAULT---"
openssl s_client -connect 127.0.0.1:8443 -tls1_3 </dev/null 2>&1
' 2>&1)

case "$OUT" in *NO_OPENSSL35*) echo "FAIL image OpenSSL is older than 3.5: $(echo "$OUT" | sed -n '1p')"; exit 1 ;; esac
HYBRID_ONLY=${OUT%%---DEFAULT---*}
DEFAULT_OFFER=${OUT#*---DEFAULT---}
echo "$HYBRID_ONLY" | grep -E "Negotiated TLS1\.3 group: *$GROUP" >/dev/null \
    || { echo "FAIL shipped nginx image + template did not negotiate $GROUP when only it is offered"; echo "$HYBRID_ONLY" | tail -5; FAIL=1; }
echo "$DEFAULT_OFFER" | grep -E "Negotiated TLS1\.3 group: *$GROUP" >/dev/null \
    || { echo "FAIL shipped nginx image + template does not prefer $GROUP with the default client groups"; FAIL=1; }
[ "$FAIL" -eq 0 ] && echo "pq-kex: ok ($(echo "$OUT" | grep '^NGINX' | sed -n '1p'), $(echo "$OUT" | grep '^OPENSSL' | sed -n '1p'))"
exit "$FAIL"
