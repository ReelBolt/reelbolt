using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddAffiliateArchivePeriods : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "affiliate_partner_archive_periods",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    link_id = table.Column<Guid>(type: "uuid", nullable: true),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ended_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_affiliate_partner_archive_periods", x => x.id);
                    table.CheckConstraint("ck_affiliate_archive_periods_order", "ended_at IS NULL OR ended_at >= started_at");
                    table.ForeignKey(
                        name: "FK_affiliate_partner_archive_periods_affiliate_partners_partne~",
                        column: x => x.partner_id,
                        principalTable: "affiliate_partners",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_affiliate_archive_periods_partner_link",
                table: "affiliate_partner_archive_periods",
                columns: new[] { "partner_id", "link_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "affiliate_partner_archive_periods");
        }
    }
}
