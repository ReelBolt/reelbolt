# Inference provider and moderation endpoints

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

### Inference Provider Endpoints (Inference API)

Platform-admin (also `/api/v1/pricing/*`); tree provider (account) → models → capabilities → prices under `/api/v1/inference-providers` (`{base}`; not `/api/v1/admin/*`, which nginx sends to Go API). Org twin `/api/v1/org/inference-providers` (BYO, org Owner/Admin): same tree routes minus prices and consolidation report; `prices` always null. See [`docs/design/model-catalog.md`](../../design/model-catalog.md).

| Method | Path | Description |
|--------|------|-------------|
| `GET`/`POST` | `{base}` | List tree (secrets redacted) / create provider, optionally with `models` (`201`) |
| `GET`/`PUT`/`DELETE` | `{base}/{id}` | Account fields (`apiKey` omitted keeps, `""` clears) / delete (`204`; `409` while a capability under it is default; system provider `409`) |
| `POST`, `PUT`/`DELETE` | `{base}/{id}/models`, `…/models/{modelId}` | Add / edit / delete a model |
| `POST`, `PUT`/`DELETE` | `…/models/{modelId}/capabilities`, `…/capabilities/{capId}` | Add (platform: auto-priced from the price book) / edit / delete a capability |
| `POST` | `…/capabilities/{capId}/test` | Test saved capability; persists `LastTest*` |
| `POST` | `{base}/test` | Test unsaved config (`providerId` without `apiKey` reuses that key) |
| `POST` | `{base}/{id}/image-tools` | fal.ai only: picture-tool models |
| `POST` | `…/capabilities/{capId}/prices`, `…/prices/{priceId}/retire?at=` | Platform only: add price (closes the open row of same unit + variant) / end one |
| `GET` | `{base}/consolidation-report` | Platform only: providers sharing one account that would merge |
| `GET` | `{base}/selectable?capability=`, `{base}/status?capability=` | Any member: capabilities a picker may offer (`id` = capability id) / whether one is configured |
| `GET`/`PUT` | `/api/v1/pricing/settings` | `markup` (editable), `creditUsdValue` (read-only) |
| `GET` | `/api/v1/pricing/coverage`, `/api/v1/pricing/price-book?kind=&capability=&model=` | Enabled platform capabilities missing a price / add-price pre-fill |
| `GET`/`POST` | `/api/v1/pricing/multipliers` | Billing-mode multipliers (enum names in JSON) |
| `PUT` | `/api/v1/agents/{id}/inference-provider` | Set/clear override `{"inferenceProviderId": "<capability id>" \| null}`; allowed for built-ins |

`capability`: `Chat` (default), `Transcription`, `Vision`, `Decision`, `VideoGeneration`, `SpeechSynthesis`, `MusicGeneration`, `SoundEffectGeneration`, `LipSync` (fal.ai only, model must be a catalog talking head; talking heads are refused under `VideoGeneration`), `ContentModeration`, `WebSearch` (DeepSeek, Gemini, `OpenAICompatible` at api.openai.com only), `Rerank` (`OpenAICompatible` only; the docs search uses platform-managed rows only). Test per capability: `Chat` 1-token ping; `Transcription` silent WAV; `Vision` 1x1 JPEG; `Decision` `Noul` question, ok iff `> 0.9`; `VideoGeneration` one `GET` of a random MiniMax task id, creates nothing; `LipSync` and `ContentModeration` are configured-only (no ping — real content exercises it). Agent picker `AgentInferenceProviderSelect` allows `Chat` capabilities only.

### Content Moderation Endpoints (Inference API)

Platform-admin only; every action starts with an `IsPlatformAdmin` check. The switch is `ContentModeration:Enabled` (default `false`). See [`docs/content-moderation.md`](../../content-moderation.md).

| Method | Path | Description |
|--------|------|-------------|
| `GET` | `/api/v1/moderation/review-queue?state=pending&limit=100` | Review-band audit rows, newest first; `state` `pending` (default) or `all`, `limit` clamped 1..500; returns `{items,total,limit}` |
| `POST` | `/api/v1/moderation/review-queue/{id}/acknowledge` | Moves a `Pending` row to `Acknowledged`; idempotent; `400` for a `NotRequired` row. Changes no user-visible state |
| `GET` | `/api/v1/moderation/settings` | Effective, read-only moderation configuration |

The web page is `/app/admin/moderation`. Routes live under `/api/v1/moderation`, **not** `/api/v1/admin/*` (nginx sends that prefix to the Go API).
