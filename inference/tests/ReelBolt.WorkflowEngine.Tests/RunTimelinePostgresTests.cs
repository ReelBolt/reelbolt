#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The run timeline's lease check on a real schema (skipped unless <c>REELBOLT_TEST_PG</c> is set): the conditional UPDATE of
/// the lease row inside the commit's transaction, the migration's tables, and a commit and a supersede end to end.
/// </summary>
[Collection("Postgres")]
public class RunTimelinePostgresTests
{
    private sealed class Db(string baseConnection, string name, string connection) : IAsyncDisposable
    {
        public string Connection { get; } = connection;
        public DbContextOptions<InferenceApiDbContext> Api { get; } = new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connection).Options;
        public DbContextOptions<WorkflowEngineDbContext> Engine { get; } = new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseNpgsql(connection).Options;

        public static async Task<Db> CreateAsync()
        {
            string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
            string name = "reelbolt_runtimeline_test_" + Guid.NewGuid().ToString("N")[..12];
            await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
                await create.ExecuteNonQueryAsync();
            return new Db(baseConnection, name, PostgresTestEnvironment.ForDatabase(baseConnection, name));
        }

        public async Task MigrateApiAsync(string? target = null)
        {
            await using InferenceApiDbContext api = new(Api);
            await api.GetService<IMigrator>().MigrateAsync(target);
        }

        public async Task MigrateEngineAsync()
        {
            await using WorkflowEngineDbContext engine = new(Engine);
            await engine.GetService<IMigrator>().MigrateAsync();
        }

        /// <summary>
        /// Inserts one row with only the columns given; every other NOT NULL column without a default gets a neutral
        /// value by type. Foreign keys are not checked (the seeding connection is a replica-role session).
        /// </summary>
        public async Task InsertAsync(string table, Dictionary<string, object?> values)
        {
            await using NpgsqlConnection conn = new(Connection);
            await conn.OpenAsync();
            await using (NpgsqlCommand role = new("SET session_replication_role = replica", conn))
                await role.ExecuteNonQueryAsync();

            Dictionary<string, string> filler = [];
            await using (NpgsqlCommand cols = new(
                "SELECT column_name, data_type FROM information_schema.columns WHERE table_name = @t AND is_nullable = 'NO' AND column_default IS NULL AND is_identity = 'NO'", conn))
            {
                cols.Parameters.AddWithValue("t", table);
                await using NpgsqlDataReader r = await cols.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    string column = r.GetString(0);
                    if (values.ContainsKey(column))
                        continue;
                    filler[column] = r.GetString(1) switch
                    {
                        "uuid" => "gen_random_uuid()",
                        "boolean" => "false",
                        "integer" or "bigint" or "smallint" or "numeric" or "double precision" => "0",
                        "timestamp with time zone" or "timestamp without time zone" => "now()",
                        "jsonb" or "json" => "'{}'",
                        _ => "''"
                    };
                }
            }

            List<string> names = [.. values.Keys.Select(k => $"\"{k}\""), .. filler.Keys.Select(k => $"\"{k}\"")];
            List<string> exprs = [.. values.Keys.Select((_, i) => $"@p{i}"), .. filler.Values];
            await using NpgsqlCommand insert = new($"INSERT INTO \"{table}\" ({string.Join(",", names)}) VALUES ({string.Join(",", exprs)})", conn);
            int index = 0;
            foreach (object? value in values.Values)
                insert.Parameters.AddWithValue($"p{index++}", value ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync();
        }

        public async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using NpgsqlConnection conn = new(Connection);
            await conn.OpenAsync();
            await using NpgsqlCommand cmd = new(sql, conn);
            foreach ((string n, object v) in parameters)
                cmd.Parameters.AddWithValue(n, v);
            object? result = await cmd.ExecuteScalarAsync();
            return result is null or DBNull ? default : (T)result;
        }

        public async ValueTask DisposeAsync()
        {
            await using NpgsqlDataSource cleanup = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using NpgsqlCommand drop = cleanup.CreateCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }


    private sealed class PassThroughFold : ITimelineFold
    {
        public TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches) =>
            new(baseDocument, batches.SelectMany(b => TimelineItemKeys.KeysFor(b.Actions, TimelineItemKeys.SaltFor(b))).ToList(), []);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task The_lease_check_inside_the_commit_refuses_a_foreign_owner_and_accepts_the_instance_that_owns_the_row()
    {
        await using Db db = await Db.CreateAsync();
        await db.MigrateApiAsync();
        await db.MigrateEngineAsync();

        ServiceCollection sc = new();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseNpgsql(db.Connection));
        await using ServiceProvider sp = sc.BuildServiceProvider();
        ExecutionLeaseService lease = new(sp.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);

        Guid project = Guid.NewGuid();
        Guid mine = Guid.NewGuid();
        Guid foreign = Guid.NewGuid();
        await db.InsertAsync("projects", new() { ["id"] = project, ["name"] = "p" });
        await db.InsertAsync("workflow_executions", new() { ["id"] = mine, ["project_id"] = project, ["lease_owner"] = lease.InstanceId });
        await db.InsertAsync("workflow_executions", new() { ["id"] = foreign, ["project_id"] = project, ["lease_owner"] = "another-instance" });

        RunTimelineService svc = new(sp.GetRequiredService<IServiceScopeFactory>(), new PassThroughFold(), lease);
        EditTimeline seed = new(Guid.NewGuid(), project, "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);
        string seedJson = System.Text.Json.JsonSerializer.Serialize(seed, EditTimelineJson.Options);

        (await svc.EnsureAsync(foreign, seedJson, default)).Should().BeNull("a run another instance owns is not planted");
        (await svc.EnsureAsync(mine, seedJson, default)).Should().NotBeNull();

        static TimelineCommitRequest Request(Guid run, long baseRevision, string anchor)
        {
            Guid step = Guid.NewGuid();
            TimelineAction action = new(TimelineActionKind.AddNote, TimelineLane.Notes, [anchor], new Dictionary<string, string>(), "t", "why", "Agent", step);
            return new TimelineCommitRequest(run, step, null, null, null, null, null, TimelineBatchMode.Replace, baseRevision, [action]);
        }

        TimelineCommitRequest request = Request(mine, 0, "e1");
        TimelineCommitResult ok = await svc.CommitAsync(request, default);
        ok.Ok.Should().BeTrue(string.Join("; ", ok.Violations ?? []));
        ok.Revision.Should().Be(1);

        // The same instance, but the row now names someone else (the sweeper handed the run over): refused, nothing written.
        await using (NpgsqlConnection conn = new(db.Connection))
        {
            await conn.OpenAsync();
            await using NpgsqlCommand steal = new("UPDATE workflow_executions SET lease_owner = 'sweeper-handover' WHERE id = @id", conn);
            steal.Parameters.AddWithValue("id", mine);
            await steal.ExecuteNonQueryAsync();
        }

        TimelineCommitResult refused = await svc.CommitAsync(Request(mine, 1, "e2"), default);
        refused.Refusal.Should().Be(TimelineRefusalReason.LeaseLost);
        (await db.ScalarAsync<long>("SELECT revision FROM run_timelines WHERE execution_id = @id", ("id", mine))).Should().Be(1);
        (await db.ScalarAsync<long>("SELECT count(*) FROM run_timeline_batches WHERE execution_id = @id", ("id", mine))).Should().Be(1);
    }

    private static async Task<(ServiceProvider Services, RunTimelineService Svc, Guid Run)> BootAsync(Db db)
    {
        await db.MigrateApiAsync();
        await db.MigrateEngineAsync();
        ServiceCollection sc = new();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseNpgsql(db.Connection));
        ServiceProvider sp = sc.BuildServiceProvider();
        ExecutionLeaseService lease = new(sp.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);
        Guid project = Guid.NewGuid();
        Guid run = Guid.NewGuid();
        await db.InsertAsync("projects", new() { ["id"] = project, ["name"] = "p" });
        await db.InsertAsync("workflow_executions", new() { ["id"] = run, ["project_id"] = project, ["lease_owner"] = lease.InstanceId });
        RunTimelineService svc = new(sp.GetRequiredService<IServiceScopeFactory>(), new PassThroughFold(), lease);
        EditTimeline seed = new(Guid.NewGuid(), project, "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);
        (await svc.EnsureAsync(run, System.Text.Json.JsonSerializer.Serialize(seed, EditTimelineJson.Options), default)).Should().NotBeNull();
        return (sp, svc, run);
    }

    private static TimelineCommitRequest Note(Guid run, long baseRevision, string anchor, Guid? step = null)
    {
        Guid s = step ?? Guid.NewGuid();
        TimelineAction action = new(TimelineActionKind.AddNote, TimelineLane.Notes, [anchor], new Dictionary<string, string>(), "t", "why", "Agent", s);
        return new TimelineCommitRequest(run, s, null, null, null, null, null, TimelineBatchMode.Replace, baseRevision, [action]);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task Re_sending_a_batch_on_a_real_jsonb_column_gets_the_stored_answer_and_one_row()
    {
        await using Db db = await Db.CreateAsync();
        (ServiceProvider sp, RunTimelineService svc, Guid run) = await BootAsync(db);
        await using ServiceProvider _ = sp;
        TimelineCommitRequest request = Note(run, 0, "e1");
        TimelineCommitResult first = await svc.CommitAsync(request, default);
        first.Ok.Should().BeTrue(string.Join("; ", first.Violations ?? []));

        // actions_json is jsonb: Postgres hands it back normalized, so only the stored hash can match the re-send.
        TimelineCommitResult again = await svc.CommitAsync(request, default);
        again.Ok.Should().BeTrue();
        again.BatchId.Should().Be(first.BatchId);
        (await db.ScalarAsync<long>("SELECT count(*) FROM run_timeline_batches WHERE execution_id = @id", ("id", run))).Should().Be(1);
        (await db.ScalarAsync<long>("SELECT revision FROM run_timelines WHERE execution_id = @id", ("id", run))).Should().Be(1);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task Two_writers_racing_on_one_run_one_wins_and_the_other_is_refused_without_a_lost_write()
    {
        await using Db db = await Db.CreateAsync();
        (ServiceProvider sp, RunTimelineService svc, Guid run) = await BootAsync(db);
        await using ServiceProvider _ = sp;
        TimelineCommitResult[] results = await Task.WhenAll(
            svc.CommitAsync(Note(run, 0, "a1"), default),
            svc.CommitAsync(Note(run, 0, "b1"), default));
        results.Count(r => r.Ok).Should().Be(1, "exactly one writer wins the revision");
        TimelineCommitResult loser = results.Single(r => !r.Ok);
        loser.Refusal.Should().BeOneOf(TimelineRefusalReason.StaleBase, TimelineRefusalReason.LeaseLost);
        (await db.ScalarAsync<long>("SELECT count(*) FROM run_timeline_batches WHERE execution_id = @id", ("id", run))).Should().Be(1);
        (await db.ScalarAsync<long>("SELECT revision FROM run_timelines WHERE execution_id = @id", ("id", run))).Should().Be(1);
    }
}
