# Nginx reverse proxy

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

### Nginx Reverse Proxy

**Config:** `nginx/nginx.conf` (+ `nginx/locations.conf`, `nginx/http-server-dev.conf`/`http-server-redirect.conf`, `nginx/https-server.conf.template`, assembled by `nginx/docker-entrypoint.sh`) + `nginx/auth.js` (njs module)
**Single entry:** Port 80 (`APP_PORT`) and 443 (`HTTPS_PORT`), TLS terminated by nginx; see [`docs/tls.md`](../../tls.md).

| Path | Upstream | Auth |
|------|----------|------|
| `/api/v1/auth/token` | `go-api:8080` | Login response intercepted for cookie setting |
| `/api/v1/auth/*` | `go-api:8080` | Cookie → Authorization header |
| `/api/v1/admin/*` | `go-api:8080` | Cookie → Authorization header |
| `/api/v1/runners`, `/api/v1/runners/*` | `go-api:8080` | Cookie → Authorization header (pairing `start`/`poll`/`token` public on Go API) |
| `/api/v1/workflow-engine/health` | `workflow-engine:8080` | Anonymous liveness probe |
| `/api/v1/workflow-engine/*` | `inference:8080` | Cookie → Authorization header; Inference API proxies to the engine with an engine-key admin token |
| *(not routed)* `/api/v1/sandboxes/*` | — | **Deliberately not proxied.** Sandbox executor is in-cluster only, bearer `SANDBOX_API_TOKEN`. Previously proxied unauthenticated (RCE against Docker-socket container) — do not re-add |
| `/api/v1/projects/{id}/image-documents/{id}/operations` | `inference:8080` | Cookie → Authorization header; regex location, 120 s read/send so the API's 90 s `424` answers first |
| `/api/v1/marketing/{subscribe,confirm,unsubscribe}` | `inference:8080` | **Anonymous**, case-insensitive regex locations: `auth_public` (or `site_forward` with `X-ReelBolt-Site-Token`) limit keyed on `$client_ip_key` (IPv6 /64), `Authorization` blanked |
| `/api/v1/output-links/*` | `inference:8080` | **Anonymous** (token in path), `~*` location: own `output_links` zone 120r/m + burst 60, `output_links_log` (no URI, token never logged), `auth_basic off`, `Authorization` blanked, unbuffered, Range passthrough |
| `/api/v1/review-links/*` | `inference:8080` | **Anonymous** (token in path), `~*` location modelled on output links: own rate zone, log format without the URI, `auth_basic off`, `Authorization` blanked, unbuffered, Range passthrough on `…/media` (see `docs/design/guest-review-links.md`) |
| `/api/v1/public/marketplace/*` | `inference:8080` | **Anonymous** community recipe gallery, GET/HEAD only, `~*` locations: own `marketplace_list` 60r/m and `marketplace_media` 120r/m zones, `Authorization` and `Cookie` blanked, unbuffered Range on `…/preview` and `…/poster`; authenticated `/api/v1/marketplace/*` stays on the normal `/api/v1/` location |
| `/api/v1/*` | `inference:8080` | Cookie → Authorization header |
| `/l/{code}`, `/api/v1/l/{code}` | `inference:8080` (`/api/v1/l/{code}`) | **Anonymous** tracked link, one `~*` location for both paths (named capture `link_code`, never `$1`): GET/HEAD only, `auth_basic off`, `Authorization` and `Cookie` blanked, zone `link_redirect` 120r/m burst 40 per `$client_ip_key` (or `link_relay` 1200r/m burst 400 for a caller proving `X-ReelBolt-Site-Token` = `SITE_FORWARD_TOKEN`); 429/5xx → `302 /?utm_content={code}` (`@link_home`); anything else under `/l/` or `/api/v1/l/` → `302 /`. nginx reads `SITE_FORWARD_TOKEN` from its own environment (`env SITE_FORWARD_TOKEN;` in `nginx.conf`, passed by compose, fixed-time compare in `auth.js`; read at container creation, so `release.sh recycle nginx --yes` on a slot box); the header stops at nginx and decides the zone only. Path stays in the access log (a code is public). Cloudflare Pages twin: `site/functions/l/[code].ts`; its per-visitor limit is the Cloudflare rule in `infra/cloudflare/rate-limit.links.{free,pro,business}.rules.json` (each a complete list that replaces the plain `rate-limit.<plan>.rules.json`) |
| `/health` | `go-api:8080` | None |
| `/api/auth/logout` | — | Nginx clears cookies |
| `/app/*` | `web:3000` | None (dashboard, basePath `/app`) |
| `/docs/*` | `docs:80` | None (documentation site, baseUrl `/docs/`) |
| `/*` | `site:3000` | None (public marketing site) |
