using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ReelBolt.Inference.Api.Data;

#nullable disable

namespace ReelBolt.Inference.Api.Migrations
{
    /// <summary>
    /// Transcription is done by fal.ai, which serves ElevenLabs' speech-to-text model, with OpenAI's Whisper and Fish
    /// Audio as alternatives; the Privacy Policy's transcribing paragraph and its Section 6 provider table say so.
    /// Privacy ONLY: the Terms row is not named here and stays at 2026-11-27, so nobody is asked to re-accept the Terms
    /// (a Privacy-only bump is an acknowledgement). No schema change, so no model snapshot change and no Designer file.
    /// </summary>
    [DbContext(typeof(InferenceApiDbContext))]
    [Migration("20261130120000_PrivacyTranscriptionProvidersVersion")]
    public partial class PrivacyTranscriptionProvidersVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The row moves only while it still holds the previously shipped default; an
            // operator-published version is never touched.
            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-30', effective_at = now(), updated_at = now(), " +
                "updated_by = 'migration:PrivacyTranscriptionProvidersVersion' " +
                "WHERE document = 'Privacy' AND version = '2026-11-28' " +
                "AND updated_by IN ('config', 'migration:PrivacyTranscriptionVersion');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Undo only the bump this migration made itself.
            migrationBuilder.Sql(
                "UPDATE legal_documents SET version = '2026-11-28', updated_at = now(), " +
                "updated_by = 'migration:PrivacyTranscriptionProvidersVersion:down' " +
                "WHERE document = 'Privacy' AND version = '2026-11-30' " +
                "AND updated_by = 'migration:PrivacyTranscriptionProvidersVersion';");
        }
    }
}
