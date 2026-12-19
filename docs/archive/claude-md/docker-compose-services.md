# Docker Compose services

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

**Compose services:**

| Service | Image | Host Port | Internal Port | Notes |
|---------|-------|-----------|---------------|-------|
| `nginx` | Built from `./nginx` (`nginx:1.31.10-alpine` + openssl/gettext) | 80 (`APP_PORT`), 443 (`HTTPS_PORT`) | 80, 443 | Single entry point, njs cookie↔header translation, TLS termination ([`docs/tls.md`](../../tls.md)) |
| `caddy` | `caddy:2-alpine` | — (internal) | 80, 443 | ACME client only; obtains/renews cert nginx reads from `caddy_certs` volume. `tls` profile; requires `DOMAIN`/`ACME_EMAIL`. See [`docs/tls.md`](../../tls.md) |
| `site` | Built from `./site` | 127.0.0.1:3100 (dev only) | 3000 | Public marketing site (Next.js, Tailwind v4), no `depends_on` |
| `docs` | Built from `./docs-site` (named contexts `docs=./docs/user-guide`, `docs_i18n=./docs/user-guide-i18n`) | — (internal) | 80 | Docusaurus user guide only, `nginx:1.31.10-alpine`, `/docs/`; no `depends_on`. See [`docs/docs-site.md`](../../docs-site.md) |
| `web` | Built from `./web` | — (internal) | 3000 | Next.js dashboard, basePath `/app` |
| `go-api` | Built from `./api` | — (internal) | 8080 | Depends on postgres (healthy) |
| `inference` | Built from `./inference` | — (internal) | 8080 | Depends on go-api + rabbitmq; mounts `dpkeys` at `/keys` |
| `workflow-engine` | Built from `./inference` | — (internal) | 8080 | Depends on inference + rabbitmq; mounts `dpkeys` at `/keys` and `videoscratch` at `/var/tmp/reelbolt-video` (`VideoEditing:ScratchPath`); image includes `ffmpeg`/`ffprobe` |
| `sandbox-runtime` | Built from `./sandbox` (target `sandbox-runtime`) | — | — | One-shot: builds minimal untrusted image sandbox containers run, then exits. `network_mode: none` |
| `sandbox-executor` | Built from `./sandbox` (target `control-plane`) | — (internal) | 8080 | Mounts Docker socket. `reelbolt` network **only**. Requires `SANDBOX_API_TOKEN`; not proxied |
| `runner-gateway` | Built from `./sandbox` (target `runner-gateway`) | — (internal) | 8090 | **Opt-in, `fabric` profile** (`docker compose --profile fabric up -d runner-gateway`). Requires `DATABASE_URL`. See [`docs/compute-fabric.md`](../../compute-fabric.md) |
| `embeddings` | `ghcr.io/huggingface/text-embeddings-inference:cpu-1.8` | 127.0.0.1:`EMBEDDINGS_PORT` (9003) | 80 | `Qwen/Qwen3-Embedding-0.6B`, 1024-dim; volume `embeddings-hf-cache`. Not auto-wired: register an `Embedding` model capability (`Kind: OpenAICompatible`, `http://embeddings:80/v1`), then reindex. See [`docs/embeddings.md`](../../embeddings.md) |
| `postgres` | `postgres:16-alpine` | 5432 (**loopback only**) | 5432 | Volume `pgdata`, healthcheck `pg_isready` |
| `garage` | `dxflrs/garage:v2.4.1` | 9000 (**loopback only**) | 3900 (S3), 3901 (RPC), 3903 (admin, internal) | S3-compatible storage, replaced MinIO. Config `garage/garage.toml` (gitignored; copy from `garage/garage.toml.example`). App config keys remain `MinIO:*`/`MINIO_*` |
| `rabbitmq` | `rabbitmq:3-management-alpine` | 5672/15672 (**loopback only**) | 5672/15672 | Volume `rabbitmqdata`; `./rabbitmq/conf.d` read-only at `/etc/rabbitmq/conf.d` (`loopback_users = none`; `consumer_timeout = 7200000` defence-in-depth only, not a workflow duration budget) |
| `comfyui` | `${COMFYUI_IMAGE}` (operator-supplied) | 127.0.0.1:`COMFYUI_PORT` (8188) | 8188 | **`gpu` profile, off by default** (`docker compose --profile gpu up -d comfyui`); NVIDIA reservation; volumes `comfyui-models`/`comfyui-output`. Not auto-wired: register `VideoGeneration` row (`Kind: ComfyUI`, `http://comfyui:8188`). See [`docs/video-generation.md`](../../video-generation.md) "Self-hosted ComfyUI" |
| `whisper` | `ghcr.io/speaches-ai/speaches:latest-cpu` | 127.0.0.1:`WHISPER_PORT` (9002) | 8000 | Local OpenAI-Whisper-compatible ASR (CPU, int8); volume `whisper-hf-cache`. Not auto-wired: register `Transcription` row (`Kind: OpenAICompatible`, endpoint `http://whisper:8000`) |
| `qdrant` | `qdrant/qdrant:v1.19.1` | — (internal) | 6333 (REST), 6334 (gRPC) | Vector store for semantic search and assistant docs index. **Bind mount** `./data/qdrant`. See [`docs/embeddings.md`](../../embeddings.md) |
| `mcp` | Built from `./mcp` | — (internal) | 3002 (`MCP_PORT`) | MCP over HTTP (`MCP_TRANSPORT: http`). **Not proxied by nginx.** See [`docs/platform-assistant-mcp.md`](../../platform-assistant-mcp.md) |
| `decision` | ${DECISION_IMAGE:-reelbolt-decision:local} | ${DECISION_BIND_ADDRESS:-127.0.0.1}:${DECISION_PORT:-8791} | 8791 | **Opt-in, `gpu` profile** (`docker compose --profile gpu up -d decision`). Self-hosted System-One backend. In-network `http://decision:8791`. See [`docs/decision-models.md`](../../decision-models.md) |
| `autoheal` | `willfarrell/autoheal:latest` | — | — | Restarts `autoheal`-labelled unhealthy containers; mounts Docker socket. Nothing depends on it |
