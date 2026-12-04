using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ReelBolt.Inference.Api.Data;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <summary>
    /// The Data Processing Agreement is now Section 15 of the Privacy Policy and is accepted together with the
    /// Terms (Terms Section 10). Terms moves, so every user re-accepts; Privacy moves with it and the full
    /// acceptance records both rows. No schema change, so no model snapshot change and no Designer file.
    /// </summary>
    [DbContext(typeof(InferenceApiDbContext))]
    [Migration("20261127090000_DpaLegalVersions")]
    public partial class DpaLegalVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Each row moves only while it still holds the previously shipped default; an
            // operator-published version is never touched.
            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-27', effective_at = now(), updated_at = now(), " +
                "updated_by = 'migration:DpaLegalVersions' " +
                "WHERE document = 'Terms' AND version = '2026-11-17' " +
                "AND updated_by IN ('config', 'migration:AvatarLibraryLegalVersions');");

            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-27', effective_at = now(), updated_at = now(), " +
                "updated_by = 'migration:DpaLegalVersions' " +
                "WHERE document = 'Privacy' AND version = '2026-11-17' " +
                "AND updated_by IN ('config', 'migration:AvatarLibraryLegalVersions');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-17', updated_at = now(), " +
                "updated_by = 'migration:DpaLegalVersions:down' " +
                "WHERE document = 'Terms' AND version = '2026-11-27' " +
                "AND updated_by = 'migration:DpaLegalVersions';");

            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-17', updated_at = now(), " +
                "updated_by = 'migration:DpaLegalVersions:down' " +
                "WHERE document = 'Privacy' AND version = '2026-11-27' " +
                "AND updated_by = 'migration:DpaLegalVersions';");
        }
    }
}
