using Microsoft.EntityFrameworkCore.Migrations;
using ReelBolt.WorkflowEngine.Data.BiReadOnlyRole;

// contract-migration(HelperSql): expand only; the Sql is a role-guarded column grant for the new columns

#nullable disable

namespace ReelBolt.WorkflowEngine.Migrations
{
    /// <inheritdoc />
    public partial class AddStepLoopFacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "cached_input_tokens",
                table: "workflow_step_results",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "chars_compacted",
                table: "workflow_step_results",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "compacted_calls",
                table: "workflow_step_results",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "input_chars",
                table: "workflow_step_results",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "iteration_cap_reached",
                table: "workflow_step_results",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "model_calls",
                table: "workflow_step_results",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "peak_context_chars",
                table: "workflow_step_results",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "tool_call_count",
                table: "workflow_step_results",
                type: "integer",
                nullable: true);

            // The BI role's earlier grant migrations are frozen to their creation date and cannot name these
            // columns. Grant them here, where they now exist (counts and sizes only; role-exists guard).
            migrationBuilder.Sql(PowerBiReadOnlyRoleEngineSql.StepLoopFactsColumnGrantSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cached_input_tokens",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "chars_compacted",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "compacted_calls",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "input_chars",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "iteration_cap_reached",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "model_calls",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "peak_context_chars",
                table: "workflow_step_results");

            migrationBuilder.DropColumn(
                name: "tool_call_count",
                table: "workflow_step_results");
        }
    }
}
