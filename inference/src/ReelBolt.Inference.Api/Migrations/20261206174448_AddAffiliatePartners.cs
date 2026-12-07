using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddAffiliatePartners : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "affiliate_partner_id",
                table: "marketing_links",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "affiliate_partners",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    display_name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    archived_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_affiliate_partners", x => x.id);
                    table.CheckConstraint("ck_affiliate_partners_display_name", "length(display_name) BETWEEN 1 AND 80");
                    table.CheckConstraint("ck_affiliate_partners_kind", "kind IN ('affiliate', 'reseller')");
                    table.ForeignKey(
                        name: "FK_affiliate_partners_application_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "application_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_affiliate_partners_organizations_organization_id",
                        column: x => x.organization_id,
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "affiliate_partner_terms",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    effective_from = table.Column<DateOnly>(type: "date", nullable: false),
                    commission_bps = table.Column<int>(type: "integer", nullable: false),
                    months_per_period = table.Column<int>(type: "integer", nullable: false),
                    anchor_date = table.Column<DateOnly>(type: "date", nullable: false),
                    payout_delay_days = table.Column<int>(type: "integer", nullable: false),
                    earn_mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    recurring_months = table.Column<int>(type: "integer", nullable: true),
                    attribution_window_days = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_affiliate_partner_terms", x => x.id);
                    table.CheckConstraint("ck_affiliate_partner_terms_attribution_window", "attribution_window_days BETWEEN 1 AND 90");
                    table.CheckConstraint("ck_affiliate_partner_terms_bps", "commission_bps BETWEEN 0 AND 10000");
                    table.CheckConstraint("ck_affiliate_partner_terms_earn_mode", "earn_mode IN ('first_payment', 'recurring')");
                    table.CheckConstraint("ck_affiliate_partner_terms_months_per_period", "months_per_period IN (1, 3, 6, 12)");
                    table.CheckConstraint("ck_affiliate_partner_terms_payout_delay", "payout_delay_days BETWEEN 0 AND 90");
                    table.CheckConstraint("ck_affiliate_partner_terms_recurring_months", "(earn_mode = 'first_payment' AND recurring_months IS NULL) OR (earn_mode = 'recurring' AND (recurring_months IS NULL OR recurring_months BETWEEN 1 AND 120))");
                    table.ForeignKey(
                        name: "FK_affiliate_partner_terms_affiliate_partners_partner_id",
                        column: x => x.partner_id,
                        principalTable: "affiliate_partners",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_affiliate_partner_terms_application_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "application_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "affiliate_payouts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    period_start = table.Column<DateOnly>(type: "date", nullable: false),
                    period_end = table.Column<DateOnly>(type: "date", nullable: false),
                    currency_code = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    amount_minor = table.Column<long>(type: "bigint", nullable: false),
                    reference = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    paid_at = table.Column<DateOnly>(type: "date", nullable: false),
                    recorded_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_affiliate_payouts", x => x.id);
                    table.CheckConstraint("ck_affiliate_payouts_amount", "amount_minor >= 0");
                    table.CheckConstraint("ck_affiliate_payouts_period", "period_end > period_start");
                    table.CheckConstraint("ck_affiliate_payouts_reference", "length(reference) BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "FK_affiliate_payouts_affiliate_partners_partner_id",
                        column: x => x.partner_id,
                        principalTable: "affiliate_partners",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_affiliate_payouts_application_users_recorded_by_user_id",
                        column: x => x.recorded_by_user_id,
                        principalTable: "application_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "affiliate_referrals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    link_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    ordinal = table.Column<int>(type: "integer", nullable: false),
                    first_touch_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    signed_up_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_affiliate_referrals", x => x.id);
                    table.CheckConstraint("ck_affiliate_referrals_ordinal", "ordinal >= 1");
                    table.ForeignKey(
                        name: "FK_affiliate_referrals_affiliate_partners_partner_id",
                        column: x => x.partner_id,
                        principalTable: "affiliate_partners",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_affiliate_referrals_application_users_user_id",
                        column: x => x.user_id,
                        principalTable: "application_users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_affiliate_referrals_marketing_links_link_id",
                        column: x => x.link_id,
                        principalTable: "marketing_links",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "affiliate_commission_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    referral_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    hold_reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    source_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    source_ref = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    payment_provider_transaction_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    currency_code = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    base_minor = table.Column<long>(type: "bigint", nullable: false),
                    commission_bps = table.Column<int>(type: "integer", nullable: false),
                    amount_minor = table.Column<long>(type: "bigint", nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    counted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_affiliate_commission_entries", x => x.id);
                    table.CheckConstraint("ck_affiliate_commission_entries_hold_reason", "(state = 'held') = (hold_reason IS NOT NULL)");
                    table.CheckConstraint("ck_affiliate_commission_entries_kind", "kind IN ('commission', 'clawback')");
                    table.CheckConstraint("ck_affiliate_commission_entries_source_kind", "source_kind IN ('payment', 'refund')");
                    table.CheckConstraint("ck_affiliate_commission_entries_state", "state IN ('counted', 'held')");
                    table.ForeignKey(
                        name: "FK_affiliate_commission_entries_affiliate_partners_partner_id",
                        column: x => x.partner_id,
                        principalTable: "affiliate_partners",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_affiliate_commission_entries_affiliate_referrals_referral_id",
                        column: x => x.referral_id,
                        principalTable: "affiliate_referrals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_marketing_links_affiliate_partner_id",
                table: "marketing_links",
                column: "affiliate_partner_id",
                filter: "affiliate_partner_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_affiliate_commission_entries_partner_currency_counted",
                table: "affiliate_commission_entries",
                columns: new[] { "partner_id", "currency_code", "counted_at" });

            migrationBuilder.CreateIndex(
                name: "ix_affiliate_commission_entries_payment",
                table: "affiliate_commission_entries",
                columns: new[] { "provider", "payment_provider_transaction_id" });

            migrationBuilder.CreateIndex(
                name: "ix_affiliate_commission_entries_referral_id",
                table: "affiliate_commission_entries",
                column: "referral_id");

            migrationBuilder.CreateIndex(
                name: "ux_affiliate_commission_entries_source",
                table: "affiliate_commission_entries",
                columns: new[] { "source_kind", "provider", "source_ref" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_affiliate_partner_terms_created_by_user_id",
                table: "affiliate_partner_terms",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_affiliate_partner_terms_partner_effective_from",
                table: "affiliate_partner_terms",
                columns: new[] { "partner_id", "effective_from" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_affiliate_partners_created_by_user_id",
                table: "affiliate_partners",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_affiliate_partners_organization_id",
                table: "affiliate_partners",
                column: "organization_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_affiliate_payouts_recorded_by_user_id",
                table: "affiliate_payouts",
                column: "recorded_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ux_affiliate_payouts_partner_period_currency",
                table: "affiliate_payouts",
                columns: new[] { "partner_id", "period_start", "currency_code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_affiliate_referrals_link_id",
                table: "affiliate_referrals",
                column: "link_id");

            migrationBuilder.CreateIndex(
                name: "ux_affiliate_referrals_partner_ordinal",
                table: "affiliate_referrals",
                columns: new[] { "partner_id", "ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_affiliate_referrals_user_id",
                table: "affiliate_referrals",
                column: "user_id",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_marketing_links_affiliate_partners_affiliate_partner_id",
                table: "marketing_links",
                column: "affiliate_partner_id",
                principalTable: "affiliate_partners",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_marketing_links_affiliate_partners_affiliate_partner_id",
                table: "marketing_links");

            migrationBuilder.DropTable(
                name: "affiliate_commission_entries");

            migrationBuilder.DropTable(
                name: "affiliate_partner_terms");

            migrationBuilder.DropTable(
                name: "affiliate_payouts");

            migrationBuilder.DropTable(
                name: "affiliate_referrals");

            migrationBuilder.DropTable(
                name: "affiliate_partners");

            migrationBuilder.DropIndex(
                name: "ix_marketing_links_affiliate_partner_id",
                table: "marketing_links");

            migrationBuilder.DropColumn(
                name: "affiliate_partner_id",
                table: "marketing_links");
        }
    }
}
