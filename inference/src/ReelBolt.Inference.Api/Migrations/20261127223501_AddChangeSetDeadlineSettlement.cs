using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <inheritdoc />
    // contract-migration(DropForeignKey, AddForeignKey): swaps the timeline FK of edit_timeline_change_sets for a project FK. The table was created by AddEditTimelineChangeSets in this same unreleased initiative, so no release ever wrote a row or relied on the constraint; the project FK keeps the hourly cap when a timeline is deleted.
    public partial class AddChangeSetDeadlineSettlement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_edit_timeline_change_sets_edit_timelines_timeline_id",
                table: "edit_timeline_change_sets");

            migrationBuilder.AddColumn<DateTime>(
                name: "deadline_at",
                table: "edit_timeline_change_sets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "settlement_json",
                table: "edit_timeline_change_sets",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_edit_timeline_change_sets_project_id",
                table: "edit_timeline_change_sets",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_edit_timeline_change_sets_user_id_project_id_created_at",
                table: "edit_timeline_change_sets",
                columns: new[] { "user_id", "project_id", "created_at" });

            migrationBuilder.AddForeignKey(
                name: "FK_edit_timeline_change_sets_projects_project_id",
                table: "edit_timeline_change_sets",
                column: "project_id",
                principalTable: "projects",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_edit_timeline_change_sets_projects_project_id",
                table: "edit_timeline_change_sets");

            migrationBuilder.DropIndex(
                name: "IX_edit_timeline_change_sets_project_id",
                table: "edit_timeline_change_sets");

            migrationBuilder.DropIndex(
                name: "IX_edit_timeline_change_sets_user_id_project_id_created_at",
                table: "edit_timeline_change_sets");

            migrationBuilder.DropColumn(
                name: "deadline_at",
                table: "edit_timeline_change_sets");

            migrationBuilder.DropColumn(
                name: "settlement_json",
                table: "edit_timeline_change_sets");

            migrationBuilder.AddForeignKey(
                name: "FK_edit_timeline_change_sets_edit_timelines_timeline_id",
                table: "edit_timeline_change_sets",
                column: "timeline_id",
                principalTable: "edit_timelines",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
