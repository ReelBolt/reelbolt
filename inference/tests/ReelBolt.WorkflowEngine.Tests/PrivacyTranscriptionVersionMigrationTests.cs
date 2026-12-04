using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Migrations;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The transcription disclosure Privacy bump: Privacy alone moves from 2026-11-27 to 2026-11-28, only while
/// the row still holds the previously shipped default and was not published by an operator. The Terms row is
/// never named, so the bump is an acknowledgement and never a re-acceptance.
/// </summary>
public class PrivacyTranscriptionVersionMigrationTests
{
    private static string[] Sql(IReadOnlyList<MigrationOperation> ops) =>
        ops.OfType<SqlOperation>().Select(o => o.Sql).ToArray();

    [Fact]
    public void Up_MovesOnlyPrivacy_FromTheShippedDefault_OnlyWhenNotOperatorPublished()
    {
        PrivacyTranscriptionVersion migration = new();
        migration.UpOperations.Should().AllBeOfType<SqlOperation>("the bump changes no schema");
        string only = Sql(migration.UpOperations).Single();

        only.Should().Contain("SET version = '2026-11-28'");
        only.Should().Contain("document = 'Privacy'");
        only.Should().NotContain("Terms", "a Privacy-only bump must not ask anyone to re-accept the Terms");
        only.Should().Contain("version = '2026-11-27'");
        only.Should().Contain("updated_by IN ('config', 'migration:DpaLegalVersions')");
        only.Should().Contain("updated_by = 'migration:PrivacyTranscriptionVersion'");
    }

    [Fact]
    public void Down_RevertsOnlyTheRowThisMigrationMoved()
    {
        PrivacyTranscriptionVersion migration = new();
        migration.DownOperations.Should().AllBeOfType<SqlOperation>();
        string only = Sql(migration.DownOperations).Single();

        only.Should().Contain("SET version = '2026-11-27'");
        only.Should().Contain("document = 'Privacy'");
        only.Should().NotContain("Terms");
        only.Should().Contain("version = '2026-11-28'");
        only.Should().Contain("updated_by = 'migration:PrivacyTranscriptionVersion'");
    }

    [Fact]
    public void The_migration_belongs_to_the_inference_context_and_fresh_installs_start_at_the_same_versions()
    {
        typeof(PrivacyTranscriptionVersion).GetCustomAttribute<MigrationAttribute>()!.Id
            .Should().Be("20261128100000_PrivacyTranscriptionVersion");
        typeof(PrivacyTranscriptionVersion).GetCustomAttribute<DbContextAttribute>()!.ContextType
            .Should().Be(typeof(InferenceApiDbContext));
        LegalDocumentSeeder.DefaultPrivacyVersion.Should().Be("2026-11-30");
        LegalDocumentSeeder.DefaultTermsVersion.Should().Be("2026-11-27", "a Privacy-only bump leaves the Terms alone");
    }
}

/// <summary>
/// The same bump against a real database: the Privacy row in each state it can be in before the release,
/// taken up and down again, with the Terms row watched throughout.
/// </summary>
[Collection("Postgres")]
[Trait("Category", "Postgres")]
public class PrivacyTranscriptionVersionPostgresTests
{
    private const string Before = "20261128070020_AddChangeSetClientLabel";
    private const string Target = "20261128100000_PrivacyTranscriptionVersion";

    private sealed record Row(string Version, string UpdatedBy, DateTime EffectiveAt);

    [PostgresTheory]
    // The shipped default, as a fresh install seeded it and as the previous migration left it: moved.
    [InlineData("2026-11-27", "config", true)]
    [InlineData("2026-11-27", "migration:DpaLegalVersions", true)]
    // The same version, but an operator published it: theirs, never touched.
    [InlineData("2026-11-27", "ada@example.com", false)]
    // An operator's own later or earlier version: never touched.
    [InlineData("2026-12-01", "ada@example.com", false)]
    [InlineData("2026-11-05", "config", false)]
    // Already at the new version: nothing to move.
    [InlineData("2026-11-28", "config", false)]
    public async Task The_privacy_row_moves_only_from_the_shipped_default_and_the_terms_row_never_moves(
        string version, string updatedBy, bool moves)
    {
        await WithDatabase(async (db, connection) =>
        {
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Before);
            DateTime published = new(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
            await Exec(connection,
                "INSERT INTO legal_documents (document, version, effective_at, updated_at, updated_by) VALUES "
                + "('Terms', '2026-11-27', @at, @at, 'migration:DpaLegalVersions'), "
                + "('Privacy', @version, @at, @at, @by)",
                ("at", published), ("version", version), ("by", updatedBy));

            await migrator.MigrateAsync(Target);

            Row privacy = await Read(connection, "Privacy");
            if (moves)
            {
                privacy.Version.Should().Be("2026-11-28");
                privacy.UpdatedBy.Should().Be("migration:PrivacyTranscriptionVersion");
                privacy.EffectiveAt.Should().BeAfter(published, "the new version takes effect when it is published");
            }
            else
            {
                privacy.Should().Be(new Row(version, updatedBy, published));
            }

            (await Read(connection, "Terms")).Should().Be(
                new Row("2026-11-27", "migration:DpaLegalVersions", published),
                "a Privacy-only bump never asks anyone to accept the Terms again");

            await migrator.MigrateAsync(Before);

            Row back = await Read(connection, "Privacy");
            if (moves)
            {
                back.Version.Should().Be("2026-11-27");
                back.UpdatedBy.Should().Be("migration:PrivacyTranscriptionVersion:down");
            }
            else
            {
                back.Should().Be(new Row(version, updatedBy, published), "Down undoes only what Up did");
            }

            (await Read(connection, "Terms")).Should().Be(
                new Row("2026-11-27", "migration:DpaLegalVersions", published));
        });
    }

    private static async Task WithDatabase(Func<InferenceApiDbContext, NpgsqlConnection, Task> body)
    {
        string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
        string dbName = "reelbolt_privacy_tx_" + Guid.NewGuid().ToString("N")[..12];
        await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {dbName}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        string connectionString = PostgresTestEnvironment.ForDatabase(baseConnection, dbName);
        try
        {
            await using InferenceApiDbContext db = new(
                new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connectionString).Options);
            await using NpgsqlConnection connection = new(connectionString);
            await connection.OpenAsync();
            await body(db, connection);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using NpgsqlDataSource dropAdmin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using NpgsqlCommand drop = dropAdmin.CreateCommand($"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task Exec(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Row> Read(NpgsqlConnection connection, string document)
    {
        await using NpgsqlCommand command = new(
            "SELECT version, updated_by, effective_at FROM legal_documents WHERE document = @document", connection);
        command.Parameters.AddWithValue("document", document);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue($"the {document} row exists");
        return new Row(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2));
    }
}
