using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.WorkflowEngine.Migrations
{
    /// <inheritdoc />
    public partial class AddTeamStepConfigAndTurnRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "team_config_json",
                table: "workflow_steps",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "team_turn_records",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    team_step_order = table.Column<int>(type: "integer", nullable: false),
                    sequence = table.Column<int>(type: "integer", nullable: false),
                    member_step_order = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    spent_millis = table.Column<long>(type: "bigint", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    score = table.Column<int>(type: "integer", nullable: true),
                    facts_failed = table.Column<bool>(type: "boolean", nullable: false),
                    lead_declared = table.Column<bool>(type: "boolean", nullable: false),
                    unmeasured = table.Column<bool>(type: "boolean", nullable: false),
                    asks = table.Column<int>(type: "integer", nullable: false),
                    turn_id = table.Column<Guid>(type: "uuid", nullable: false),
                    board_json = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_team_turn_records", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_team_turn_records_execution_id_team_step_order_sequence",
                table: "team_turn_records",
                columns: new[] { "execution_id", "team_step_order", "sequence" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "team_turn_records");

            migrationBuilder.DropColumn(
                name: "team_config_json",
                table: "workflow_steps");
        }
    }
}
