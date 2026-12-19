#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.DeviceCloud;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.DeviceCloud;

public class DeviceCloudStagedSweepTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private static DeviceCloudJob FinishedImageJob(string requestJson, DateTime completedAt) => new()
    {
        Id = Guid.NewGuid(),
        OrganizationId = Guid.NewGuid(),
        DeviceId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Capability = DeviceCloudCapabilities.Image,
        State = DeviceCloudJobStates.Succeeded,
        RequestJson = requestJson,
        HoldClosed = true,
        CreatedAt = completedAt.AddMinutes(-1),
        UpdatedAt = completedAt,
        CompletedAt = completedAt
    };

    private static DeviceCloudJobProcessor ProcessorOver(InferenceApiDbContext db, IFileStorageService storage) => new(
        db, new Mock<IInferenceProviderResolver>().Object, new Mock<ISpeechSynthesisClientFactory>().Object,
        new Mock<IVideoGenerationClientFactory>().Object, storage, Options.Create(new DeviceCloudOptions()),
        NullLogger<DeviceCloudJobProcessor>.Instance, null, new FixedClock(Now));

    [Fact]
    public void The_staged_source_query_filters_on_plain_columns_only_so_it_translates_on_postgres()
    {
        using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=never_connected;Username=u;Password=test-not-a-key").Options);

        string sql = DeviceCloudJobProcessor.FinishedImageJobs(db, Now, Now.AddDays(-1)).ToQueryString();

        string where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];
        where.Should().NotContainEquivalentOf("request_json");
        where.Should().NotContainEquivalentOf("LIKE");
        where.Should().NotContainEquivalentOf("strpos");
        where.Should().NotContainEquivalentOf("position(");
    }

    [Theory]
    [InlineData("{\"sourceKey\":\"projects/a/agentFiles/x.png\"}")]
    [InlineData("{\"sourceKey\": \"projects/a/agentFiles/x.png\"}")]
    [InlineData("{\n  \"imageMode\": \"edit\",\n  \"sourceKey\": \"projects/a/agentFiles/x.png\"\n}")]
    public async Task The_sweep_finds_the_source_key_in_compact_and_spaced_json_forms(string json)
    {
        DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using InferenceApiDbContext db = new(options);
        db.DeviceCloudJobs.Add(FinishedImageJob(json, Now.AddHours(-1)));
        await db.SaveChangesAsync();
        Mock<IFileStorageService> storage = new();

        int swept = await ProcessorOver(db, storage.Object).DeleteStagedSourcesAsync(CancellationToken.None);

        swept.Should().Be(1);
        storage.Verify(s => s.DeleteAsync(It.IsAny<Guid>(), "projects/a/agentFiles/x.png", It.IsAny<CancellationToken>()), Times.Once);
        DeviceCloudWork.Read((await db.DeviceCloudJobs.SingleAsync()).RequestJson)!.SourceKey.Should().BeNull();
    }

    private static string Staged(int n) => "{\"sourceKey\":\"projects/a/agentFiles/" + n + ".png\"}";

    [Fact]
    public async Task A_cycle_of_pages_reaches_old_staged_rows_behind_more_cleaned_rows_than_the_batch()
    {
        DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using InferenceApiDbContext db = new(options);
        for (int i = 0; i < 450; i++)
            db.DeviceCloudJobs.Add(FinishedImageJob("{\"sourceKey\":null}", Now.AddDays(-400).AddMinutes(i)));
        DeviceCloudJob oldStaged = FinishedImageJob(Staged(1), Now.AddDays(-400).AddMinutes(449).AddSeconds(30));
        db.DeviceCloudJobs.Add(oldStaged);
        await db.SaveChangesAsync();
        Mock<IFileStorageService> storage = new();
        DeviceCloudJobProcessor processor = ProcessorOver(db, storage.Object);

        int deleted = 0;
        DateTime? cursor = null;
        int pages = 0;
        do
        {
            StagedSourcePage page = await processor.SweepStagedSourcesAsync(cursor, CancellationToken.None);
            deleted += page.Deleted;
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null);

        deleted.Should().Be(1);
        pages.Should().BeGreaterThan(1);
        storage.Verify(s => s.DeleteAsync(oldStaged.Id, "projects/a/agentFiles/1.png", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_failed_delete_keeps_the_marker_and_is_retried_in_the_next_cycle()
    {
        DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using InferenceApiDbContext db = new(options);
        db.DeviceCloudJobs.Add(FinishedImageJob(Staged(2), Now.AddHours(-1)));
        await db.SaveChangesAsync();
        Mock<IFileStorageService> storage = new();
        storage.SetupSequence(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("storage down"))
            .Returns(Task.CompletedTask);
        DeviceCloudJobProcessor processor = ProcessorOver(db, storage.Object);

        (await processor.SweepStagedSourcesAsync(null, CancellationToken.None)).Deleted.Should().Be(0);
        DeviceCloudWork.Read((await db.DeviceCloudJobs.SingleAsync()).RequestJson)!.SourceKey.Should().NotBeNull();
        (await processor.SweepStagedSourcesAsync(null, CancellationToken.None)).Deleted.Should().Be(1);

        DeviceCloudWork.Read((await db.DeviceCloudJobs.SingleAsync()).RequestJson)!.SourceKey.Should().BeNull();
    }

    [Fact]
    public async Task A_throwing_staged_sweep_never_stops_the_worker_dispatching_jobs()
    {
        string name = Guid.NewGuid().ToString();
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("storage timed out"));
        Mock<IInferenceProviderResolver> providers = new();
        providers.Setup(p => p.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResolvedSpeechSynthesisProvider?)null);
        ServiceCollection services = new();
        services.AddDbContext<InferenceApiDbContext>(o => o.UseInMemoryDatabase(name));
        services.AddSingleton(providers.Object);
        services.AddSingleton(new Mock<ISpeechSynthesisClientFactory>().Object);
        services.AddSingleton(new Mock<IVideoGenerationClientFactory>().Object);
        services.AddSingleton(storage.Object);
        services.AddSingleton(Options.Create(new DeviceCloudOptions()));
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddScoped<DeviceCloudJobProcessor>();
        await using ServiceProvider provider = services.BuildServiceProvider();
        Guid queuedId;
        using (IServiceScope seed = provider.CreateScope())
        {
            InferenceApiDbContext db = seed.ServiceProvider.GetRequiredService<InferenceApiDbContext>();
            db.DeviceCloudJobs.Add(FinishedImageJob("{\"sourceKey\":\"projects/a/agentFiles/x.png\"}", DateTime.UtcNow.AddHours(-1)));
            DeviceCloudJob queued = new()
            {
                Id = Guid.NewGuid(),
                OrganizationId = Guid.NewGuid(),
                DeviceId = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                Capability = DeviceCloudCapabilities.Speech,
                State = DeviceCloudJobStates.Queued,
                RequestJson = new DeviceCloudWork(null, "tts", "Hello", null, null, null, 0, null, null).ToJson(),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.DeviceCloudJobs.Add(queued);
            queuedId = queued.Id;
            await db.SaveChangesAsync();
        }

        DeviceCloudWorker worker = new(
            provider.GetRequiredService<IServiceScopeFactory>(), new DeviceCloudJobSignal(), Options.Create(new DeviceCloudOptions()),
            NullLogger<DeviceCloudWorker>.Instance);
        using SemaphoreSlim slots = new(2);

        Func<Task> sweep = () => worker.SweepAsync(slots, CancellationToken.None);

        await sweep.Should().NotThrowAsync();
        (await StateOfAsync(provider, queuedId, DeviceCloudJobStates.Failed)).Should().Be(DeviceCloudJobStates.Failed);
    }

    private static async Task<string> StateOfAsync(IServiceProvider provider, Guid jobId, string awaited)
    {
        string state = string.Empty;
        for (int i = 0; i < 200 && state != awaited; i++)
        {
            using IServiceScope scope = provider.CreateScope();
            state = (await scope.ServiceProvider.GetRequiredService<InferenceApiDbContext>().DeviceCloudJobs.AsNoTracking().SingleAsync(j => j.Id == jobId)).State;
            if (state != awaited) await Task.Delay(25);
        }

        return state;
    }

    private static DeviceCloudJob QueuedSpeech() => new()
    {
        Id = Guid.NewGuid(),
        OrganizationId = Guid.NewGuid(),
        DeviceId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Capability = DeviceCloudCapabilities.Speech,
        State = DeviceCloudJobStates.Queued,
        RequestJson = new DeviceCloudWork(null, "tts", "Hello", null, null, null, 0, null, null).ToJson(),
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    [Fact]
    public async Task A_long_running_job_never_holds_a_new_queued_job_past_the_next_sweep()
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        string dbName = Guid.NewGuid().ToString();
        Mock<IInferenceProviderResolver> providers = new();
        providers.Setup(p => p.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref calls) == 1) await gate.Task;
                return (ResolvedSpeechSynthesisProvider?)null;
            });
        ServiceCollection services = new();
        services.AddDbContext<InferenceApiDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton(providers.Object);
        services.AddSingleton(new Mock<ISpeechSynthesisClientFactory>().Object);
        services.AddSingleton(new Mock<IVideoGenerationClientFactory>().Object);
        services.AddSingleton(new Mock<IFileStorageService>().Object);
        services.AddSingleton(Options.Create(new DeviceCloudOptions()));
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddScoped<DeviceCloudJobProcessor>();
        await using ServiceProvider provider = services.BuildServiceProvider();
        DeviceCloudJob slow = QueuedSpeech();
        DeviceCloudJob fresh = QueuedSpeech();
        using (IServiceScope seed = provider.CreateScope())
        {
            InferenceApiDbContext db = seed.ServiceProvider.GetRequiredService<InferenceApiDbContext>();
            db.DeviceCloudJobs.Add(slow);
            await db.SaveChangesAsync();
        }

        DeviceCloudWorker worker = new(
            provider.GetRequiredService<IServiceScopeFactory>(), new DeviceCloudJobSignal(), Options.Create(new DeviceCloudOptions()),
            NullLogger<DeviceCloudWorker>.Instance);
        using SemaphoreSlim slots = new(2);
        Task firstSweep = worker.SweepAsync(slots, CancellationToken.None);
        Task finished = await Task.WhenAny(firstSweep, Task.Delay(TimeSpan.FromSeconds(5)));
        for (int i = 0; i < 1200 && Volatile.Read(ref calls) == 0; i++) await Task.Delay(25);
        Volatile.Read(ref calls).Should().Be(1);
        using (IServiceScope seed = provider.CreateScope())
        {
            InferenceApiDbContext db = seed.ServiceProvider.GetRequiredService<InferenceApiDbContext>();
            db.DeviceCloudJobs.Add(fresh);
            await db.SaveChangesAsync();
        }

        bool firstSweepReturned = finished == firstSweep;
        if (firstSweepReturned) await worker.SweepAsync(slots, CancellationToken.None);

        string freshState = await StateOfAsync(provider, fresh.Id, DeviceCloudJobStates.Failed);
        gate.SetResult();
        await firstSweep;

        firstSweepReturned.Should().BeTrue();
        freshState.Should().Be(DeviceCloudJobStates.Failed);
    }

    [PostgresFact]
    [Trait("Category", "Postgres")]
    public async Task The_staged_source_sweep_runs_on_a_real_postgres_with_jsonb_request_json()
    {
        string baseConnection = PostgresTestEnvironment.BaseConnectionString()!;
        string name = "reelbolt_staged_sweep_" + Guid.NewGuid().ToString("N")[..12];
        await using NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
        await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
            await create.ExecuteNonQueryAsync();
        try
        {
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseNpgsql(PostgresTestEnvironment.ForDatabase(baseConnection, name)).Options;
            await using (InferenceApiDbContext migrate = new(options))
                await migrate.GetService<IMigrator>().MigrateAsync();
            await using InferenceApiDbContext db = new(options);
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("SET session_replication_role = replica");
            DeviceCloudJob job = FinishedImageJob("{\"sourceKey\": \"projects/a/agentFiles/x.png\", \"imageMode\": \"edit\"}", Now.AddHours(-1));
            db.DeviceCloudJobs.Add(job);
            await db.SaveChangesAsync();
            Mock<IFileStorageService> storage = new();

            int swept = await ProcessorOver(db, storage.Object).DeleteStagedSourcesAsync(CancellationToken.None);

            swept.Should().Be(1);
            storage.Verify(s => s.DeleteAsync(job.Id, "projects/a/agentFiles/x.png", It.IsAny<CancellationToken>()), Times.Once);
            DeviceCloudWork.Read((await db.DeviceCloudJobs.AsNoTracking().SingleAsync()).RequestJson)!.SourceKey.Should().BeNull();
        }
        finally
        {
            await using NpgsqlCommand drop = admin.CreateCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
