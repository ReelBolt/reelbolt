# Free open beta: operator runbook

The free open beta is one switch plus two provider switches. All default to the current behavior, so a
deployment that sets nothing is unchanged.

## The flags

| Variable | Default | Config key | Read by |
|---|---|---|---|
| `OPEN_BETA_ENABLED` | `false` | `OpenBeta:Enabled` | Inference API, workflow engine, web |
| `PLATFORM_PROVIDERS_FOR_CUSTOMERS` | `true` | `Providers:PlatformServesCustomers` | Inference API, workflow engine |
| `PLATFORM_PROVIDER_ORG_ALLOWLIST` | empty | `Providers:PlatformOrgAllowlist` | Inference API, workflow engine |
| `NEXT_PUBLIC_OPEN_BETA` | `false` | build argument of `site` | marketing site (build time) |

- `OPEN_BETA_ENABLED=true`: every organization gets the free `open-beta` plan, payment routes answer a bare
  404, and no Paddle or Stripe key is needed (`host.sh check-env` skips them). Usage is still recorded.
  Never combine it with `BILLING_ENABLED=true`: `host.sh check-env` and the services refuse it.
  The `open-beta` plan must be seeded in the catalog first; without it the services refuse to resolve entitlements.
  The customer-visible estimate is always the catalog list price times units, never the recorded provider cost (`CostUsd`, admin only).
- `PLATFORM_PROVIDERS_FOR_CUSTOMERS=false`: takes effect only with the provider-visibility change that follows in
  this release series; until that build is deployed the flag changes nothing. Organizations can only use providers they connected themselves.
  Moderation, the CSAM check and docs search keep running on the platform.
- `PLATFORM_PROVIDER_ORG_ALLOWLIST`: takes effect only with the same provider-visibility change. Comma-separated organization ids that still use platform providers
  while the previous flag is `false`. Use it for the operator organization.
- `NEXT_PUBLIC_OPEN_BETA` is inlined at build time. It is passed as a build argument in
  `docker-compose.yml` and `.github/workflows/deploy.yml` (repository variable `NEXT_PUBLIC_OPEN_BETA`).
  Rebuild `site` after changing it.

The Inference API and the engine must hold the same values on both hosts. Recreate the services through the
normal release path; a plain restart does not re-read `.env`.

## Staged order

1. Deploy the build with every flag at its default. Nothing changes.
2. Run the pre-switch listing below and settle every paid subscription at the payment provider first.
3. Once the provider-visibility change is deployed, set `PLATFORM_PROVIDERS_FOR_CUSTOMERS=false` and `PLATFORM_PROVIDER_ORG_ALLOWLIST=<operator org id>` on both
   hosts. Recreate the Inference API and the engine. Check a customer organization is refused and the operator
   organization still runs.
4. Set `OPEN_BETA_ENABLED=true` and `BILLING_ENABLED=false` on both hosts. Run `host.sh check-env`.
   Recreate the Inference API, the engine and web.
5. Set the repository variable `NEXT_PUBLIC_OPEN_BETA=true`, rebuild and deploy `site`.
6. Smoke test: sign up, connect a key, run a workflow, open the usage page, confirm the payment routes answer 404.

The Paddle webhook allowlist in nginx is left as is.

## Rollback

1. Set `OPEN_BETA_ENABLED=false` (and `NEXT_PUBLIC_OPEN_BETA=false`, rebuild `site`).
2. Set `PLATFORM_PROVIDERS_FOR_CUSTOMERS=true` and clear the allowlist.
3. Recreate the Inference API, the engine and web on both hosts. Plans, subscriptions and usage rows were not
   changed by the switch, so entitlements return to what they were.
4. Re-enable `BILLING_ENABLED` only through `docs/billing.md`.

## Pre-switch listing (read-only, ops only)

Subscriptions that hold a provider and are Active. Run it with a read-only role.

```sql
SELECT s.organization_id,
       p.key AS plan_key,
       s.provider,
       s.provider_subscription_id,
       s.status,
       s.period_end,
       s.cancel_at_period_end
FROM subscriptions s
JOIN plans p ON p.id = s.plan_id
WHERE s.provider IS NOT NULL
  AND s.status = 'Active'
ORDER BY s.period_end;
```

Every row must be settled at the payment provider before step 3.

## What stays on the platform

- Content moderation and the CSAM hash check.
- Docs search embeddings.
- Compute: ffmpeg, renders, imports and storage quotas.

## Named refusals when a customer has no key

With `PLATFORM_PROVIDERS_FOR_CUSTOMERS=false`, a customer organization (not in the allowlist) sees only its own
providers. A missing capability is refused by name, never degraded quietly. All of them are class `UserInput`
(nothing is refunded as a platform fault) and tell the person to "Add your own key under AI providers".

| Code | Where it appears |
|---|---|
| `NO_CHAT_PROVIDER` | every chat path: agent steps, brief splitter, designer, revisions, workflow assistant, assistant chat; REST `no_chat_provider` (post text, timeline proposals) |
| `NO_TRANSCRIPTION_PROVIDER` | VideoAnalyze transcription (also when optional) |
| `NO_VISION_PROVIDER` | VideoAnalyze captions; a file the summarizer could not describe carries it as its not-indexed reason |
| `NO_EMBEDDING_PROVIDER` | vector search and file indexing |
| `SEGMENTATION_NO_PROVIDER` | object tracking targets |
| `NO_IMAGE_PROVIDER` | image generation |

Safety paths keep a platform view: content moderation, its transcription, the platform docs index and rerank,
CSAM scanning, and the guardrail and input screeners. They return a verdict only, never text a customer can read, so
they are no free general-purpose model. Avatar builds and deferred upload transcripts run in the project's
organization scope and refuse by name like any other customer path; an avatar build whose organization cannot be read fails closed with `AVATAR_BUILD_ORGANIZATION_MISSING` and never runs under system scope. Default (`true`) behaves exactly as before.
