# Key patterns: social publishing, cloud drive sync, embeddings

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

- **Social publishing** (YouTube Shorts + LinkedIn; Creator plan and above, feature `social_publishing`): org-owned accounts, OAuth+PKCE like cloud drive, refresh under a per-account Postgres advisory lock. Tables `social_accounts`, `social_posts` (named `Tenant` filter), `social_oauth_states`, `social_post_metrics`. A leased sweeper publishes; an unknown outcome is never retried; everything is re-checked at fire time. Inert until `SocialPublishing:<Platform>:ClientId`/`ClientSecret` are set (`503 provider_not_configured`); tests make no live call. See [`docs/social-publishing.md`](../../social-publishing.md), credentials [`docs/social-publishing-credentials.md`](../../social-publishing-credentials.md).
- **Cloud drive sync** (Google Drive, OneDrive/SharePoint, Dropbox): one-way, read-only; GitHub model (OAuth+PKCE, hashed single-use state, encrypted tokens).
  - Tables `cloud_storage_connections`, `cloud_storage_oauth_states`, `project_cloud_links` (migration `AddCloudStorageSync`). `source_kind` `google_drive`/`onedrive`/`dropbox`.
  - `ICloudStorageProvider` (`Services/CloudStorage/`); `CloudSyncService`, `CloudSyncWorker`, `CloudSyncSweeper` (`CloudStorage:SweepIntervalMinutes`, 0 disables).
  - No sync inside an HTTP request (`201`/`200`/`202`); progress saved every 25 files. Inert until `CloudStorage:<Provider>:ClientId`/`ClientSecret` set (`503 provider_not_configured`). See [`docs/cloud-drive-sync.md`](../../cloud-drive-sync.md).
- **Embedding** (`InferenceProviderCapability.Embedding`): `ResolveEmbeddingAsync`: explicit → default → legacy `AzureOpenAI:*` (`VectorSearch:EmbeddingDeployment`) → null.
  - `EmbeddingClientFactory`: `AzureOpenAI` and `OpenAICompatible` only; other kinds 400.
  - **DeepSeek has no embeddings API.**
  - No provider: `indexNotReady: true`, not 500. Stamps `Embedding.ModelId`.
  - **Indexed: human-readable text only** (`ProjectFileContentClassifier`, applied by summarizer and indexer before any model call). UTF-16/32 and Windows-1252 transcoded to Unicode. PNG/JPEG/GIF/WebP ≤20 MiB described by the `Vision` provider; description is both summary and embedded text (metered `UsageSource.Indexing`); no Vision provider = skipped, `NotIndexed`. PDFs: text extracted by the import-worker (`POST /v1/pdf-text`, never in the API process; cached per version; scans/oversize/worker-down are named, never silent) is then summarized and indexed like text. Every other kind: no model call, summary or vectors. See [`docs/embeddings.md`](../../embeddings.md) "What gets indexed".
  - Qdrant collection per project+model+dimension (`{projectId:N}_{model-slug}_{hash8}_{dim}`). Reindex after switching. Test embeds `"ping"`. See [`docs/embeddings.md`](../../embeddings.md).
