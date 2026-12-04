using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddChangeSetOrganizationAndPolling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "last_polled_at",
                table: "edit_timeline_change_sets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "launch_json",
                table: "edit_timeline_change_sets",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "organization_id",
                table: "edit_timeline_change_sets",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            // The Tenant filter reads organization_id: rows written before this column existed take their project's organization.
            migrationBuilder.Sql(
                "UPDATE edit_timeline_change_sets c SET organization_id = p.organization_id FROM projects p WHERE p.id = c.project_id AND c.organization_id = '00000000-0000-0000-0000-000000000000';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_polled_at",
                table: "edit_timeline_change_sets");

            migrationBuilder.DropColumn(
                name: "launch_json",
                table: "edit_timeline_change_sets");

            migrationBuilder.DropColumn(
                name: "organization_id",
                table: "edit_timeline_change_sets");
        }
    }
}
