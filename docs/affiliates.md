# Affiliate partners and resellers

Operator reference for the partner program. The contract is [`design/affiliate-partners.md`](design/affiliate-partners.md); the partner-facing page is [`user-guide/partners/partner-workspace.md`](user-guide/partners/partner-workspace.md).

A platform admin makes a Team workspace a partner, gives it tracked links and sets contract terms. Customers who sign up through a partner link are that partner's referred customers. Each paid payment from a referred customer earns a commission; refunds and chargebacks claw it back. ReelBolt records payouts but never moves money.

## Turn it on

| Variable | Default | Service | Kind | Effect |
|---|---|---|---|---|
| `AFFILIATES_ENABLED` | `false` | Inference API (`Affiliates:Enabled`) and `web` | Run-time | Off: every affiliate route is a bare `404`, no sweeper does anything, no menu entry shows, existing routes return the same bytes as before |
| `ATTRIBUTION_URL_CAPTURE_ENABLED` | `false` | Go API | Run-time | Without it, credit needs the visitor's cookie consent. |

The migration `AddAffiliatePartners` is expand-only: new tables and one nullable column (`marketing_links.affiliate_partner_id`). Deploy with the flag off, then turn it on.

Before enabling, review the Privacy Policy against the list in [Privacy checklist](#privacy-checklist). Nothing in code reads a sign-off.

## Set up a partner

1. Open `/app/admin/partners` as a platform admin and create a partner from a Team workspace (Personal and Platform workspaces are refused).
2. Fill the first terms row: commission percentage, mode (`first_payment` or `recurring`, with `recurring_months`; empty means the life of the customer), payout period (1, 3, 6 or 12 months), anchor day (1 to 28), payout delay (0 to 90 days) and attribution window (1 to 90 days, default 30).
3. Add links on the partner page. A partner link is an ordinary tracked link (channel `partner`, medium `referral`); `/l/{code}`, daily stats and `user_attribution` are reused.
4. Give the partner workspace Owner or Billing members the earnings view; see roles below.

Terms are append-only and take effect from `effective_from`, which must be today or later. A percentage, mode, delay or window change does not cut the running period; a change of period length or anchor does.

## How credit and money work

- A referral sweeper turns each `user_attribution` row whose `utm_content` is a partner link code into a referral. It refuses archived partners and links, signups outside the window, platform admins, service accounts, members of the partner workspace, and users who already have a referral (first wins). It also refuses a link, a partner or a terms row that was created after the account (no back-dated attribution), and a signup that falls inside any interval in which the partner or the link was archived, even after it was restored.
- Archive history is kept in `affiliate_partner_archive_periods` (one row per archive, closed at the restore, never deleted). Restoring a partner or link does not credit anything that happened while it was archived.
- A referred user who later becomes a member of the partner workspace earns nothing from payments made at or after that membership; earlier payments keep their commission.
- The partner earns on payments of the organization the referred user created (their Personal workspace or a Team workspace they created). A Team workspace created by someone else is not credited.
- Net amount is `AmountMinor - TaxMinor`; provider fees are not deducted. All money is integer ISO 4217 minor units, per currency, with no conversion.
- `amount_minor = (net * commission_bps + 5000) / 10000`.
- A payment with unknown tax creates a `held` entry (`TAX_UNKNOWN`) that counts in no total. Resolve it with the net amount from the partner page.
- A refund or dispute writes a negative clawback at the percentage snapshotted on the original entry, never more than the original commission.
- A late entry or clawback never changes a paid period: it is counted from the start of the first period after the latest paid period of that partner and currency (or at its own time when that is later).
- The first payment commission is per organization: each Team workspace a referred user creates earns one first payment of its own.
- Recording a payout, resolving a held entry and each ledger pass are serialized per partner by a Postgres advisory lock, so a payout total always covers committed state only.
- Periods are computed from the terms history, not stored. A negative total pays `0` and carries forward.

## Record a payout

Pay the partner outside ReelBolt, then record it on the partner page for the ended period: currency, amount, reference and paid date. The amount must equal the current total; a changed total answers `409 STALE_TOTAL` (reload and retry), a second record for the same period and currency answers `409 ALREADY_PAID`. Entries that arrive after a period was paid count in the next period. A wrong record is corrected by the operator in the database in this version.

## Roles in the partner workspace

| Role | Sees |
|---|---|
| Owner, Billing | Links, counts, earnings, payouts, referred customers with revenue and commission |
| Admin | Links and counts only (no amount in the response) |
| Member | Nothing (`403`, no menu entry) |

The server decides; the interface follows. A platform admin has no special access to the partner routes and uses the admin routes.

## Data lifecycle

- Account erasure sets `affiliate_referrals.user_id` to null; referral and ledger rows stay for accounting. The account export includes the user's own referral record.
- A partner workspace leaves only through the account purge of its sole member (the workspace is soft-deleted). While the partnership is active that purge is deferred and retried at every sweep, with the reason `PARTNERSHIP_ACTIVE` (`AffiliatePartnerRetirement`). Once the partner is archived the purge proceeds: the partner keeps its name, terms, entries and payouts but its workspace link becomes empty (the admin sees "workspace removed"); the balance stays payable, payouts can still be recorded and held entries resolved, nothing new is earned, and the partner cannot be unarchived (`409 PARTNER_WORKSPACE_REMOVED`, also when the linked workspace is soft-deleted but the link is still set). The Go API route `DELETE /api/v1/orgs/{id}` answers `409` with `PARTNER_WORKSPACE_CANNOT_BE_DELETED` only while the partnership is active; archive the partner first. For an archived partner the same transaction that soft-deletes the workspace clears `affiliate_partners.organization_id`. The account deletion request in the Go API is not blocked by the balance.
- Anonymous callers get `401` from authentication before the flag is looked at; an authenticated caller gets a bare `404` while the flag is off, before any body validation (a resource filter, `AffiliatesEnabledFilter`).
- Sweepers hold a Postgres advisory lease; unique constraints make a double run harmless.

## Privacy checklist

Status: decision pending, not yet in the legal texts. Review the Privacy Policy and Terms against these points before enabling:

1. New recipient and purpose: partners receive pseudonymous information about referred customers (a number, month of signup, link used, whether and how much they paid, commission earned). Name, email and account id are never shown.
2. Attribution basis: cookie consent or `ATTRIBUTION_URL_CAPTURE_ENABLED`; read the Privacy text on URL capture first.
3. Retention and erasure: referral and ledger rows stay after erasure without the account link. State the period.
4. Partner terms (a new document, not the customer Terms): rate and period per contract, clawback, net-of-tax basis, no self referral, partner's own taxes and invoicing, payouts outside the product, archiving.
5. Controller or processor role of the partner for per-customer revenue; needs counsel.
6. Customer Terms: mention that a link may be a partner link (probably nothing beyond Privacy).

## Troubleshooting

| Symptom | Cause |
|---|---|
| A partner gets no credit | Neither cookie consent nor URL capture; signup outside the window; link or partner archived at signup; self referral |
| Every route answers `404` | `AFFILIATES_ENABLED` is off (anonymous callers still get `401` first) |
| Commission missing for a payment | Entry is `held` (`TAX_UNKNOWN`); resolve it. Sweep interval is 60 s |
