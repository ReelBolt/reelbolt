# Go API endpoints

Moved verbatim from `CLAUDE.md`. Index: [README.md](README.md).

#### Go API Endpoints

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| `GET` | `/health` | Public | Health |
| `POST` | `/api/v1/auth/token` | Public | Login → JWT for active org; `403` no workspace |
| `POST` | `/api/v1/auth/signup` | Public | `SIGNUP_ENABLED` default false → `404`; provisions Personal org. Optional `persona` and `attribution {source, medium, campaign, content, term, landingPath}` (new account only; invalid = dropped, never a refusal) |
| `POST` | `/api/v1/auth/verify-email` | Public | Consume token |
| `POST` | `/api/v1/auth/resend-verification` | Public | Rate-limited |
| `POST` | `/api/v1/auth/forgot-password` | Public | Enumeration-safe |
| `POST` | `/api/v1/auth/reset-password` | Public | Sets `tokens_invalidated_at` |
| `GET` | `/api/v1/auth/invitations/{token}` | Public | Preview invite |
| `POST` | `/api/v1/auth/email-change/preview` | Public | JSON `{token}` → `{currentEmailMasked, newEmail, expiresAt}`; writes nothing; any token failure `400 EMAIL_CHANGE_TOKEN_INVALID` |
| `POST` | `/api/v1/auth/email-change/confirm` | Public | JSON `{token}` → `204`, no session; applies pending email (unverified), revokes all user tokens, ends sessions; `409 EMAIL_IN_USE`; token failure `400` |
| `POST` | `/api/v1/auth/email-change/cancel` | Public | JSON `{token}` → `204` (idempotent); unknown token `400` |
| `GET` | `/api/v1/auth/oauth/providers` | Public | `{providers, createsAccount}` |
| `GET` | `/api/v1/auth/oauth/{provider}/start` | Public | Google/GitHub; `404` unless id+secret set. Accepts `for`, `utm_source`/`utm_medium`/`utm_campaign`/`utm_content`/`utm_term` and `lp` (landing path, sanitized like `attribution.landingPath`); sanitized values ride the OAuth `state` (`<random>.<base64url JSON>`, unsigned, suffix ≤ 768 chars, nothing stored on the device); `utm_*` and `lp` only while `ATTRIBUTION_URL_CAPTURE_ENABLED`; a failed sign-in hands the same carry back on `/app/login?error=…` (`for`; `utm_*`/`lp` under the same switch) |
| `GET` | `/api/v1/auth/oauth/{provider}/callback` | Public | Verified address only; no account → `?error=oauth_no_account` when signup off; → `/app/accept-terms` |
| `POST` | `/api/v1/auth/accept-terms` | Auth | Terms/Privacy at `legal_documents` versions (F-7); other version `409` |
| `POST` | `/api/v1/auth/change-password` | Auth | Clears `must_change_password`, invalidates other sessions |
| `POST` | `/api/v1/auth/switch-org` | Auth | Non-member or Platform org `404` |
| `POST` | `/api/v1/auth/invitations/{token}/accept` | Auth | Accepts Team invite and switches |
| `DELETE` | `/api/v1/auth/email-change` | Auth | Cancel own pending email change, `204`; `GET /auth/settings` shows `pendingEmailChange` |
| `GET` | `/api/v1/workflows/stats` | Auth (org) | Active org only |
| `GET` | `/api/v1/workflows/events` | Auth (org) | Global SSE, filtered per event |
| `GET` | `/api/v1/workflows/executions/{executionId}/events` | Auth (org) | Per-execution SSE |
| `GET` | `/api/v1/projects/{projectId}/workflows/{workflowId}/executions/{executionId}/events` | Auth (org) | Legacy SSE; validates tuple |
| `GET` `POST` | `/api/v1/orgs` | Auth | List (Personal first, never Platform) / create Team (caller Owner) |
| `GET` `PATCH` `DELETE` | `/api/v1/orgs/{id}` | Org role | Delete Owner-only, refused for Personal |
| `GET` | `/api/v1/orgs/{id}/members` | Org role | Billing refused |
| `PATCH` `DELETE` | `/api/v1/orgs/{id}/members/{userId}` | Org role | Anyone may remove self |
| `POST` `GET` | `/api/v1/orgs/{id}/invites` | Org role | 7-day TTL |
| `DELETE` | `/api/v1/orgs/{id}/invites/{inviteId}` | Org role | Revoke |
| `POST` | `/api/v1/orgs/invites/accept` | Auth | Joins without switching |
| `POST` `GET` | `/api/v1/admin/users` | Platform admin | Create (temp password) / list |
| `GET` `PUT` `DELETE` | `/api/v1/admin/users/{id}` | Platform admin | Get / update / delete (cascades); `emailVerified`, `pendingEmailChange`; changed email `409 EMAIL_CHANGE_REQUIRES_USER` |
| `POST` `DELETE` | `/api/v1/admin/users/{id}/email-change` | Platform admin | `{newEmail}` → `202 {pendingEmail, expiresAt}`, confirm link to CURRENT address only (`409` unverified/unchanged/in use, `429`) / cancel `204` |

`/api/v1/orgs/*` answers **`404`**, never `403`, for non-members, nonexistent orgs and the Platform org; low role inside the org is `403`. Authority judged in org `{id}`.
