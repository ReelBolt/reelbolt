# Affiliate partners and resellers: design

Status: design for the `affiliate-partners` initiative. Operator reference (after build): [`docs/affiliates.md`](../affiliates.md).

A platform admin makes a workspace (organization) a **partner**, gives it tracked links, and sets contract terms (commission percentage, payout period, and more) that change over time with effective dates. Customers who arrive through a partner link and create an account become that partner's referred customers. Each paid payment from a referred customer earns the partner a commission; refunds and chargebacks claw it back. The partner workspace sees its links, counts and (Owner and Billing only) its money. ReelBolt records payouts but never moves money.

One switch: `AFFILIATES_ENABLED` (`Affiliates:Enabled` in the Inference API, run-time variable in `web`), default `false`. Off: every affiliate route is a bare `404`, no sweeper does anything, no menu entry shows, and existing routes return the same bytes as before. The migration adds tables and one nullable column and changes no behavior (expand-only).

## 1. Decisions and open questions

| Topic | Decision (built as such) | Needs the product owner |
|---|---|---|
| Commission mode | Per terms row: `first_payment` or `recurring` (with `recurring_months`, null = for the life of the customer). Recommended default for a new partner: recurring for 12 months. | Which default to ship in the admin form. |
| Attribution window | `attribution_window_days` per terms row, 1..90, default 30 (the first-touch cookie `rb_ft` lasts 30 days). The signup must happen within the window after the first touch. | Confirm 30. |
| Who earns | The payer organization must be the referred user's Personal org or a Team org the referred user created. | None. |
| Net amount | `AmountMinor - TaxMinor` of the payment (what the customer paid after discounts, without tax). Provider fees are not deducted. | Confirm "fees not deducted". |
| Money visibility in the partner workspace | Owner and Billing see money. Admin sees links and counts only. Member sees nothing. | Recorded decision, see section 7. |
| Referred customers shown | Pseudonymous rows only (`Customer 7`), never name, email or account id. | Privacy text, section 11. |
| Archived link | Keeps crediting accounts that already signed up through it; a signup after the archive date is not attributed. | None. |
| Currency | Per currency throughout. No conversion. A payout record is per period and currency. | None. |

## 2. Data model

All tables are API-owned (EF migration `AddAffiliatePartners`, expand-only). None of them carries the `Tenant` query filter: partner routes never take a caller-chosen partner id (the partner is the caller's active organization), and admin routes are platform-admin only. They go on the unfiltered list of `TenantBoundaryInventoryTests` with that guard written in the comment. None is granted to `powerbi_ro`.

### `affiliate_partners`
`id` uuid PK; `organization_id` uuid NULL UNIQUE, `ON DELETE SET NULL` (the partner workspace, a Team organization; Personal and Platform refused; null once the workspace was deleted after the partnership ended); `kind` text CHECK in (`affiliate`, `reseller`); `display_name` text 1..80 (the label the admin uses; the partner sees its workspace name); `created_at`, `created_by_user_id`; `archived_at` null. Kind is a label in this wave; the maths is identical.

### `affiliate_partner_terms` (append-only history)
`id`; `partner_id` FK; `effective_from` date (UTC); `commission_bps` int 0..10000 (one hundredth of a percent); `months_per_period` int CHECK in (1, 3, 6, 12); `anchor_date` date with day 1..28; `payout_delay_days` int 0..90; `earn_mode` text CHECK (`first_payment`, `recurring`); `recurring_months` int null (1..120; required null when `first_payment`; null with `recurring` = lifetime); `attribution_window_days` int 1..90; `created_at`, `created_by_user_id`. UNIQUE (`partner_id`, `effective_from`). Rows are never updated or deleted. The first row is written with the partner and its `effective_from` may be today or earlier (nothing has accrued).

### `marketing_links.affiliate_partner_id` (new nullable column)
FK to `affiliate_partners`, `ON DELETE RESTRICT`. A partner link is an ordinary `marketing_links` row: channel `partner`, medium `referral`, persona `other`-or-chosen, campaign = a slug of the partner display name, code chosen or generated (`^[a-z0-9][a-z0-9-]{1,39}$`). The closed vocabulary is untouched (both `partner` and `referral` already exist). The existing admin links page keeps listing and editing them but the partner id and the code, channel, medium and campaign stay immutable. No second tracker: `/l/{code}`, `marketing_link_daily_stats`, `user_attribution` are reused as they are.

### `affiliate_referrals`
`id`; `partner_id`; `link_id`; `user_id` UNIQUE, FK `application_users` `ON DELETE SET NULL` (null after account erasure; the row and its ledger stay for accounting); `ordinal` int (per partner, 1, 2, 3 in order of creation; the pseudonym `Customer {ordinal}`); `first_touch_at`; `signed_up_at`; `created_at`. UNIQUE (`partner_id`, `ordinal`).

### `affiliate_commission_entries` (the ledger, append-only)
`id`; `partner_id`; `referral_id`; `kind` CHECK in (`commission`, `clawback`); `state` CHECK in (`counted`, `held`); `hold_reason` null (`TAX_UNKNOWN`); `provider`; `source_kind` CHECK in (`payment`, `refund`); `source_ref` text (the provider transaction id for a payment, the provider adjustment id for a refund); `payment_provider_transaction_id` (for a clawback, the original payment); `currency_code` char(3); `base_minor` bigint (net amount the percentage was applied to, signed: negative for a clawback); `commission_bps` int (the percentage applied, snapshotted); `amount_minor` bigint signed; `occurred_at` timestamptz (the source's time); `counted_at` timestamptz (what assigns the period, see 4); `created_at`. UNIQUE (`source_kind`, `provider`, `source_ref`) for idempotency. All money is ISO 4217 minor units.

### `affiliate_payouts` (a recorded payment made outside the product)
`id`; `partner_id`; `period_start` date; `period_end` date (exclusive); `currency_code`; `amount_minor` bigint >= 0; `reference` text 1..200 (the bank or invoice reference the admin typed); `paid_at` date; `recorded_by_user_id`; `created_at`. UNIQUE (`partner_id`, `period_start`, `currency_code`). Never updated; a mistake is corrected by a new, explicit admin correction row in a later version, not in this one (documented limitation: a wrong record is fixed by the operator in the database; the audit trail is the row itself).

All new write paths are also appended to `admin_audit_events`-style logging via the existing audit helper where one exists for platform admin actions (executors check; if none, a short `affiliate_audit_events` is not added in this wave).

## 3. Attribution rule

1. A partner link is clicked (`/l/{code}`). The redirect adds `utm_content={code}` and the usual `utm_*`. No change to the redirect.
2. When the visitor signs up, the Go API already stores `user_attribution` (`utm_content` = code) from the consented `rb_ft` cookie (`capture = cookie`) or, only when `ATTRIBUTION_URL_CAPTURE_ENABLED` is on, from the URL (`capture = url`). The Go API is not changed.
3. The **referral sweeper** (an Inference API background worker, leased like the other sweepers, off when the flag is off) turns each `user_attribution` row whose `utm_content` equals the code of a partner link into an `affiliate_referrals` row, when all of these hold:
   - the partner is not archived at the account's creation time, and the account's creation time is not inside any archived interval of the partner or the link (`affiliate_partner_archive_periods`, kept after a restore);
   - the link, the partner and the terms row in effect were created at or before the account's creation time (no back-dated attribution);
   - the account was created within `attribution_window_days` (terms in effect at account creation) after `first_touch_at`; accounts with a URL capture have no first-touch time and use the account creation time itself as the touch, so the window is trivially met;
   - the user is not a platform admin and not a service account, and is not a member of the partner organization (no self referral);
   - no referral exists for the user (first wins; one user, one partner, forever).
4. A consequence to state to the operator: attribution needs either the visitor's cookie consent or `ATTRIBUTION_URL_CAPTURE_ENABLED=true`. With neither, a partner gets no credit, by design (same rule as the funnel). Partner programs should run with URL capture on; that switch has its own Privacy implications (section 11).

### Which workspace pays

A payment row in `billing_payments` carries `organization_id`. The commission attaches when that organization's `created_by_user_id` is a referred user (`affiliate_referrals.user_id`). That covers the Personal org (created for the user at signup) and any Team org the referred user creates. A Team org created by someone else is not credited, even when the referred user is a member (documented, conservative). One organization maps to one referral through its creator, so it is never credited twice.

## 4. Commission and clawback maths

All integer arithmetic, UTC, no floating point.

**Payment.** Source: a `billing_payments` row (Paddle or Stripe), read by the ledger sweeper. No change to `BillingEventProcessor`: the sweeper is set-based and idempotent over `billing_payments` and `billing_refunds` (both append-only), so the reviewer-gated billing hot path is untouched. Latency is the sweep interval (default 60 s). A payment whose organization was resolved later is picked up on the next pass.

- `net = AmountMinor - TaxMinor`. `TaxMinor` null means the provider did not say: the entry is created with `state = held`, `hold_reason = TAX_UNKNOWN`, counted in no total, and listed for the admin, who can resolve it by supplying the net (`POST .../entries/{id}/resolve`). Nothing silently falls back to gross.
- `net <= 0` earns nothing and writes no entry.
- Earning rule from the terms in effect at the payment's `occurred_at`: `first_payment` earns only the referred organization's first ever commissionable payment; `recurring` earns while the payment is within `recurring_months` months of the referral's first commissionable payment (null = always). The partner must not be archived at `occurred_at`.
- `commission_bps` is the percentage of the terms in effect at `occurred_at`.
- `amount_minor = (net * commission_bps + 5000) / 10000` (integer division, half up for positives).
- `counted_at = max(occurred_at, start of the first period after the latest paid period of that partner and currency)` (a late entry never changes a paid total, whichever period it belongs to).
- The referred user must not be a member of the partner organization at the payment's `occurred_at` (checked at earning time, not only at referral time); an entry or archived interval is never recomputed afterwards.
- A payment inside an archived interval of the partner never earns, also after the partner is restored.

**Refund or dispute.** Source: a `billing_refunds` row whose `provider_transaction_id` matches a commission entry. No matching entry: nothing is written (nothing was earned).
- Refund net: `refund_net = AmountMinor - TaxMinor` of the refund; when the refund's `TaxMinor` is null the tax is prorated from the payment: `refund_net = round(refund.AmountMinor * payment_net / payment.AmountMinor)`.
- `amount_minor = -(refund_net * original_bps + 5000) / 10000`, where `original_bps` is the percentage snapshotted on the original entry (a later percentage change never alters history).
- The sum of clawbacks of one payment never exceeds that payment's commission; excess is dropped.
- `occurred_at` is the refund's time; `counted_at` follows the same rule as above.

## 5. Payout periods and effective-dated terms

Periods are **computed**, never stored: a pure function `PayoutPeriodCalendar` from the terms history. Only `affiliate_payouts` is persisted.

- Boundaries: `anchor_date + k * months_per_period` months (the anchor day is 1..28, so no month clamping is needed). A period is `[start, end)` in UTC dates.
- Terms rows take effect from `effective_from`. A new row must have `effective_from >= today (UTC)` (no back-dating once a partner has any entry), so every period that already ended is computed forever with the terms that applied.
- A percentage, mode, delay or window change does not cut a period. A change of `months_per_period` or `anchor_date` cuts the running period at `effective_from` (a shorter period) and the new calendar takes over from there.
- Each entry is assigned to the period containing `counted_at`. It keeps its own `commission_bps`, so a period can mix two percentages.
- States, per partner and period: **open** (`now < end`), **closed** (ended, not fully paid), **paid** (every currency with a positive total has a payout row). Due date = `end + payout_delay_days` of the terms in effect at the period start.
- Period total per currency = sum of `counted` entries by `counted_at` in the period + the carry. A negative total is not paid out: the payout is `0` and the shortfall is carried into the next period's total (the carry is computed from the closed periods, never stored). A period with total zero and no entries needs no payout row.
- **Mark paid** (platform admin): `POST .../periods/{start}/payouts` with `{currency, amountMinor, reference, paidAt, totalDigest}`. The period must be ended, the amount must equal the current total and the digest (a hash of the sorted entry ids and the total) must match, else `409 STALE_TOTAL`; a second record for the same period and currency is `409 ALREADY_PAID`. Recording changes no money; it is the books.
- Nothing runs in an HTTP request that is not read or a single insert. No payout is ever triggered by the product.

## 6. API (Inference API)

Everything first checks `Affiliates:Enabled` in a resource filter (`AffiliatesEnabledFilter`); off returns a bare `404` before model binding and validation (admin routes too). Anonymous callers get `401` from `[Authorize]` first, as on every other flag-gated route. Routes use the Inference API's usual error bodies `{message, code}`. Money fields are integers in minor units plus `currencyCode`.

### Platform admin (`/api/v1/affiliates/admin`)
Every action begins with `currentUser.IsPlatformAdmin` re-read (the first statement); a non-admin gets `403`, same as `MarketingLinkAdminController`.

| Method | Path | Description |
|---|---|---|
| `GET` | `/partners` | List with status, current terms, counts, amount owed now per currency |
| `POST` | `/partners` | `{organizationId, kind, displayName, terms}`; `404` unknown org, `400 PARTNER_ORG_KIND` for non Team, `400 EFFECTIVE_FROM_FUTURE` for a first `effective_from` after today, `409 ALREADY_PARTNER` |
| `GET` / `PATCH` | `/partners/{id}` | Read; `PATCH {displayName?, kind?, archived?}` (archive stops new links, new attribution and new commission; history stays) |
| `GET` | `/organizations?q=` | Team organization search (name, slug) for the create form; no member data |
| `GET` / `POST` | `/partners/{id}/terms` | History / append (`effective_from >= today`, `409 TERMS_DATE_TAKEN`, validation `400`) |
| `GET` / `POST` | `/partners/{id}/links` | Links with clicks, signups, paying customers / create (generated or given code, `409 link_code_taken`) |
| `PATCH` | `/partners/{id}/links/{linkId}` | `{archived?, placement?, destinationPath?}` only |
| `GET` | `/partners/{id}/periods` | Computed periods with state, totals per currency, due date, payouts |
| `GET` | `/partners/{id}/periods/{start}/entries?cursor=` | Ledger rows of the period (pseudonymous customer label) |
| `POST` | `/partners/{id}/periods/{start}/payouts` | Record a payout, see 5 |
| `POST` | `/partners/{id}/entries/{entryId}/resolve` | `{netMinor}` for a `held` entry |

### Partner workspace (`/api/v1/partner`), role from the DB per call
The partner is the **active organization** of the caller. The role is read from the database in the first statement of each action (never from the token; `ICurrentUser` role as the billing controllers use it). Convention, same as the billing routes: no active organization, an organization that is not a partner, or no membership: `404`. Membership with a role that may not see the data: `403`. A platform admin has no special access here (an admin acts through the admin routes).

| Method | Path | Owner | Billing | Admin | Member |
|---|---|---|---|---|---|
| `GET /overview` | counts only | yes | yes | yes | 403 |
| `GET /links` | links with clicks, signups, paying-customer count | yes | yes | yes | 403 |
| `GET /earnings` | current period accrued, next payout date and amount, closed unpaid | yes | yes | **403** | 403 |
| `GET /periods` | past periods with totals and payouts (reference included) | yes | yes | **403** | 403 |
| `GET /customers` | `{items, hasMore, nextCursor}`: pseudonymous referred customers (`label`, `signedUpMonth` as `YYYY-MM`, `revenue`, `commission`) ordered by ordinal; query `cursor` (opaque, from `nextCursor`; a bad one is `400 INVALID_CURSOR`) and `limit` (default 100, max 500) | yes | yes | **403** | 403 |

`overview` and `links` are different DTO classes from the money DTOs (`PartnerCountsDto`, `PartnerLinkDto` carry no amount field of any kind), so an Admin cannot receive a figure by construction and not by hiding. A reflection test pins that those types have no money-named or numeric-amount member.

## 7. Roles in the partner workspace (product owner requirement)

- **Owner, Billing:** everything above, including money: earned commission, next payout amount and date, past payouts and per-customer revenue.
- **Admin:** may see the links and the **counts** (links, clicks, signups, paying customers, referred customers in total), and nothing monetary. Decision recorded: counts are not money, they help an Admin run the placement of links, and the DTO has no amount. Admin does not get the per-customer list, because that list carries a revenue column.
- **Member:** nothing; the partner area answers `403` and has no menu entry.
- **UI:** the same rules in the interface. The menu entry shows to Owner, Billing and Admin of a partner workspace; the earnings, payouts and customers tabs are not rendered for Admin (not disabled: absent). The server is the authority, the UI follows it.

## 8. Web

- Admin (platform admin, `isPlatformAdmin`): `/app/admin/partners` (list, create), `/app/admin/partners/[id]` (terms history and add terms, links, periods, period entries, record payout, held entries). Menu entry in the platform group of `NavLinks`.
- Partner workspace: `/app/partner` with tabs Links, Customers, Earnings, Payouts; the last three only for Owner and Billing. The page asks `GET /partner/overview`; `404` means the workspace is not a partner (no menu entry, page shows nothing).
- Runtime flag: `AFFILIATES_ENABLED` read per request by `web` (like `WELCOME_FLOW_ENABLED`); off hides the entries and the pages answer `404`.
- i18n: namespaces `adminPartners` and `partner` in `en` and `it`; both listed in `web/i18n/migrated/`. Money is formatted with `useFormat()` from minor units and the currency code, never by hand.

## 9. Tests (every role)

Backend: pure maths (rounding, clawback cap, proration, terms precedence), calendar (anchor, cut on cadence change, percentage change not cutting, late entry `counted_at`), sweeper idempotency (Postgres test like `BillingPaymentsBackfillPostgresTests`), attribution rules (window, archived link, archived partner, self referral, first wins, platform admin excluded, Team org by creator, Team org by another creator not credited), mark paid (`STALE_TOTAL`, `ALREADY_PAID`), flag off (every route a bare `404`), tenant inventory entries, migration guard tests. Role matrix test for the partner routes: Owner, Billing, Admin, Member, member of another org, non member, platform admin without membership, non-partner org owner, partner org archived (read only history stays), against every route, asserting status and that the Admin responses contain no money member. Web: role rendering tests (Admin sees no earnings, payouts or customers tab), admin page tests, i18n catalog.

## 10. Operations and data lifecycle

- Account erasure: `affiliate_referrals.user_id` becomes null; ledger and referral rows stay (accounting). The account export includes the user's own referral record (partner display name, link code, signup date) because it is data about the user.
- Organization deletion of a partner: the only code path that removes a workspace is the account purge of its sole member. While the partnership is active (not archived) that purge is deferred and retried at every sweep, with the reason `PARTNERSHIP_ACTIVE`. Once the partner is archived the purge proceeds: the workspace is deleted, `affiliate_partners.organization_id` becomes `NULL`, and the partner keeps its `display_name`, terms, entries and payouts. Its balance stays payable and visible to the platform admin (the admin DTO has `organizationId` null or `workspaceRemoved` true when the linked workspace is soft-deleted, shown as "workspace removed"), payouts can still be recorded and held entries resolved, it earns nothing new (it is archived), and it cannot be unarchived (`409 PARTNER_WORKSPACE_REMOVED`, also when the linked workspace is soft-deleted). The Go API's `DELETE /api/v1/orgs/{id}` answers `409 PARTNER_WORKSPACE_CANNOT_BE_DELETED` only while the partnership is active (a platform admin archives the partner first). For an archived partner it clears the link in the same transaction as the soft delete (`UPDATE affiliate_partners SET organization_id = NULL WHERE organization_id = ?`, inside a savepoint so a missing table is tolerated). It reads `affiliate_partners` with raw SQL and treats a missing table as no partner, so installs that never used the feature behave as before.
- Concurrency: recording a payout, resolving a held entry and each ledger pass take `pg_advisory_xact_lock` on the partner (sweeps lock every partner in id order after their lease), so a payout total is computed from committed state only. Audit rows are written in the same transaction as the change.
- The sweepers hold a Postgres advisory lease so replicas do not double work; the unique constraints make a double run harmless.
- Rollout: deploy with the flag off (tables exist, nothing runs), then turn it on together with the product owner. Nothing in code reads a sign-off.

## 11. Privacy and legal surface (for management; no legal text is changed here)

What the Privacy Policy and Terms would need before the feature is turned on:

1. **New recipient and purpose.** Partners receive pseudonymous information about customers they referred (a number, month of signup, the link used, whether and how much the customer paid, the commission earned). Name, email and account id are never shown. The Privacy Policy lists recipients and purposes: this is a new recipient category.
2. **Attribution basis.** Partner credit needs the first-touch cookie (consent) or `ATTRIBUTION_URL_CAPTURE_ENABLED`. The Privacy text about URL capture must be read first (that switch is already a privacy switch).
3. **Retention and erasure.** Referral and ledger rows are kept after account erasure without the account link (accounting). State the period.
4. **Partner terms (new document, not the customer Terms).** Commission rate and period set per contract; clawback on refund or dispute; net-of-tax basis; no self referral; partner responsible for its own taxes and invoicing; payouts made outside the product; ReelBolt may archive a partner and end earning.
5. **Controller or processor role.** Whether sharing per-customer revenue with a partner makes the partner an independent controller (needs the product owner and counsel).
6. **Terms of the customer Terms.** Mention that a link may be a partner link (probably nothing beyond Privacy).

The feature stays off until management has decided these.

## 12. Build plan

| Ticket | Scope |
|---|---|
| T-001 | Entities, EF config, migration, tenant inventory entries, `Affiliates:Enabled` options and wiring (compose, `.env.example`), pure libraries: `AffiliateCommissionMath`, `PayoutPeriodCalendar`, with unit tests |
| T-002 | Referral and ledger sweepers, held entries, account export and erasure handling, Postgres tests |
| T-003 | Admin API and tests |
| T-004 | Partner API with role matrix tests |
| T-005 | Web admin pages |
| T-006 | Web partner workspace pages and navigation |
| T-007 | Docs: `docs/affiliates.md`, user guide (en, it), CLAUDE.md slice, docs index |
| T-008 | Security and QA reviews, export preview gate, PR |
