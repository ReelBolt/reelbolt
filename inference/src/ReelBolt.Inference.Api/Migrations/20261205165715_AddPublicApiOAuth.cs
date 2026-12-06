using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddPublicApiOAuth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "public_oauth_authorization_codes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    client_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    redirect_uri = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    code_challenge = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    scope = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    state = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    consumed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_public_oauth_authorization_codes", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "public_oauth_device_codes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_code_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    client_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    scope = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    interval_seconds = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    last_polled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    consumed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_public_oauth_device_codes", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "public_oauth_tokens",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    family_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    client_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    consumed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    rotated_from_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_public_oauth_tokens", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_authorization_codes_code_hash",
                table: "public_oauth_authorization_codes",
                column: "code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_authorization_codes_expires_at",
                table: "public_oauth_authorization_codes",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_device_codes_device_code_hash",
                table: "public_oauth_device_codes",
                column: "device_code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_device_codes_expires_at",
                table: "public_oauth_device_codes",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_device_codes_user_code_hash",
                table: "public_oauth_device_codes",
                column: "user_code_hash");

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_tokens_expires_at",
                table: "public_oauth_tokens",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_tokens_family_id",
                table: "public_oauth_tokens",
                column: "family_id");

            migrationBuilder.CreateIndex(
                name: "IX_public_oauth_tokens_token_hash",
                table: "public_oauth_tokens",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateTable(
                name: "api_run_requests_v2",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    api_key_id = table.Column<Guid>(type: "uuid", nullable: true),
                    oauth_family_id = table.Column<Guid>(type: "uuid", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    workflow_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_json = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    not_before = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    estimated_start_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    execution_id = table.Column<Guid>(type: "uuid", nullable: true),
                    error_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    error_message = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    starting_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_api_run_requests_v2", x => x.id);
                    table.CheckConstraint("ck_api_run_requests_v2_credential", "(api_key_id IS NULL) <> (oauth_family_id IS NULL)");
                    table.ForeignKey(
                        name: "FK_api_run_requests_v2_api_keys_api_key_id",
                        column: x => x.api_key_id,
                        principalTable: "api_keys",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_api_run_requests_v2_api_key_id_status_created_at",
                table: "api_run_requests_v2",
                columns: new[] { "api_key_id", "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_api_run_requests_v2_status_not_before",
                table: "api_run_requests_v2",
                columns: new[] { "status", "not_before" });

            migrationBuilder.Sql(
                "INSERT INTO api_run_requests_v2 (api_key_id, id, organization_id, project_id, workflow_id, request_json, status, not_before, estimated_start_at, execution_id, error_code, error_message, starting_at, created_at, updated_at) SELECT api_key_id, id, organization_id, project_id, workflow_id, request_json, status, not_before, estimated_start_at, execution_id, error_code, error_message, starting_at, created_at, updated_at FROM api_run_requests WHERE status IN ('started', 'refused', 'cancelled');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "INSERT INTO api_run_requests (api_key_id, id, organization_id, project_id, workflow_id, request_json, status, not_before, estimated_start_at, execution_id, error_code, error_message, starting_at, created_at, updated_at) SELECT api_key_id, id, organization_id, project_id, workflow_id, request_json, status, not_before, estimated_start_at, execution_id, error_code, error_message, starting_at, created_at, updated_at" +
                " FROM api_run_requests_v2 WHERE api_key_id IS NOT NULL " +
                "ON CONFLICT (id) DO UPDATE SET status = EXCLUDED.status, not_before = EXCLUDED.not_before, " +
                "estimated_start_at = EXCLUDED.estimated_start_at, execution_id = EXCLUDED.execution_id, " +
                "error_code = EXCLUDED.error_code, error_message = EXCLUDED.error_message, " +
                "starting_at = EXCLUDED.starting_at, updated_at = EXCLUDED.updated_at;");

            migrationBuilder.DropTable(
                name: "api_run_requests_v2");

            migrationBuilder.DropTable(
                name: "public_oauth_authorization_codes");

            migrationBuilder.DropTable(
                name: "public_oauth_device_codes");

            migrationBuilder.DropTable(
                name: "public_oauth_tokens");
        }
    }
}
