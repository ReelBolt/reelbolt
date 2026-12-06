#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The known-clip history search on a real schema (skipped unless <c>REELBOLT_TEST_PG</c> is set): <c>edit_timeline_ops.OpsJson</c> is jsonb,
/// which has no text functions, so the in-memory provider cannot show that the query runs.
/// </summary>
[Collection("Postgres")]
[Trait("Category", "Postgres")]
public class TimelineKnownClipPostgresTests
{
    [PostgresFact]
    public async Task The_history_search_runs_on_the_jsonb_column_and_finds_only_clips_the_timeline_had()
    {
        string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
        string name = "reelbolt_known_clip_test_" + Guid.NewGuid().ToString("N")[..12];
        await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
            await create.ExecuteNonQueryAsync();
        try
        {
            string connection = PostgresTestEnvironment.ForDatabase(baseConnection, name);
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connection).Options;
            await using InferenceApiDbContext db = new(options);
            await db.GetService<IMigrator>().MigrateAsync();

            Guid timelineId = Guid.NewGuid();
            Guid known = Guid.NewGuid();
            Guid fresh = Guid.NewGuid();
            await using (NpgsqlConnection conn = new(connection))
            {
                await conn.OpenAsync();
                await using (NpgsqlCommand role = new("SET session_replication_role = replica", conn))
                    await role.ExecuteNonQueryAsync();
                await using NpgsqlCommand insert = new(
                    "INSERT INTO edit_timeline_ops (id, timeline_id, revision, ops_json, created_at) VALUES (gen_random_uuid(), @t, 2, @ops::jsonb, now())", conn);
                insert.Parameters.AddWithValue("t", timelineId);
                insert.Parameters.AddWithValue("ops", $"[{{\"type\":\"extract\",\"itemId\":\"{known}\"}}]");
                await insert.ExecuteNonQueryAsync();
            }

            IReadOnlyCollection<Guid> placed = await TimelineAudioCompanion.WithoutKnownClipsAsync(db, timelineId, [known, fresh], default);

            placed.Should().BeEquivalentTo(new[] { fresh });
        }
        finally
        {
            await using NpgsqlCommand drop = admin.CreateCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
