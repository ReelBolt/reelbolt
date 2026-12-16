using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddDeviceCloudJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "device_cloud_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    capability = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    request_json = table.Column<string>(type: "jsonb", nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    message = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    hold_reservation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    hold_millis = table.Column<long>(type: "bigint", nullable: false),
                    hold_closed = table.Column<bool>(type: "boolean", nullable: false),
                    credits_charged_millis = table.Column<long>(type: "bigint", nullable: false),
                    remote_job_id = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    result_storage_key = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    content_type = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    duration_sec = table.Column<double>(type: "double precision", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    result_expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    result_deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_device_cloud_jobs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_device_cloud_jobs_device_id_created_at",
                table: "device_cloud_jobs",
                columns: new[] { "device_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_device_cloud_jobs_result_expires_at",
                table: "device_cloud_jobs",
                column: "result_expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_device_cloud_jobs_state_updated_at",
                table: "device_cloud_jobs",
                columns: new[] { "state", "updated_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "device_cloud_jobs");
        }
    }
}
