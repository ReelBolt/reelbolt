using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Telemetry;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Services.Telemetry;

[Collection("Postgres")]
[Trait("Category", "Postgres")]
public class EditorPerfPostgresTests
{
    private static async Task WithDatabase(Func<string, Task> body)
    {
        string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
        string dbName = "reelbolt_perf_" + Guid.NewGuid().ToString("N")[..12];
        await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {dbName}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        string cs = PostgresTestEnvironment.ForDatabase(baseConnection, dbName, 40);
        try
        {
            await using InferenceApiDbContext db = Db(cs);
            await db.GetService<IMigrator>().MigrateAsync();
            await body(cs);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using NpgsqlDataSource dropAdmin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using NpgsqlCommand drop = dropAdmin.CreateCommand($"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static InferenceApiDbContext Db(string cs) =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseNpgsql(cs).Options);

    private static async Task<bool> Append(string cs, Guid user, string sessionId, int cap)
    {
        await using InferenceApiDbContext db = Db(cs);
        DateTimeOffset startOfDay = new(DateTime.UtcNow.Date, TimeSpan.Zero);
        return await new ProductEventLog(db).ClaimAndAppendWithMetricsAsync(
            user, null, ProductEventNames.EditorPerfSummary, $"{ProductEventNames.EditorPerfSummary}:{sessionId}",
            "{}", ProductEventSources.Client, startOfDay, cap, CancellationToken.None);
    }

    private static async Task<int> Rows(string cs, Guid user)
    {
        await using InferenceApiDbContext db = Db(cs);
        return await db.ProductEvents.CountAsync(e => e.UserId == user && e.Event == ProductEventNames.EditorPerfSummary);
    }

    private static async Task<bool[]> AppendWhileTheUserLockIsHeld(string cs, Guid user, string?[] sessionIds, int cap)
    {
        await using NpgsqlConnection holder = new(cs);
        await holder.OpenAsync();
        await using NpgsqlTransaction hold = await holder.BeginTransactionAsync();
        await using (NpgsqlCommand take = new(ProductEventLog.UserAdvisoryLockSql, holder, hold))
        {
            take.Parameters.Add(new NpgsqlParameter("p_user_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = user });
            await take.ExecuteNonQueryAsync();
        }

        Task<bool>[] appends = sessionIds.Select(id => Task.Run(() => Append(cs, user, id ?? Guid.NewGuid().ToString("D"), cap))).ToArray();

        const string waiting = "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted "
            + "AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        long queued = 0;
        while (queued < sessionIds.Length && DateTime.UtcNow < deadline)
        {
            await using NpgsqlCommand count = new(waiting, holder);
            queued = Convert.ToInt64(await count.ExecuteScalarAsync());
            if (queued < sessionIds.Length) await Task.Delay(50);
        }

        queued.Should().Be(sessionIds.Length, "every append must be in flight and queued behind the per-user lock before the lock is released");
        await hold.CommitAsync();
        return await Task.WhenAll(appends);
    }

    [PostgresFact]
    public async Task Concurrent_distinct_sessions_never_exceed_the_daily_cap()
    {
        await WithDatabase(async cs =>
        {
            Guid user = Guid.NewGuid();

            bool[] results = await AppendWhileTheUserLockIsHeld(cs, user, new string?[24], 5);

            results.Count(r => r).Should().Be(5);
            (await Rows(cs, user)).Should().Be(5);
        });
    }

    [PostgresFact]
    public async Task Concurrent_retries_of_one_session_append_one_row()
    {
        await WithDatabase(async cs =>
        {
            Guid user = Guid.NewGuid();
            string session = Guid.NewGuid().ToString("D");

            bool[] results = await AppendWhileTheUserLockIsHeld(cs, user, Enumerable.Repeat<string?>(session, 12).ToArray(), 200);

            results.Count(r => r).Should().Be(1, "exactly one retry newly claims the session");
            (await Rows(cs, user)).Should().Be(1);
        });
    }
}
