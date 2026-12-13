using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// A render-time insert intent the engine could not resolve. Every code names the failure; the message is the plain
/// sentence the customer reads. These are real failures, never a silent flat fallback.
/// </summary>
public sealed class InsertIntentException(string code, string message, string? field = null) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>The wire field a resolved-payload refusal names, or null for the legacy codes.</summary>
    public string? Field { get; } = field;
}

/// <summary>One analysed media an intent can name: the analysis artifact and the canonical media it was measured on.</summary>
internal sealed record InsertIntentAnalysis(VideoAnalysisArtifact Artifact, VideoAnalysisMedia CanonicalMedia);

/// <summary>
/// Everything the render stage needs to resolve intent inserts: the analyses its media references name, a workspace
/// the resolver may stage content into, and the assets the render already staged (so the resolved clip points at the
/// content the renderer will composite).
/// </summary>
internal sealed record InsertIntentRenderContext(
    IReadOnlyDictionary<string, InsertIntentAnalysis> Analyses,
    IMediaWorkspace? Workspace,
    Guid ProjectId,
    Guid ExecutionId,
    int StepOrder,
    IReadOnlyList<StepOutputHistoryEntry> StepOutputHistory,
    IReadOnlyDictionary<AssetRef, LocalAsset> Assets,
    /// <summary>The host's eager resolved answers by <see cref="InsertIntentKey"/>; null when the host sends none.</summary>
    IReadOnlyDictionary<string, InsertResolutionWire>? WireResolutions = null,
    /// <summary>The lazy form: asks the host for one insert's resolution when the eager map has none.</summary>
    Func<InsertIntent, CancellationToken, Task<InsertResolutionWire?>>? ResolveInsert = null);

/// <summary>
/// Resolves every <see cref="InsertClip.InsertIntent"/> in a render document through the engine's one screen-insert
/// resolver, before the segment planner and the region recipe hash see the document. The resolved quad, mesh, matte,
/// reflections and content fit replace the intent, so the cache identity of a region follows the RESOLVED geometry:
/// two documents with the same intent resolve identically and share a cache entry, and a change in the resolution
/// misses. A document with no intent is returned untouched.
/// </summary>
internal static class InsertIntentStage
{
    public const string MissingAnalysisCode = "insert_intent_analysis_missing";
    public const string RegionGoneCode = "insert_intent_region_gone";
    public const string ContentUnreadableCode = "insert_intent_content_unreadable";
    public const string StepContentUnavailableCode = "insert_intent_step_content_unavailable";
    public const string UnresolvedCode = "insert_intent_unresolved";
    public const string ResolverUnavailableCode = "insert_intent_resolver_unavailable";
    public const string MeshUnviableCode = "insert_intent_mesh_unviable";
    public const string SourceMissingCode = "insert_intent_source_missing";
    public const string CarrierAmbiguousCode = "insert_intent_carrier_ambiguous";

    /// <summary>No resolution was supplied for this intent (eager map and callback both empty).</summary>
    public const string UnresolvedWireCode = InsertWireCodes.Unresolved;

    /// <summary>The host's resolved payload failed the engine's bounds.</summary>
    public const string InvalidWireCode = InsertWireCodes.Invalid;

    public const string MissingAnalysisMessage =
        "The screen this insert names is not in an analysis of that video any more, so the film was not made. " +
        "Run the video analysis again with screen inserts turned on, then add the insert again.";

    public const string RegionGoneMessage =
        "The screen this insert names is not in the video any more, so the film was not made. Choose the screen again on the current footage.";

    public const string ContentUnreadableMessage =
        "The video or picture used as insert content could not be read, so the film was not made. Upload the file again, " +
        "or export it as MP4, then run it again.";

    public const string StepContentUnavailableMessage =
        "Insert content cannot be a step output in a timeline: a timeline has no run to point a step at, so the film was not made. " +
        "Use a project file or a step result as the insert content instead.";

    public const string ResolverUnavailableMessage =
        "This server's ffmpeg cannot composite a screen insert (the perspective or alphamerge filter is missing), so the film was not made.";

    public const string SourceMissingMessage =
        "The source this insert names is not in the video analysis any more, so the film was not made. Run the video analysis again, then add the insert again.";

    public const string CarrierAmbiguousMessage =
        "The clip this screen insert was pinned to appears more than once in this film, and those clips disagree about " +
        "whether the picture is held, so the film was not made. Pin the screen again on the clip you mean.";

    public const string UnresolvedWireMessage = InsertWireCodes.UnresolvedMessage;

    public const string InvalidWireMessage = InsertWireCodes.InvalidMessage;

    /// <summary>The resolved document and the geometry fingerprint of every intent insert (keyed by its id).</summary>
    internal sealed record Outcome(EditTimeline Document, IReadOnlyDictionary<Guid, string> Fingerprints);

    public static async Task<Outcome> ApplyAsync(
        EditTimeline document,
        IScreenInsertResolver? resolver,
        InsertIntentRenderContext context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(context);

        int intentCount = document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>()
            .Count(i => i.InsertIntent is not null);
        if (intentCount > InsertResolutionWire.MaxInsertsPerDocument)
        {
            throw new InsertIntentException(
                InvalidWireCode,
                $"{InvalidWireMessage} (insertResolutions: a document may hold at most {InsertResolutionWire.MaxInsertsPerDocument} inserts)",
                "insertResolutions");
        }

        Dictionary<Guid, string> fingerprints = [];
        List<Track> tracks = [];
        var budget = new IntentBudget();
        bool changed = false;
        foreach (Track track in document.Tracks)
        {
            List<Item> items = [];
            foreach (Item item in track.Items ?? [])
            {
                if (item is InsertClip { InsertIntent: { } intent } insert)
                {
                    (InsertClip resolved, string fingerprint) = await ResolveOneAsync(document, insert, intent, resolver, context, budget, ct);
                    fingerprints[resolved.Id] = fingerprint;
                    items.Add(resolved);
                    changed = true;
                }
                else
                {
                    items.Add(item);
                }
            }

            tracks.Add(track with { Items = items });
        }

        return changed ? new Outcome(document with { Tracks = tracks }, fingerprints) : new Outcome(document, fingerprints);
    }

    private sealed class IntentBudget
    {
        public long Keyframes { get; set; }
    }

    private static async Task<(InsertClip Resolved, string Fingerprint)> ResolveOneAsync(
        EditTimeline document,
        InsertClip insert,
        InsertIntent intent,
        IScreenInsertResolver? resolver,
        InsertIntentRenderContext context,
        IntentBudget budget,
        CancellationToken ct)
    {
        (InsertResolutionWire Wire, string Source)? wire = await WireForAsync(intent, context, ct).ConfigureAwait(false);
        if (wire is { } found)
        {
            budget.Keyframes += found.Wire.Keyframes.Count + (found.Wire.Mesh?.Keyframes.Count ?? 0);
            if (budget.Keyframes > InsertResolutionWire.TotalKeyframeCap)
            {
                throw new InsertIntentException(
                    InvalidWireCode,
                    $"{InvalidWireMessage} (the render carries more than {InsertResolutionWire.TotalKeyframeCap} keyframes in all)",
                    "insertResolutions");
            }

            bool held = TryHeldSourceSec(document, insert, intent, out _);
            return ResolveFromWire(insert, intent, found.Wire, found.Source, context, held);
        }

        if (resolver is null)
        {
            throw new InsertIntentException(UnresolvedWireCode, UnresolvedWireMessage);
        }

        return await ResolveAsync(document, insert, intent, resolver, context, ct).ConfigureAwait(false);
    }

    private static async Task<(InsertResolutionWire Wire, string Source)?> WireForAsync(
        InsertIntent intent, InsertIntentRenderContext context, CancellationToken ct)
    {
        string key = InsertIntentKey.For(intent);
        if (context.WireResolutions is { } eager && eager.TryGetValue(key, out InsertResolutionWire? found))
        {
            return (found, $"insertResolutions.{key}");
        }

        if (context.ResolveInsert is { } resolve)
        {
            InsertResolutionWire? answer = await resolve(intent, ct).ConfigureAwait(false);
            if (answer is not null)
            {
                return (answer, "insert.resolve");
            }
        }

        return null;
    }

    private static (InsertClip Resolved, string Fingerprint) ResolveFromWire(
        InsertClip insert,
        InsertIntent intent,
        InsertResolutionWire wire,
        string sourceField,
        InsertIntentRenderContext context,
        bool held)
    {
        try
        {
            wire.Validate();
            long length = insert.RecordOut - insert.RecordIn;
            if (length <= 0)
            {
                throw new InsertResolutionWireException("keyframes", "the insert has no frame window");
            }

            for (int i = 0; i < wire.Keyframes.Count; i++)
            {
                long frame = wire.Keyframes[i].FrameIndex;
                if (frame >= length || insert.RecordIn > long.MaxValue - frame)
                {
                    throw new InsertResolutionWireException(
                        $"keyframes[{i}].frameIndex", "the frame lies outside the insert's own window");
                }
            }

            if (wire.Mesh is { } mesh)
            {
                for (int i = 0; i < mesh.Keyframes.Count; i++)
                {
                    long frame = mesh.Keyframes[i].FrameIndex;
                    if (frame >= length || insert.RecordIn > long.MaxValue - frame)
                    {
                        throw new InsertResolutionWireException(
                            $"mesh.keyframes[{i}].frameIndex", "the frame lies outside the insert's own window");
                    }
                }
            }
        }
        catch (InsertResolutionWireException e)
        {
            throw new InsertIntentException(
                InvalidWireCode, $"{InvalidWireMessage} ({e.Field}: {e.Message})", $"{sourceField}.{e.Field}");
        }

        AssetRef contentRef = RequireContentAsset(insert, intent, context);
        if (wire.ContentFit is { } fit
            && context.Assets.TryGetValue(contentRef, out LocalAsset? content)
            && content.Probe.Width > 0 && content.Probe.Height > 0)
        {
            bool impossible = fit.Mode switch
            {
                "contain" => fit.TargetWidth < content.Probe.Width || fit.TargetHeight < content.Probe.Height,
                "cover" => fit.TargetWidth > content.Probe.Width || fit.TargetHeight > content.Probe.Height,
                _ => false,
            };
            if (impossible)
            {
                throw new InsertIntentException(
                    InvalidWireCode,
                    $"{InvalidWireMessage} ({sourceField}.contentFit: the box cannot pad or crop this content's probed size)",
                    $"{sourceField}.contentFit");
            }
        }

        VideoAnalysisMedia media = new(0, 1, 1, wire.CanvasWidth, wire.CanvasHeight, null, null);
        InsertClip resolved = BuildClip(insert, intent, wire.ToResolved(), contentRef, media, held);
        return (resolved, Fingerprint(resolved, context.Assets));
    }

    /// <summary>
    /// Resolves every insert intent through the hosted resolver and returns the wire payload the engine
    /// process path sends: the same region, mesh, matte and fit the hosted in-process render builds.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, InsertResolutionWire>> ResolveWireAsync(
        EditTimeline document,
        IScreenInsertResolver resolver,
        InsertIntentRenderContext context,
        CancellationToken ct)
    {
        var wires = new Dictionary<string, InsertResolutionWire>(StringComparer.Ordinal);
        foreach (InsertClip insert in document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>())
        {
            if (insert.InsertIntent is not { } intent)
            {
                continue;
            }

            if (!context.Analyses.TryGetValue(intent.MediaRef, out InsertIntentAnalysis? analysis))
            {
                throw new InsertIntentException(MissingAnalysisCode, MissingAnalysisMessage);
            }

            VideoInsertRegionTrack? track = (analysis.Artifact.InsertRegions ?? [])
                .FirstOrDefault(t => string.Equals(t.Id, intent.RegionId, StringComparison.Ordinal)
                    && (intent.SourceIndex is null || t.SourceIndex == intent.SourceIndex));
            if (track is null)
            {
                throw new InsertIntentException(RegionGoneCode, RegionGoneMessage);
            }

            VideoAnalysisMedia canonicalMedia = CanonicalMediaFor(analysis, intent.SourceIndex);
            VideoAnalysisArtifact artifact = analysis.Artifact;
            if (TryHeldSourceSec(document, insert, intent, out double heldSourceSec) && track.Keyframes is { Count: > 0 })
            {
                VideoInsertRegionTrack heldTrack = track with { Keyframes = [ScreenInsertGeometry.QuadAt(track, heldSourceSec)] };
                artifact = artifact with
                {
                    InsertRegions = [.. (artifact.InsertRegions ?? []).Select(t => ReferenceEquals(t, track) ? heldTrack : t)]
                };
                track = heldTrack;
            }

            int fpsNum = canonicalMedia.FpsNum > 0 ? canonicalMedia.FpsNum : 30;
            int fpsDen = canonicalMedia.FpsDen > 0 ? canonicalMedia.FpsDen : 1;
            ResolvedSpan span = new(
                track.StartSec, track.EndSec, track.StartSec, track.EndSec,
                (long)Math.Round(track.StartSec * fpsNum / (double)fpsDen),
                (long)Math.Round(track.EndSec * fpsNum / (double)fpsDen),
                track.SourceIndex);
            OutputTimeline timeline = OutputTimeline.Build([span], []);

            _ = RequireContentAsset(insert, intent, context);
            if (context.Workspace is null)
            {
                throw new InsertIntentException(ResolverUnavailableCode, ResolverUnavailableMessage);
            }

            ScreenInsertResolution resolution = await resolver.ResolveAsync(
                new ScreenInsertResolutionRequest(
                    ConfigFor(intent),
                    artifact,
                    timeline,
                    context.Workspace,
                    canonicalMedia,
                    context.ProjectId,
                    context.ExecutionId,
                    context.StepOrder,
                    context.StepOutputHistory,
                    PlannedInserts: null,
                    PlanProblem: null,
                    PlanOrigin: ScreenInsertPlanOrigin.Plan,
                    SourcesNormalizedToCanvas: false),
                ct).ConfigureAwait(false);
            ResolvedScreenInsert resolved = resolution.Inserts.FirstOrDefault() ?? throw Failure(resolution.Node);
            wires[InsertIntentKey.For(intent)] = InsertResolutionWire.From(resolved, canonicalMedia.Width, canonicalMedia.Height);
        }

        return wires;
    }

    private static async Task<(InsertClip Resolved, string Fingerprint)> ResolveAsync(
        EditTimeline document,
        InsertClip insert,
        InsertIntent intent,
        IScreenInsertResolver resolver,
        InsertIntentRenderContext context,
        CancellationToken ct)
    {
        if (!context.Analyses.TryGetValue(intent.MediaRef, out InsertIntentAnalysis? analysis))
            throw new InsertIntentException(MissingAnalysisCode, MissingAnalysisMessage);

        VideoInsertRegionTrack? track = (analysis.Artifact.InsertRegions ?? [])
            .FirstOrDefault(t => string.Equals(t.Id, intent.RegionId, StringComparison.Ordinal)
                && (intent.SourceIndex is null || t.SourceIndex == intent.SourceIndex));
        if (track is null)
            throw new InsertIntentException(RegionGoneCode, RegionGoneMessage);

        VideoAnalysisMedia canonicalMedia = CanonicalMediaFor(analysis, intent.SourceIndex);
        VideoAnalysisArtifact artifact = analysis.Artifact;
        bool held = TryHeldSourceSec(document, insert, intent, out double heldSourceSec);
        if (held && track.Keyframes is { Count: > 0 })
        {
            VideoInsertRegionTrack heldTrack = track with
            {
                Keyframes = [ScreenInsertGeometry.QuadAt(track, heldSourceSec)]
            };
            artifact = artifact with
            {
                InsertRegions = [.. (artifact.InsertRegions ?? []).Select(t => ReferenceEquals(t, track) ? heldTrack : t)]
            };
            track = heldTrack;
        }

        int fpsNum = canonicalMedia.FpsNum > 0 ? canonicalMedia.FpsNum : 30;
        int fpsDen = canonicalMedia.FpsDen > 0 ? canonicalMedia.FpsDen : 1;
        ResolvedSpan span = new(
            track.StartSec, track.EndSec, track.StartSec, track.EndSec,
            (long)Math.Round(track.StartSec * fpsNum / (double)fpsDen),
            (long)Math.Round(track.EndSec * fpsNum / (double)fpsDen),
            track.SourceIndex);
        OutputTimeline timeline = OutputTimeline.Build([span], []);

        AssetRef contentRef = RequireContentAsset(insert, intent, context);
        if (context.Workspace is null)
        {
            throw new InsertIntentException(ResolverUnavailableCode, ResolverUnavailableMessage);
        }

        RunTimelineStepConfig config = ConfigFor(intent);
        ScreenInsertResolution resolution = await resolver.ResolveAsync(
            new ScreenInsertResolutionRequest(
                config,
                artifact,
                timeline,
                context.Workspace,
                canonicalMedia,
                context.ProjectId,
                context.ExecutionId,
                context.StepOrder,
                context.StepOutputHistory,
                PlannedInserts: null,
                PlanProblem: null,
                PlanOrigin: ScreenInsertPlanOrigin.Plan,
                SourcesNormalizedToCanvas: false),
            ct).ConfigureAwait(false);

        ResolvedScreenInsert? resolvedInsert = resolution.Inserts.FirstOrDefault();
        if (resolvedInsert is null)
            throw Failure(resolution.Node);

        InsertClip resolved = BuildClip(insert, intent, resolvedInsert, contentRef, canonicalMedia, held);
        return (resolved, Fingerprint(resolved, context.Assets));
    }

    private static bool TryHeldSourceSec(
        EditTimeline document, InsertClip insert, InsertIntent intent, out double heldSourceSec)
    {
        heldSourceSec = 0;
        if (CarryingClip(document, insert, intent) is not { Hold: true } clip)
            return false;

        double fps = document.Settings.Rate is { Den: > 0 } rate ? rate.Num / (double)rate.Den : 30;
        heldSourceSec = clip.SourceIn / (fps > 0 ? fps : 30);
        return true;
    }

    private static MediaClip? CarryingClip(EditTimeline document, InsertClip insert, InsertIntent intent)
    {
        if (MediaRefAsset(intent.MediaRef) is not { } asset) return null;

        List<MediaClip> covering = [];
        List<MediaClip> overlapping = [];
        foreach (Track track in document.Tracks)
        {
            if (track.Kind != TrackKind.Video) continue;
            foreach (Item item in track.Items ?? [])
            {
                if (item is not MediaClip { Enabled: true } clip || clip.AssetRef != asset) continue;
                if (clip.RecordIn <= insert.RecordIn && clip.RecordOut >= insert.RecordOut)
                    covering.Add(clip);
                else if (clip.RecordIn < insert.RecordOut && clip.RecordOut > insert.RecordIn)
                    overlapping.Add(clip);
            }
        }

        if (covering.Count > 0)
            return UnambiguousCarrier(covering);
        return overlapping.Count > 0 ? UnambiguousCarrier(overlapping) : null;
    }

    private static MediaClip UnambiguousCarrier(IReadOnlyList<MediaClip> candidates)
    {
        MediaClip first = candidates[0];
        foreach (MediaClip other in candidates.Skip(1))
        {
            if (other.Hold != first.Hold || (first.Hold && other.SourceIn != first.SourceIn))
                throw new InsertIntentException(CarrierAmbiguousCode, CarrierAmbiguousMessage);
        }

        return first;
    }

    private static AssetRef? MediaRefAsset(string mediaRef)
    {
        int colon = mediaRef.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || !Guid.TryParse(mediaRef[(colon + 1)..], out Guid id)) return null;
        return mediaRef[..colon] switch
        {
            InsertContentRef.ProjectFileKind => new AssetRef(AssetRefKind.ProjectFile, id, null),
            InsertContentRef.StepResultKind => new AssetRef(AssetRefKind.StepResult, null, id),
            _ => null
        };
    }

    private static VideoAnalysisMedia CanonicalMediaFor(InsertIntentAnalysis analysis, int? sourceIndex)
    {
        if (sourceIndex is not int index)
            return analysis.CanonicalMedia;

        VideoAnalysisSourceInfo? source = (analysis.Artifact.Sources ?? [])
            .FirstOrDefault(s => s.SourceIndex == index);
        if (source is null)
            throw new InsertIntentException(SourceMissingCode, SourceMissingMessage);
        return source.Media;
    }

    private static AssetRef RequireContentAsset(InsertClip insert, InsertIntent intent, InsertIntentRenderContext context)
    {
        if (intent.Content.Kind == InsertContentRef.StepKind)
            throw new InsertIntentException(StepContentUnavailableCode, StepContentUnavailableMessage);

        AssetRef? reference = TimelineAssetReferences.IntentContentRef(intent.Content);
        if (reference is null || !context.Assets.ContainsKey(reference))
            throw new InsertIntentException(ContentUnreadableCode, ContentUnreadableMessage);
        return reference;
    }

    private static InsertIntentException Failure(System.Text.Json.Nodes.JsonObject node)
    {
        if (node["unavailable"]?.GetValue<bool>() == true)
            return new InsertIntentException(ResolverUnavailableCode, ResolverUnavailableMessage);

        string? reason = (node["droppedInserts"] as System.Text.Json.Nodes.JsonArray)?
            .OfType<System.Text.Json.Nodes.JsonObject>()
            .Select(d => d["reason"]?.GetValue<string>())
            .FirstOrDefault(r => r is not null);

        return reason switch
        {
            "content_not_found" or "content_not_playable" or "content_not_in_project"
                or "content_not_video_or_image" or "asset_download_or_probe_failed" or "invalid_asset_storage_key" or "content_quarantined"
                => new InsertIntentException(ContentUnreadableCode, ContentUnreadableMessage),
            "unknown_region_id" or "no_tracking_keyframes" or "confidence_below_threshold"
                or "cut_away" or "window_consumed_by_transition_overlap" or "no_keyframes_survive_cut"
                => new InsertIntentException(RegionGoneCode, RegionGoneMessage),
            _ => new InsertIntentException(UnresolvedCode, RegionGoneMessage)
        };
    }

    private static RunTimelineStepConfig ConfigFor(InsertIntent intent)
    {
        InsertSurfaceMode surface = intent.Surface switch
        {
            "flat" => InsertSurfaceMode.Planar,
            "mesh" => InsertSurfaceMode.Mesh,
            _ => InsertSurfaceMode.Auto
        };

        return new RunTimelineStepConfig(
            1, new ExtractInputRef(ExtractInputSource.Previous), AnalysisStepOrder: 0)
        {
            EnableInserts = true,
            MaxInserts = 1,
            MinInsertConfidence = intent.MinConfidence,
            InsertOverscan = intent.Overscan,
            InsertSurface = surface,
            MinInsertCurvature = intent.MinCurvature,
            InsertMeshTolerancePx = intent.MeshTolerancePx,
            MaxInsertMeshCells = intent.MaxMeshCells,
            EnableInsertMatte = intent.Matte != "none",
            InsertReflections = intent.Reflections != "none",
            InsertFit = FitOf(intent.Fit),
            InsertContents =
            [
                new VideoInsertContentAssignment(
                    Guid.Empty, intent.SourceIndex, intent.RegionId, FitOrNull(intent.Fit), intent.Content)
            ]
        };
    }

    private static InsertContentFit FitOf(string? word) => word switch
    {
        "contain" => InsertContentFit.Contain,
        "cover" => InsertContentFit.Cover,
        "stretch" => InsertContentFit.Stretch,
        "auto" => InsertContentFit.Auto,
        _ => InsertContentFit.Auto
    };

    private static InsertContentFit? FitOrNull(string? word) => word is null ? null : FitOf(word);

    private static InsertClip BuildClip(
        InsertClip insert,
        InsertIntent intent,
        ResolvedScreenInsert resolved,
        AssetRef contentRef,
        VideoAnalysisMedia canonicalMedia,
        bool held)
    {
        List<Keyframe<QuadCorners>> keys = [.. resolved.Keyframes
            .OrderBy(k => k.FrameIndex)
            .Select(k => new Keyframe<QuadCorners>(insert.RecordIn + k.FrameIndex, Corners(k), InterpKind.Linear))
            .GroupBy(k => k.Frame)
            .Select(g => g.First())];

        Keyframed<QuadCorners> quad = held
            ? new Keyframed<QuadCorners>(keys[0].Value)
            : new Keyframed<QuadCorners>(keys[0].Value, keys);

        InsertSurface? surface = resolved.Mesh is { } mesh
            ? MeshSurface(mesh, canonicalMedia)
            : null;

        ChromaKeyer? matte = resolved.Matte is { } key
            ? new ChromaKeyer($"#{key.R:X2}{key.G:X2}{key.B:X2}", key.Similarity, key.Blend, 0, key.PlateDominance)
            : null;

        InsertReflections? reflections = resolved.TransferReflections
            ? new InsertReflections(1, 0)
            : null;

        InsertContentFitShape? contentFit = resolved.ContentFit is { } fit
            ? new InsertContentFitShape(fit.TargetWidth, fit.TargetHeight, FitWord(fit.Word), resolved.ContentOverscan)
            : resolved.ContentOverscan > 0
                ? new InsertContentFitShape(0, 0, "stretch", resolved.ContentOverscan)
                : null;

        return new InsertClip(
            insert.Id, insert.Name, insert.RecordIn, insert.RecordOut,
            contentRef, quad, insert.Enabled, insert.Provenance,
            matte, surface, reflections, Plates: null, ContentFit: contentFit, ContentDips: insert.ContentDips);
    }

    private static InsertSurface MeshSurface(InsertMeshPlan plan, VideoAnalysisMedia media)
    {
        int columns = plan.Cols + 1;
        int rows = plan.Rows + 1;
        double cw = Math.Max(2, media.Width);
        double ch = Math.Max(2, media.Height);
        List<QuadPoint>? first = null;
        List<InsertSurfaceFrame> frames = [];
        foreach (InsertMeshFrame frame in plan.Keyframes)
        {
            (double X, double Y)[][] grid = frame.ControlPoints;
            if (grid.Length != rows || grid.Any(row => row.Length != columns))
                throw new InsertIntentException(MeshUnviableCode, RegionGoneMessage);

            List<QuadPoint> points = [];
            foreach ((double X, double Y)[] row in grid)
            {
                foreach ((double x, double y) in row)
                    points.Add(new QuadPoint(Math.Clamp(x / cw, -1, 2), Math.Clamp(y / ch, -1, 2)));
            }

            first ??= points;
            frames.Add(new InsertSurfaceFrame(frame.FrameIndex, points));
        }

        if (first is null)
            throw new InsertIntentException(MeshUnviableCode, RegionGoneMessage);

        InsertSurface surface = new(
            "mesh", columns, rows, first,
            frames.Count > 1 ? frames : null);
        if (!InsertLayerBuilder.IsViableMesh(surface))
            throw new InsertIntentException(MeshUnviableCode, RegionGoneMessage);
        return surface;
    }

    private static QuadCorners Corners(InsertQuadFrame k) =>
        new(new QuadPoint(k.X0, k.Y0), new QuadPoint(k.X1, k.Y1), new QuadPoint(k.X3, k.Y3), new QuadPoint(k.X2, k.Y2));

    private static string FitWord(InsertContentFit fit) => fit switch
    {
        InsertContentFit.Contain => "contain",
        InsertContentFit.Cover => "cover",
        InsertContentFit.Stretch => "stretch",
        _ => "auto"
    };

    /// <summary>
    /// The content-addressed identity of the RESOLVED insert: every number the renderer will composite, plus the
    /// content file's own fingerprint. Same intent and same analysis resolve to the same string; any change to the
    /// resolution changes it, and the region hash with it.
    /// </summary>
    public static string Fingerprint(InsertClip resolved, IReadOnlyDictionary<AssetRef, LocalAsset> assets)
    {
        StringBuilder sb = new();
        if (resolved.AssetRef is { } assetRef && assets.TryGetValue(assetRef, out LocalAsset? asset))
            sb.Append(asset.Fingerprint);
        if (resolved.Quad is { } quad)
        {
            if (quad.Keys is not { Count: > 0 } && quad.Value is { } heldValue)
                sb.Append(CultureInfo.InvariantCulture, $"\nq:*:{N(heldValue.TopLeft.X)},{N(heldValue.TopLeft.Y)},{N(heldValue.TopRight.X)},{N(heldValue.TopRight.Y)},{N(heldValue.BottomRight.X)},{N(heldValue.BottomRight.Y)},{N(heldValue.BottomLeft.X)},{N(heldValue.BottomLeft.Y)}");
            foreach (Keyframe<QuadCorners> key in quad.Keys ?? [])
            {
                sb.Append(CultureInfo.InvariantCulture, $"\nq:{key.Frame}:{N(key.Value.TopLeft.X)},{N(key.Value.TopLeft.Y)},{N(key.Value.TopRight.X)},{N(key.Value.TopRight.Y)},{N(key.Value.BottomRight.X)},{N(key.Value.BottomRight.Y)},{N(key.Value.BottomLeft.X)},{N(key.Value.BottomLeft.Y)}");
            }
        }

        if (resolved.Surface is { } surface)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\ns:{surface.Columns}x{surface.Rows}");
            foreach (QuadPoint point in surface.Points ?? [])
                sb.Append(CultureInfo.InvariantCulture, $":{N(point.X)};{N(point.Y)}");
            foreach (InsertSurfaceFrame frame in surface.Frames ?? [])
                sb.Append(CultureInfo.InvariantCulture, $"\nsf:{frame.Frame}:{string.Join(';', frame.Points.Select(p => N(p.X) + "," + N(p.Y)))}");
        }

        if (resolved.Matte is { } matte)
            sb.Append(CultureInfo.InvariantCulture, $"\nm:{matte.Color}:{N(matte.Similarity)}:{N(matte.Blend)}:{matte.PlateDominance}");
        if (resolved.Reflections is { } reflections)
            sb.Append(CultureInfo.InvariantCulture, $"\nr:{N(reflections.Strength)}:{N(reflections.Blur)}");
        if (resolved.ContentFit is { } fit)
            sb.Append(CultureInfo.InvariantCulture, $"\nf:{fit.Mode}:{fit.TargetWidth}x{fit.TargetHeight}:{N(fit.Overscan)}");
        if (resolved.ContentDips is { } dips)
            sb.Append(CultureInfo.InvariantCulture, $"\nd:{dips}");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string N(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
