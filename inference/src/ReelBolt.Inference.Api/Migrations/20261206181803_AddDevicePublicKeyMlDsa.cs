using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddDevicePublicKeyMlDsa : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "public_key_ml_dsa",
                table: "runner_pairing_requests",
                type: "character varying(2800)",
                maxLength: 2800,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "public_key_ml_dsa",
                table: "runner_devices",
                type: "character varying(2800)",
                maxLength: 2800,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "public_key_ml_dsa",
                table: "runner_pairing_requests");

            migrationBuilder.DropColumn(
                name: "public_key_ml_dsa",
                table: "runner_devices");
        }
    }
}
