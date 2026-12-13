using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.Storage;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The screen-insert side of a render environment, shared by the TimelineRender step and the range source renderer so
/// both resolve an insert intent through the same analyses, workspace and resolver. Holds the media workspace lease
/// the intents render in until it is disposed.
/// </summary>
internal sealed class InsertIntentRenderSetup : IAsyncDisposable
{
    private readonly MediaWorkspaceLease? _lease;

    private InsertIntentRenderSetup(
        ScreenInsertResolver? resolver,
        InsertIntentRenderContext? context,
        MediaWorkspaceLease? lease,
        string? failureCode,
        string? failureMessage)
    {
        Resolver = resolver;
        Context = context;
        _lease = lease;
        FailureCode = failureCode;
        FailureMessage = failureMessage;
    }

    public ScreenInsertResolver? Resolver { get; }

    public InsertIntentRenderContext? Context { get; }

    public string? FailureCode { get; }

    public string? FailureMessage { get; }

    public bool Failed => FailureCode is not null;

    public static IReadOnlyList<string> MediaRefsOf(EditTimeline document) =>
        [.. document.Tracks.SelectMany(t => t.Items ?? [])
            .OfType<InsertClip>().Select(i => i.InsertIntent?.MediaRef).OfType<string>().Distinct(StringComparer.Ordinal)];

    public static async Task<InsertIntentRenderSetup> OpenAsync(
        EditTimeline document,
        WorkflowEngineDbContext db,
        IProjectFileWorkspace workspace,
        IServiceScopeFactory scopeFactory,
        IMediaProbe probe,
        IVideoToolRunner runner,
        VideoEditingOptions options,
        IMediaWorkspaceFactory? mediaWorkspaces,
        VideoScratchSpace scratch,
        Guid projectId,
        Guid organizationId,
        Guid executionId,
        Guid stepId,
        int stepOrder,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        Microsoft.Extensions.Logging.ILogger logger,
        CancellationToken ct)
    {
        IReadOnlyList<string> mediaRefs = MediaRefsOf(document);
        if (mediaRefs.Count == 0)
            return new InsertIntentRenderSetup(null, null, null, null, null);

        string intentScratch = scratch.GetPath("insert-intents");
        Directory.CreateDirectory(intentScratch);
        IReadOnlyDictionary<string, InsertIntentAnalysis> analyses = await InsertIntentAnalyses.LoadAsync(
            db, workspace, projectId, mediaRefs.ToList(), intentScratch, ct);

        MediaWorkspaceLease? lease = null;
        IMediaWorkspace intentWorkspace;
        if (mediaWorkspaces is not null)
        {
            MediaWorkspaceOpenResult opened = await mediaWorkspaces.OpenAsync(new MediaWorkspaceRequest(
                ExecutionId: executionId,
                OrganizationId: organizationId,
                ProjectId: projectId,
                StepId: stepId,
                StepOrder: stepOrder,
                JobType: RunnerJobType.MediaProcess,
                Purpose: $"timeline.render.inserts:{stepOrder}",
                RunnerEligible: false), ct).ConfigureAwait(false);
            if (opened.Lease is null)
                return new InsertIntentRenderSetup(
                    null, null, null, opened.FailureCode ?? "RENDER_FAILED", opened.Message ?? "The render workspace could not be opened.");
            lease = opened.Lease;
            intentWorkspace = opened.Lease.Workspace;
        }
        else
        {
            intentWorkspace = LocalMediaWorkspace.Create(scratch, runner, workspace, projectId, logger);
        }

        ScreenInsertResolver resolver = new(
            workspace, scopeFactory, probe, runner, Options.Create(options), NullLogger<ScreenInsertResolver>.Instance);
        InsertIntentRenderContext context = new(analyses, intentWorkspace, projectId, executionId, stepOrder, [], assets);
        return new InsertIntentRenderSetup(resolver, context, lease, null, null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_lease is not null)
            await _lease.DisposeAsync();
    }
}
