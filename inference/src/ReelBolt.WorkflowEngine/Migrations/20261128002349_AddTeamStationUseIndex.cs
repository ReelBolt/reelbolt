// contract-migration(UniqueIndex, HelperSql): expand only. The one unique index added to an existing table is ux_workflow_step_results_station_use on (workflow_execution_id, workflow_step_id, station_use_index), filtered to superseded_at IS NULL AND station_use_index IS NOT NULL, and station_use_index is a nullable column this same migration adds: every existing row is NULL there, no released writer sets it, and the filter leaves NULL rows out, so the old release cannot violate it. The helper Sql grants powerbi_ro the new station_use_index column, add-only and guarded on the role existing.
using Microsoft.EntityFrameworkCore.Migrations;
using ReelBolt.WorkflowEngine.Data.BiReadOnlyRole;

#nullable disable

namespace ReelBolt.WorkflowEngine.Migrations
{
    /// <inheritdoc />
    public partial class AddTeamStationUseIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "station_use_index",
                table: "workflow_step_results",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ux_workflow_step_results_station_use",
                table: "workflow_step_results",
                columns: new[] { "workflow_execution_id", "workflow_step_id", "station_use_index" },
                unique: true,
                filter: "superseded_at IS NULL AND station_use_index IS NOT NULL");

            migrationBuilder.Sql(PowerBiReadOnlyRoleEngineSql.StationUseIndexColumnGrantSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_workflow_step_results_station_use",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "station_use_index",
                table: "workflow_step_results");
        }
    }
}
