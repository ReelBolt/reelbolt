using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.WorkflowEngine.Migrations
{
    /// <inheritdoc />
    public partial class AddRunTimeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "run_timeline_batches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                    step_result_id = table.Column<Guid>(type: "uuid", nullable: false),
                    workflow_step_id = table.Column<Guid>(type: "uuid", nullable: false),
                    container_step_result_id = table.Column<Guid>(type: "uuid", nullable: true),
                    turn_index = table.Column<int>(type: "integer", nullable: true),
                    loop_slot = table.Column<int>(type: "integer", nullable: true),
                    station_step = table.Column<Guid>(type: "uuid", nullable: true),
                    station_use_index = table.Column<int>(type: "integer", nullable: true),
                    mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    base_revision = table.Column<long>(type: "bigint", nullable: false),
                    result_revision = table.Column<long>(type: "bigint", nullable: false),
                    compiler_revision = table.Column<int>(type: "integer", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    actions_json = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    superseded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_run_timeline_batches", x => x.id);
                    table.ForeignKey(
                        name: "FK_run_timeline_batches_workflow_executions_execution_id",
                        column: x => x.execution_id,
                        principalTable: "workflow_executions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "run_timeline_snapshots",
                columns: table => new
                {
                    execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    batch_id = table.Column<Guid>(type: "uuid", nullable: true),
                    document_json = table.Column<string>(type: "jsonb", nullable: false),
                    compiler_revision = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    superseded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_run_timeline_snapshots", x => new { x.execution_id, x.revision });
                    table.ForeignKey(
                        name: "FK_run_timeline_snapshots_workflow_executions_execution_id",
                        column: x => x.execution_id,
                        principalTable: "workflow_executions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "run_timelines",
                columns: table => new
                {
                    execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    compiler_revision = table.Column<int>(type: "integer", nullable: false),
                    document_json = table.Column<string>(type: "jsonb", nullable: false),
                    seed_document_json = table.Column<string>(type: "jsonb", nullable: false),
                    next_sequence = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_run_timelines", x => x.execution_id);
                    table.ForeignKey(
                        name: "FK_run_timelines_workflow_executions_execution_id",
                        column: x => x.execution_id,
                        principalTable: "workflow_executions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_run_timeline_batches_execution_id_sequence",
                table: "run_timeline_batches",
                columns: new[] { "execution_id", "sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_run_timeline_batches_execution_id_workflow_step_id",
                table: "run_timeline_batches",
                columns: new[] { "execution_id", "workflow_step_id" });

            migrationBuilder.CreateIndex(
                name: "IX_run_timeline_batches_step_result_id",
                table: "run_timeline_batches",
                column: "step_result_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "run_timeline_batches");

            migrationBuilder.DropTable(
                name: "run_timeline_snapshots");

            migrationBuilder.DropTable(
                name: "run_timelines");
        }
    }
}
