using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.WorkflowEngine.Execution;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// Resolves a compile's tracked screen-insert requests into render-ready
/// <see cref="ResolvedScreenInsert"/> values and the step's <c>inserts</c> report node.
/// </summary>
/// <remarks>
/// <b>Workspace lifetime.</b> Every <see cref="ResolvedScreenInsert"/> returned in
/// <see cref="ScreenInsertResolution.Inserts"/> names local scratch files materialized in the
/// <see cref="ScreenInsertResolutionRequest.Workspace"/> passed to <see cref="ResolveAsync"/>.
/// Those paths are valid only while that workspace is alive: they are released with it, so the
/// result must be rendered/consumed before the caller lets go of its <c>IMediaWorkspace</c>, and
/// must never be stored, cached or carried past it. A caller that needs the content beyond that
/// window must copy it out while the workspace is still open.
/// </remarks>
internal interface IScreenInsertResolver
{
    /// <summary>
    /// Resolves every insert request in <paramref name="request"/> (plan, config and generated
    /// content), applying the confidence floor, the insert cap, the output-timeline mapping,
    /// corner/mesh geometry, silhouette matting and plate guards. Soft-failure only: an unusable
    /// request is reported in <see cref="ScreenInsertResolution.Node"/> and never fails the caller.
    /// The returned inserts are workspace-scoped — see <see cref="IScreenInsertResolver"/>.
    /// </summary>
    Task<ScreenInsertResolution> ResolveAsync(ScreenInsertResolutionRequest request, CancellationToken ct);
}

/// <summary>
/// Everything one insert resolution needs. <see cref="Config"/> carries the insert requests
/// (manual content), the surface mode and the limits/fit settings; <see cref="PlannedInserts"/>
/// carries the agent plan's requests, already extracted from its JSON by the caller.
/// </summary>
internal sealed record ScreenInsertResolutionRequest(
    RunTimelineStepConfig Config,
    VideoAnalysisArtifact Artifact,
    OutputTimeline Timeline,
    IMediaWorkspace Workspace,
    VideoAnalysisMedia CanonicalMedia,
    Guid ProjectId,
    Guid ExecutionId,
    int StepOrder,
    IReadOnlyList<StepOutputHistoryEntry> StepOutputHistory,
    IReadOnlyList<ScreenInsert>? PlannedInserts,
    string? PlanProblem,
    ScreenInsertPlanOrigin PlanOrigin,
    bool SourcesNormalizedToCanvas,
    bool CoverFit = false,
    IReadOnlyDictionary<int, CropFocus>? CropFocus = null,
    IReadOnlyList<GeneratedScreenInsert>? GeneratedScreenContent = null,
    Func<int, ReframeFitTimeline?>? FitTimeline = null,
    Func<string, Task>? ReportProgress = null);

/// <summary>
/// The outcome of one resolution. The inserts are bound to the <c>IMediaWorkspace</c> supplied to
/// <see cref="IScreenInsertResolver.ResolveAsync"/>: their local scratch paths live exactly as
/// long as that workspace and are invalid once it is released.
/// </summary>
internal sealed class ScreenInsertResolution
{
    internal ScreenInsertResolution(IReadOnlyList<ResolvedScreenInsert> inserts, JsonObject node)
    {
        Inserts = inserts;
        Node = node;
    }

    public IReadOnlyList<ResolvedScreenInsert> Inserts { get; }

    public JsonObject Node { get; }
}

/// <summary>Where the agent plan's insert request came from: an ordinary plan or an accepted pin.</summary>
internal enum ScreenInsertPlanOrigin
{
    Plan,
    Pinned
}

/// <summary>The origin of one insert request, and the exact word the report node shows for it.</summary>
internal enum ScreenInsertOrigin
{
    Plan,
    Pinned,
    Config,
    Generated
}

internal static class ScreenInsertOriginWords
{
    internal static string Word(this ScreenInsertOrigin origin) => origin switch
    {
        ScreenInsertOrigin.Plan => "plan",
        ScreenInsertOrigin.Pinned => "pinned",
        ScreenInsertOrigin.Config => "config",
        _ => "generated"
    };
}

/// <summary>One generated ScreenContent clip offered to the resolver as an insert request.</summary>
internal sealed record GeneratedScreenInsert(string RegionId, string StorageKey);
