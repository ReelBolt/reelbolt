using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.WorkflowEngine.Migrations
{
    /// <inheritdoc />
    public partial class AddTeamSteeringCursors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "control_cursor",
                table: "team_turn_records",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "extension_holds",
                table: "team_turn_records",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<long>(
                name: "extension_millis",
                table: "team_turn_records",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "extensions",
                table: "team_turn_records",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "message_cursor",
                table: "team_turn_records",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "control_cursor",
                table: "team_turn_records");

            migrationBuilder.DropColumn(
                name: "extension_holds",
                table: "team_turn_records");

            migrationBuilder.DropColumn(
                name: "extension_millis",
                table: "team_turn_records");

            migrationBuilder.DropColumn(
                name: "extensions",
                table: "team_turn_records");

            migrationBuilder.DropColumn(
                name: "message_cursor",
                table: "team_turn_records");
        }
    }
}
