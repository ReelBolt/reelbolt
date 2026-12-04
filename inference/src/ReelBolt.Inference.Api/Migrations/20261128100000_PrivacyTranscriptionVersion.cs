using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ReelBolt.Inference.Api.Data;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <summary>
    /// The Privacy Policy and the vendor table now say that transcribing a video sends its whole audio track
    /// (WAV chunks, a language hint, no picture) to the workspace's transcription provider, Fish Audio or
    /// OpenAI. Privacy ONLY: the Terms row is not named here and stays at 2026-11-27, so nobody is asked to
    /// re-accept the Terms (a Privacy-only bump is an acknowledgement). No schema change, so no model
    /// snapshot change and no Designer file.
    /// </summary>
    [DbContext(typeof(InferenceApiDbContext))]
    [Migration("20261128100000_PrivacyTranscriptionVersion")]
    public partial class PrivacyTranscriptionVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The row moves only while it still holds the previously shipped default; an
            // operator-published version is never touched.
            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-28', effective_at = now(), updated_at = now(), " +
                "updated_by = 'migration:PrivacyTranscriptionVersion' " +
                "WHERE document = 'Privacy' AND version = '2026-11-27' " +
                "AND updated_by IN ('config', 'migration:DpaLegalVersions');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Undo only the bump this migration made itself.
            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-27', updated_at = now(), " +
                "updated_by = 'migration:PrivacyTranscriptionVersion:down' " +
                "WHERE document = 'Privacy' AND version = '2026-11-28' " +
                "AND updated_by = 'migration:PrivacyTranscriptionVersion';");
        }
    }
}
