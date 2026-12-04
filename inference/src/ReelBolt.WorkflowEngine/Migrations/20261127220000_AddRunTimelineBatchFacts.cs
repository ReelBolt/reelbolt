using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.WorkflowEngine.Migrations
{
    /// <inheritdoc />
    public partial class AddRunTimelineBatchFacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "applied_keys_json",
                table: "run_timeline_batches",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "drops_json",
                table: "run_timeline_batches",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "actions_hash",
                table: "run_timeline_batches",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "original_sequence",
                table: "run_timeline_batches",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "snapshot_chars",
                table: "run_timelines",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "applied_keys_json",
                table: "run_timeline_batches");

            migrationBuilder.DropColumn(
                name: "drops_json",
                table: "run_timeline_batches");

            migrationBuilder.DropColumn(
                name: "actions_hash",
                table: "run_timeline_batches");

            migrationBuilder.DropColumn(
                name: "original_sequence",
                table: "run_timeline_batches");

            migrationBuilder.DropColumn(
                name: "snapshot_chars",
                table: "run_timelines");
        }
    }
}
