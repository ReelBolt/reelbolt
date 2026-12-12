using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class RenderJobRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-render-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly ProjectRecord _project;
    private readonly RenderJobStore _jobs;
    private readonly Guid _timelineId;

    public RenderJobRecoveryTests()
    {
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        _store = new LocalStore(_root);
        _project = _store.UpsertProject("trip", folder);
        _jobs = new RenderJobStore(_store);
        _timelineId = Guid.NewGuid();
        var document = TimelineDocuments.Blank(_project.Id, _timelineId, "Render me");
        new TimelineStore(_store).Insert(new TimelineRecord(
            _timelineId, _project.Id, document.Name,
            JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_stale_running_row_is_failed_at_startup()
    {
        var job = _jobs.Enqueue(_project.Id, _timelineId, 1, "{}", "film.mp4", DateTimeOffset.UtcNow);
        _jobs.Start(job.ExecutionId, DateTimeOffset.UtcNow).Should().BeTrue();

        await using var server = await LocalEngineServer.StartAsync(
            _root, 0, new StubProbe(), CancellationToken.None);

        var finished = _jobs.Find(job.ExecutionId);
        finished!.Status.Should().Be(RenderJobStatus.Failed);
        finished.ErrorCode.Should().Be(RenderJobStore.InterruptedCode);
        finished.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_queued_row_is_reenqueued_at_startup_and_reaches_a_final_status()
    {
        var job = _jobs.Enqueue(_project.Id, _timelineId, 1, "{not json", "film.mp4", DateTimeOffset.UtcNow);

        await using var server = await LocalEngineServer.StartAsync(
            _root, 0, new StubProbe(), CancellationToken.None);

        var finished = await WaitForFinalAsync(job.ExecutionId);
        finished.Status.Should().Be(RenderJobStatus.Failed);
        finished.ErrorCode.Should().Be(LocalRenderCodes.RenderFailed);
    }

    [Fact]
    public async Task An_in_flight_job_is_marked_interrupted_when_the_worker_stops()
    {
        var config = new TimelineRenderStepConfig(Guid.NewGuid(), OutputFileName: "film.mp4");
        var job = _jobs.Enqueue(
            _project.Id, _timelineId, 1,
            JsonSerializer.Serialize(config, LocalRenderWorker.ConfigJsonOptions), "film.mp4", DateTimeOffset.UtcNow);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new LocalRenderWorker(_jobs, BlockAsync(started));

        worker.Start();
        worker.Enqueue(job.ExecutionId);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await worker.DisposeAsync();

        var finished = _jobs.Find(job.ExecutionId);
        finished!.Status.Should().Be(RenderJobStatus.Failed);
        finished.ErrorCode.Should().Be(RenderJobStore.InterruptedCode);
    }

    [Fact]
    public async Task A_failed_render_message_carries_no_absolute_path()
    {
        const string path = "/tmp/secret-place/source.mp4";
        var config = new TimelineRenderStepConfig(Guid.NewGuid(), OutputFileName: "film.mp4");
        var job = _jobs.Enqueue(
            _project.Id, _timelineId, 1,
            JsonSerializer.Serialize(config, LocalRenderWorker.ConfigJsonOptions), "film.mp4", DateTimeOffset.UtcNow);
        var worker = new LocalRenderWorker(
            _jobs,
            (_, _, _, _) => Task.FromException<LocalRenderResult>(
                new LocalRenderException(LocalRenderCodes.RenderFailed, $"ffprobe: {path}: No such file")));

        worker.Start();
        worker.Enqueue(job.ExecutionId);
        var finished = await WaitForFinalAsync(job.ExecutionId);
        await worker.DisposeAsync();

        finished.Status.Should().Be(RenderJobStatus.Failed);
        finished.ErrorMessage.Should().NotContain(path).And.NotContain("/tmp/secret-place");
        finished.ErrorMessage.Should().Contain("[path]");
    }

    [Fact]
    public async Task The_active_job_cap_counts_queued_and_running_rows()
    {
        for (var index = 0; index < RenderJobStore.MaxActive; index++)
        {
            _jobs.Enqueue(_project.Id, _timelineId, 1, "{}", "film.mp4", DateTimeOffset.UtcNow);
        }

        _jobs.CountActive().Should().Be(RenderJobStore.MaxActive);
    }

    private static Func<Guid, Guid, TimelineRenderStepConfig, CancellationToken, Task<LocalRenderResult>> BlockAsync(
        TaskCompletionSource started) =>
        async (_, _, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };

    private async Task<RenderJobRecord> WaitForFinalAsync(Guid executionId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var job = _jobs.Find(executionId);
            if (job is not null && job.Status is RenderJobStatus.Passed or RenderJobStatus.Failed or RenderJobStatus.Cancelled)
            {
                return job;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The render job did not reach a final status.");
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
