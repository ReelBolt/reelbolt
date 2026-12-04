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
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The team's turn records and crash recovery on a real schema (skipped unless <c>REELBOLT_TEST_PG</c> is set): the unique
/// (execution, team step, sequence) index, the lease check in the write's transaction, and a crashed turn's batches taken back on a Resume.
/// </summary>
[Collection("Postgres")]
public class TeamTurnPostgresTests
{
    private sealed class Db(string baseConnection, string name, string connection) : IAsyncDisposable
    {
        public string Connection { get; } = connection;
        public DbContextOptions<InferenceApiDbContext> Api { get; } = new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(connection).Options;
        public DbContextOptions<WorkflowEngineDbContext> Engine { get; } = new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseNpgsql(connection).Options;

        public static async Task<Db> CreateAsync()
        {
            string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
            string name = "reelbolt_teamturn_test_" + Guid.NewGuid().ToString("N")[..12];
            await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
                await create.ExecuteNonQueryAsync();
            return new Db(baseConnection, name, PostgresTestEnvironment.ForDatabase(baseConnection, name));
        }

        public async Task MigrateAsync()
        {
            await using (InferenceApiDbContext api = new(Api))
                await api.GetService<IMigrator>().MigrateAsync();
            await using WorkflowEngineDbContext engine = new(Engine);
            await engine.GetService<IMigrator>().MigrateAsync();
        }

        public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using NpgsqlConnection conn = new(Connection);
            await conn.OpenAsync();
            await using (NpgsqlCommand role = new("SET session_replication_role = replica", conn))
                await role.ExecuteNonQueryAsync();
            await using NpgsqlCommand cmd = new(sql, conn);
            foreach ((string n, object v) in parameters)
                cmd.Parameters.AddWithValue(n, v);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Inserts one row with only the columns given; every other NOT NULL column without a default gets a neutral value by type.
        /// Foreign keys are not checked (the seeding connection is a replica-role session).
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
            new(baseDocument, batches.SelectMany(b => TimelineItemKeys.KeysFor(b.Actions)).ToList(), []);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task A_crashed_turns_batches_are_superseded_on_resume_and_a_second_writer_of_a_turn_adds_no_second_row()
    {
        await using Db db = await Db.CreateAsync();
        await db.MigrateAsync();

        ServiceCollection sc = new();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseNpgsql(db.Connection));
        await using ServiceProvider sp = sc.BuildServiceProvider();
        IServiceScopeFactory scopes = sp.GetRequiredService<IServiceScopeFactory>();
        ExecutionLeaseService lease = new(scopes, new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);

        Guid project = Guid.NewGuid();
        Guid exec = Guid.NewGuid();
        await db.InsertAsync("projects", new() { ["id"] = project, ["name"] = "p" });
        await db.InsertAsync("workflow_executions", new() { ["id"] = exec, ["project_id"] = project, ["lease_owner"] = lease.InstanceId });

        RunTimelineService svc = new(scopes, new PassThroughFold(), lease);
        EditTimeline seed = new(Guid.NewGuid(), project, "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);
        (await svc.EnsureAsync(exec, System.Text.Json.JsonSerializer.Serialize(seed, EditTimelineJson.Options), default)).Should().NotBeNull();

        EfTeamTurnStore store = new(scopes, lease);

        // Turn 1 completed and was recorded; turn 2 was marked started, wrote a batch, and the process died before its record.
        Guid turn1 = Guid.NewGuid();
        Guid orphan = Guid.NewGuid();
        TimelineAction Act(string anchor, Guid author) => new(TimelineActionKind.AddNote, TimelineLane.Notes, [anchor], new Dictionary<string, string>(), "t", "why", "Agent", author);
        (await store.MarkStartedAsync(exec, null, 10, 1, 2, turn1, default)).Should().BeTrue();
        (await svc.CommitAsync(new TimelineCommitRequest(exec, turn1, null, null, null, null, null, TimelineBatchMode.Replace, 0, [Act("e1", turn1)]), default)).Ok.Should().BeTrue();
        TeamTurnRecord record = new(2, TeamTurnKind.Work, 10, 1, 90, false, "{}", false, TurnId: turn1);
        (await store.AppendAsync(exec, null, 10, 1, record, default)).Should().BeTrue();

        (await store.MarkStartedAsync(exec, null, 10, 2, 3, orphan, default)).Should().BeTrue();
        (await svc.CommitAsync(new TimelineCommitRequest(exec, orphan, null, null, null, null, null, TimelineBatchMode.Replace, 1, [Act("e2", orphan)]), default)).Ok.Should().BeTrue();
        (await db.ScalarAsync<long>("SELECT count(*) FROM run_timeline_batches WHERE execution_id = @id AND superseded_at IS NULL", ("id", exec))).Should().Be(2);

        // The unique index: a second writer of turn 1 adds no second row, and the stored record stands.
        (await store.AppendAsync(exec, null, 10, 1, record with { Score = 5 }, default)).Should().BeTrue();
        (await db.ScalarAsync<long>("SELECT count(*) FROM team_turn_records WHERE execution_id = @id AND sequence = 1", ("id", exec))).Should().Be(1);
        (await db.ScalarAsync<int>("SELECT score FROM team_turn_records WHERE execution_id = @id AND sequence = 1", ("id", exec))).Should().Be(90);
        (await store.ListAsync(exec, 10, default)).Should().ContainSingle("a started marker is never listed as a committed turn");

        // The resume runs under a NEW step-result row, finds the pending marker of turn 2, and takes its batches back before the turn runs again.
        StepExecutionContext resumed = new()
        {
            Execution = new WorkflowExecution { Id = exec, ProjectId = project },
            Step = new WorkflowStep { StepOrder = 10, StepType = StepType.Team },
            AllSteps = [],
            AccumulatedOutput = "",
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "c",
            StepOutputHistory = [],
            StepResultId = Guid.NewGuid()
        };
        TeamSeat lead = new(1, "director");
        TeamTurnRunner runner = new(svc, svc, [], store, resumed, new TeamRoster(lead, [lead], null, []), [record]);
        (await runner.PendingStartedSeatAsync(2, default)).Should().Be(3);
        (await runner.DiscardCrashedTurnAsync(2, default)).Should().BeTrue();
        (await db.ScalarAsync<long>("SELECT count(*) FROM run_timeline_batches WHERE execution_id = @id AND superseded_at IS NULL", ("id", exec))).Should().Be(1);

        // Re-marking the same turn under its new batch id rewrites the marker (one row), so a second crash is found too.
        Guid retry = TeamTurnRunner.TurnId(resumed.StepResultId, 2);
        (await store.MarkStartedAsync(exec, null, 10, 2, 3, retry, default)).Should().BeTrue();
        (await db.ScalarAsync<long>("SELECT count(*) FROM team_turn_records WHERE execution_id = @id AND sequence = -2", ("id", exec))).Should().Be(1);
        (await store.PendingStartedAsync(exec, 10, 2, default))!.Value.TurnId.Should().Be(retry);

        // A run another instance now owns writes nothing: the lease check in the record's transaction refuses it.
        await db.ExecuteAsync("UPDATE workflow_executions SET lease_owner = 'sweeper' WHERE id = @id", ("id", exec));
        (await store.AppendAsync(exec, null, 10, 2, record, default)).Should().BeFalse();
        (await db.ScalarAsync<long>("SELECT count(*) FROM team_turn_records WHERE execution_id = @id AND sequence = 2", ("id", exec))).Should().Be(0);
    }
}
