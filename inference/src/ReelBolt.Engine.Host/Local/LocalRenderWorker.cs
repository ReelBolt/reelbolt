using System.Text.Json;
using System.Threading.Channels;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Engine.Host.Local;

/// <summary>Runs queued local renders one at a time, in queue order, and writes each outcome to its row.</summary>
public sealed class LocalRenderWorker : IAsyncDisposable
{
    public static readonly JsonSerializerOptions ConfigJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RenderJobStore _jobs;
    private readonly Func<Guid, Guid, TimelineRenderStepConfig, CancellationToken, Task<LocalRenderResult>> _renderAsync;
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public LocalRenderWorker(RenderJobStore jobs, LocalTimelineRender render)
        : this(jobs, (projectId, timelineId, config, ct) => render.RenderAsync(projectId, timelineId, config, null, ct))
    {
    }

    internal LocalRenderWorker(
        RenderJobStore jobs,
        Func<Guid, Guid, TimelineRenderStepConfig, CancellationToken, Task<LocalRenderResult>> renderAsync)
    {
        _jobs = jobs;
        _renderAsync = renderAsync;
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    public void Enqueue(Guid executionId) => _queue.Writer.TryWrite(executionId);

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var executionId in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await RunOneAsync(executionId, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task RunOneAsync(Guid executionId, CancellationToken ct)
    {
        if (_jobs.Find(executionId) is not { } job || job.Status != RenderJobStatus.Queued)
        {
            return;
        }

        if (!_jobs.Start(executionId, DateTimeOffset.UtcNow))
        {
            return;
        }

        try
        {
            var config = JsonSerializer.Deserialize<TimelineRenderStepConfig>(job.ConfigJson, ConfigJsonOptions);
            if (config is null)
            {
                _jobs.Fail(executionId, LocalRenderCodes.RenderFailed, "The render request could not be read.", DateTimeOffset.UtcNow);
                return;
            }

            var result = await _renderAsync(job.ProjectId, job.TimelineId, config, ct).ConfigureAwait(false);
            _jobs.Pass(executionId, result.FileId, result.Report.ToJsonString(), DateTimeOffset.UtcNow);
        }
        catch (LocalRenderException ex)
        {
            _jobs.Fail(executionId, ex.Code, OneSentence(ex.Message), DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _jobs.Fail(executionId, RenderJobStore.InterruptedCode, RenderJobStore.InterruptedMessage, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _jobs.Fail(executionId, LocalRenderCodes.RenderFailed, OneSentence(ex.Message), DateTimeOffset.UtcNow);
        }
    }

    private static string OneSentence(string message)
    {
        var line = RenderErrorText.Scrub(message).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= 300 ? line : line[..300];
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _stop.Cancel();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }
}
