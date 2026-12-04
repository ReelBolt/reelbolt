using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ReelBolt.Inference.Api.Data;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <summary>
    /// The MCP directory listing a grant was authorized for (RFC 8707 resource), kept on the authorization code and
    /// the refresh token so the access token minted from either carries the same <c>mcpListing</c> claim.
    /// Expand-only: nullable columns, null for the bare MCP resource. Hand-written (no Designer): the model snapshot
    /// carries the same two properties.
    /// </summary>
    [DbContext(typeof(InferenceApiDbContext))]
    [Migration("20261127230000_AddMcpOAuthListing")]
    public partial class AddMcpOAuthListing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "mcp_listing",
                table: "oauth_authorization_codes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "mcp_listing",
                table: "oauth_refresh_tokens",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "mcp_listing",
                table: "oauth_authorization_codes");

            migrationBuilder.DropColumn(
                name: "mcp_listing",
                table: "oauth_refresh_tokens");
        }
    }
}
