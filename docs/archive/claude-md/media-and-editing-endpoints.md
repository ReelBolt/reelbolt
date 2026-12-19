# Video editing, media, output links and composition revision endpoints

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

### Video Editing Endpoints (Inference API)

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/api/v1/projects/{projectId}/step-results/{stepResultId}/artifact` | Owner | Streams `ArtifactStorageKey` JSON; key must be under `projects/{projectId}/agentFiles/video-analysis` |

See [`docs/video-editing.md`](../../video-editing.md).

### Media Endpoints (Inference API, P2)

Owner-scoped; every failure is **`404`, never `403`**. **No response carries a storage key, bucket or URL**; sources addressed by `mediaRef` (`file:<guid>` \| `step_result:<guid>`).

| Method | Path | Description |
|--------|------|-------------|
| `GET` | `/media` | Pool (cap 500): files + unregistered renders, nullable probe (ingest `source_probe_json` first, VideoAnalyze fallback; `hasAudio` in TS `MediaProbe` and C# `MediaProbeResponse`), bins, filmstrip URL |
| `GET` | `/media/{mediaRef}/derivatives` | Flat rows; **no `state` field** |
| `GET` | `/media/{mediaRef}/filmstrip` | Per-density index; sheets as owning row + 0-based index |
| `GET` | `/media/derivatives/{id}/content`, `…/{id}/sheet/{i}/content` | Stream by row id (ranged) |
| `POST` | `/media/derivatives/request` | Once per source on timeline open; `202` = published, not produced; never from hover or `GET`. Every upload path also publishes (`requestedBy: upload`). Runs take a source slot before downloading; ffmpeg/ffprobe pin `-format_whitelist` (`MediaDerivativeInputFormats`, incl. `mxf`) |
| `POST`/`GET` | `/media/{mediaRef}/analysis` | R09.1 analysis on demand: `POST {kinds:[silence\|shots\|motion\|events\|transcript\|beats], language?}` → `202 {requestId, states}` (Edit; transcript `402 INSUFFICIENT_CREDITS`); `GET` per-kind state + summary (View). Silence/shots/motion/events/beats free (`events` = typed frame-anchored events `{id,type,frame,timeSec,strength,region?,confidence,endFrame?,direction?,speed?,kind?}`; the stored result carries `MediaAnalysisJson.EventsVersion`, a row of another version, or one marked `"degraded": true` (a part of the detection failed), is still served to the Events lane, marked `outdated: true`, and is never a cache hit, so the next run replaces it; the helpers read a degraded row of the current version but never a row of another version); transcript metered (`AsrAudioSeconds`); cached by file digest per organization |
| `POST` | `/media/{mediaRef}/analysis/estimate` | `{billingEnabled, credits, seconds, balanceCredits, affordable, cached, unavailableReason}`; the balance read is lock-free |
| `GET` | `/media/{mediaRef}/analysis/{kind}` | The data (silence ranges, shots, motion windows, transcript words with `estimated`, beat grid (per-beat times, downbeats, tempo, drop, confidence)); `409` until ready; bounded |
| `GET`/`POST` | `/media/bins`, `/media/bins/{binId}/items` | List/create bins; resolved pins / pin a source |
| `PATCH`/`DELETE` | `/media/bins/{binId}`, `…/items/{itemId}` | Rename/reparent (`400` on cycle) / soft-delete. Smart bin: `POST …/items` → `400 smartBinReadOnly` |
| `GET`/`PUT` | `/media/annotations`, `/media/annotations/{mediaRef}` | Keywords, note, colour label, favourite, flag; `201` create / `200` update |

Design: [`docs/editor.md`](../../editor.md).

- **Serving project files and imports.** `SafeContentPolicy` (`ReelBolt.Inference.Api.Services.Storage`)
  serves a file `inline` only for a small MIME allowlist with a matching extension, else
  `application/octet-stream` + `attachment`, and every stream carries `nosniff`,
  `sandbox; default-src 'none'`, `same-origin` and `no-referrer` headers. `BoundedTextReader` caps
  indexer reads (`FileIndexing:MaxTextBytes`, 4194304, text only) and summarizer reads
  (`FileSummarization:MaxTextBytes`, 524288); `FileSummaryPromptBuilder` fences content between
  `[FILE CONTENT]`/`[END FILE CONTENT]`; `SafeZipReader` is the only zip reader. `.ts`/`.mts`/`.cts` are typed by their bytes
  (`TransportStreamMimeSniffer`, Shared: an MPEG-TS sync pattern stays video, text becomes `text/plain`) at upload completion,
  form upload, URL import, GitHub/cloud sync and the write tools; `TransportStreamMimeBackfill` re-types old rows at startup
  (`ProjectFiles:TransportStreamBackfill:*`). See
  [`docs/design-system-security.md`](../../design-system-security.md).

### Output Links and URL Import Endpoints (Inference API)

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/api/v1/output-links/{token}` | **Anonymous** capability URL | Minted by `GetOutput` (`OutputLink.v1` HMAC; TTL `OutputLinks:DefaultTtlMinutes` 15, max 60). Re-checks View on every fetch; Range + `SafeContentPolicy`; any failure = same 404. Never log the token |
| `POST` | `/api/v1/projects/{id}/files/import-url` | Edit, verified email | `{url, fileName?, directoryPath?}` public https only (`GeneratedClipUrlGuard`, ≤3 redirects) → `201`; `400`/`413`/`422` `{message, code}` (`IMPORT_URL_REFUSED`/`IMPORT_TOO_LARGE`/`IMPORT_FAILED`/`IMPORT_TIMEOUT`/`STORAGE_QUOTA_EXCEEDED`) |

Run rate limit (`RUN_RATE_LIMITED`, two buckets by `RunRateClassifier`, deny-by-default): [`docs/metering-and-billing.md`](../../metering-and-billing.md). Output resolution report (`outputResolution` on render steps, `StepResult` video source): [`docs/video-editing.md`](../../video-editing.md).

- **Guest review links** (Wave 4): capability URL pinned to one render, hash-only token (never stored or logged in clear), any failure = the same 404, notifications category `review_activity`. Owner routes are in the Edit Timeline table; contract in [`docs/editor.md`](../../editor.md) "Guest review links".

### Composition Revision Endpoints (Inference API)

Project-scoped; 404 across tenants. See [`docs/composition-revisions.md`](../../composition-revisions.md).

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/api/v1/projects/{projectId}/executions/{executionId}/revisions` | View | Lineage: `availability`, `canRevise`, versions, revisions, `estimate` |
| `POST` | same | Edit | `{instruction, targets?, fromVersionId?, mode?}` → `201`. `402 INSUFFICIENT_CREDITS`; `409 RUN_NOT_FINISHED`/`WORKSPACE_UNAVAILABLE`; `429 REVISION_RATE_LIMITED` |
