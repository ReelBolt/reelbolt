using Microsoft.EntityFrameworkCore.Migrations;
using ReelBolt.WorkflowEngine.Data.BiReadOnlyRole;

// contract-migration(HelperSql): expand only; the Sql is a role-guarded column grant for the two new columns

#nullable disable

namespace ReelBolt.WorkflowEngine.Migrations
{
    /// <inheritdoc />
    public partial class AddExecutionRenderer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "renderer",
                table: "workflow_executions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "renderer_reason",
                table: "workflow_executions",
                type: "text",
                nullable: true);

            migrationBuilder.Sql(PowerBiReadOnlyRoleEngineSql.RendererColumnGrantSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "renderer",
                table: "workflow_executions");

            migrationBuilder.DropColumn(
                name: "renderer_reason",
                table: "workflow_executions");
        }
    }
}
