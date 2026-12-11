using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Briefs;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Services.Assistant.McpListings;

/// <summary>
/// The run-time half of the listing policy. A <c>runGate</c> tool (ExecuteWorkflow, StepChange, ...) is served at a listing
/// that excludes a generate-* category or <c>library-voice</c>, but each call is judged here against the workflow it would
/// run: a step that reaches an excluded category, or speech in a voice we hold no consent for, refuses the call.
/// Fail closed: anything that cannot be resolved statically is refused.
/// </summary>
public static class McpRunGate
{
    /// <summary>
    /// The generate-* category a step type reaches, or none. An explicit, exhaustive switch with no default arm: a new
    /// <see cref="StepType"/> fails the drift test (and warns at compile time) until someone decides its category.
    /// </summary>
    public static IReadOnlyList<string> CategoriesOf(StepType type) => type switch
    {
        StepType.Agent => [],
        StepType.Conditional => [],
        StepType.ForEach => [],
        StepType.ReviewLoop => [],
        StepType.Parallel => [],
        StepType.Extract => [],
        StepType.VideoAnalyze => [],
        StepType.VideoCompile => [],
        StepType.EditRoom => [],
        StepType.GraphicsRoom => [],
        StepType.ColorGradeRoom => [],
        StepType.VideoGenerate => [McpListingPolicy.GenerateVideo],
        StepType.Voiceover => [McpListingPolicy.GenerateAudio],
        StepType.ThumbnailGenerate => [], // picks a frame of the project's own video; calls no model
        StepType.Revise => [], // revises the project's own film code; media generation is its own steps
        StepType.DesignGraphic => [McpListingPolicy.GenerateImage],
        StepType.DailiesRoom => [],
        StepType.TimelineRender => [],
        StepType.DesignSystem => [],
        StepType.ExtractFrame => [],
        StepType.AudioGenerate => [McpListingPolicy.GenerateAudio],
        StepType.PinInsert => [],
        StepType.AudioCleanup => [McpListingPolicy.GenerateAudio], // hosted AI voice isolation: counted conservatively
        StepType.VideoEnhance => [McpListingPolicy.GenerateVideo], // hosted AI upscale/interpolation: counted conservatively
        StepType.ImageGenerate => [McpListingPolicy.GenerateImage],
        StepType.Team => [], // a team runs Agent seats (model turns only, like Agent); media generation is its own steps
        StepType.ResolveRunTimeline => [],
        StepType.TimelineChangeSet => [],
    };

    /// <summary>The tools with an explicit case in <see cref="CheckAsync"/>; a drift test compares it with the runGate entries.</summary>
    public static readonly IReadOnlySet<string> HandledTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "ExecuteWorkflow", "StepChange", "ReviseComposition", "CreateFromTemplate",
    };

    /// <summary>Recipe patches that add no generated media (addVoiceover is out; a patch not listed is refused).</summary>
    private static readonly HashSet<string> PatchesWithoutGeneration = new(StringComparer.Ordinal)
    {
        "addCaptions", "addMusic", "addSfx", "swapToRoom", "addColorGrade", "addGraphics", "addMediaOverlay",
    };

    /// <summary>True when the call at this listing must be judged here.</summary>
    public static bool Applies(string? listingId, string? toolName)
    {
        if (listingId is null || toolName is null || !McpListingPolicy.IsKnownListing(listingId))
            return false;
        return McpListingPolicy.RunNeedsGate(listingId, toolName);
    }

    /// <summary>Null to let the call through, otherwise the plain-words refusal the model reads.</summary>
    public static async Task<string?> CheckAsync(
        InferenceApiDbContext db,
        string listingId,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        Guid? pageProjectId,
        Guid? organizationId,
        DateTime utcNow,
        CancellationToken ct)
    {
        try
        {
            return await CheckCoreAsync(db, listingId, toolName, arguments ?? new Dictionary<string, JsonElement>(), pageProjectId, organizationId, utcNow, ct);
        }
        catch (Exception ex) when (ex is System.Runtime.CompilerServices.SwitchExpressionException or JsonException or InvalidOperationException or FormatException)
        {
            return "This connector cannot confirm that this run is allowed here, so it was not started.";
        }
    }

    private sealed record StepFacts(StepType Type, string? VoiceoverConfig, string? VideoGenerateConfig);

    /// <summary>One run whose steps and stored brief a call would (re)run.</summary>
    private sealed record RunSource(List<StepFacts> Steps, string? StoredBriefJson);

    private sealed record BriefVerdict(string? Refusal, Guid? ProjectVoice, bool NarrationOff, bool HasVoice);

    private const string CannotConfirm = "Cannot confirm this run is allowed at this listing.";

    private static async Task<string?> CheckCoreAsync(
        InferenceApiDbContext db, string listingId, string toolName,
        IReadOnlyDictionary<string, JsonElement> args, Guid? pageProjectId, Guid? organizationId, DateTime utcNow, CancellationToken ct)
    {
        IReadOnlySet<string> excluded = McpListingPolicy.ExcludedCategories(listingId);
        bool voicesOut = excluded.Contains(McpListingPolicy.LibraryVoice);
        bool likenessOut = excluded.Contains(McpListingPolicy.Likeness);

        // GenerateSubjectClip is static, not run-gated: Claude never serves it (generate-video, likeness). Its `speech` is a
        // project audio file the customer chose, not text-to-speech with a vendor voice, so it is no library-voice question.
        if (toolName == "GenerateSubjectClip")
            return null;

        Guid? projectId = pageProjectId;
        if (TryGuid(args, "projectId", out Guid argProject))
            projectId = argProject;
        List<RunSource> sources;
        bool judgesVoices = true;

        // One explicit case per run-gated tool; the default arm refuses. The set is exposed as HandledTools and a drift test
        // fails when a runGate tool in the classification has no case here.
        //
        // Every lookup is scoped to the caller's organization. A row that is not the caller's (or does not exist) lets the
        // call through to the tool, which answers "not found" itself: the gate never names step types for a foreign id.
        switch (toolName)
        {
            case "ExecuteWorkflow":
                {
                    if (!TryGuid(args, "workflowId", out Guid workflowId))
                        return Unresolvable;
                    WorkflowDefinition? workflow = await db.WorkflowDefinitions.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workflowId, ct);
                    if (workflow is null || !await InOrganizationAsync(db, workflow.ProjectId, organizationId, ct))
                        return null;
                    projectId = workflow.ProjectId;
                    // Known gap, accepted: the gate reads the workflow's live steps, and the engine snapshots them a moment later
                    // when the run starts. An edit between the two is outside the gate; the snapshot is what runs, and the
                    // listing's deny-by-default catalog still bounds which tools can reach this point.
                    sources = [new RunSource(await StepsOfAsync(db, workflowId, ct), null)];
                    break;
                }

            case "StepChange":
            case "ReviseComposition":
                {
                    // Both redo or replay part of a finished run, and a replay can re-run steps downstream of the target (a
                    // Voiceover after the film). A replay runs the SNAPSHOT of the source run's workflow and re-applies the source
                    // run's STORED brief (a stored libraryVoiceId overrides the step voice at run time). ReviseComposition replays
                    // the base version's creating run (workspace head or fromVersionId, walking back through revision runs), and a
                    // StepChange on the film follows the same lineage, so every run of the execution's composition lineage is
                    // judged: a superset of whichever one the replay picks.
                    if (!TryGuid(args, "executionId", out Guid executionId))
                        return Unresolvable;
                    var execution = await db.WorkflowExecutions.AsNoTracking()
                        .Where(e => e.Id == executionId).Select(e => new { e.ProjectId }).FirstOrDefaultAsync(ct);
                    if (execution is null || !await InOrganizationAsync(db, execution.ProjectId, organizationId, ct))
                        return null;
                    projectId = execution.ProjectId;
                    List<RunSource>? lineage = await LineageSourcesAsync(db, execution.ProjectId, executionId, ct);
                    if (lineage is null)
                        return CannotConfirm; // more runs than the gate will judge: fail closed
                    sources = lineage;

                    // StepChange carries earlier requests' stored overrides forward into the new payload: a voice key in any
                    // request on the chain would come along, so it is refused where library voices are out.
                    if (voicesOut && await CarriedOverridesHoldVoiceAsync(db, execution.ProjectId, executionId, ct))
                        return VoiceRefusal("an earlier change on this run carries a voice setting, or its history is too long to check");
                    break;
                }

            case "CreateFromTemplate":
                {
                    // Judge the steps the template would create, plus the patches that add steps. An unknown template or a
                    // patch we have not classified is refused rather than guessed. It runs nothing, so voices are judged when
                    // the workflow is run (ExecuteWorkflow), not here.
                    judgesVoices = false;
                    if (!args.TryGetValue("templateKey", out JsonElement keyElement) || keyElement.ValueKind != JsonValueKind.String)
                        return Unresolvable;
                    WorkflowTemplateDefinition? template = WorkflowTemplateCatalog.GetByKey(keyElement.GetString() ?? string.Empty);
                    if (template?.SupersededBy is { } successor)
                        template = WorkflowTemplateCatalog.GetByKey(successor);
                    if (template is null)
                        return Unresolvable;
                    if (args.TryGetValue("patches", out JsonElement patches) && patches.ValueKind != JsonValueKind.Null)
                    {
                        if (patches.ValueKind != JsonValueKind.Array
                            || patches.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String || !PatchesWithoutGeneration.Contains(p.GetString() ?? string.Empty)))
                            return "This connector cannot confirm that these recipe changes are allowed here, so the workflow was not created.";
                    }

                    sources = [new RunSource(template.Steps.Select(s => new StepFacts(s.StepType, s.VoiceoverConfigJson, s.VideoGenerateConfigJson)).ToList(), null)];
                    break;
                }

            default:
                return "This connector cannot confirm that this run is allowed here, so it was not started.";
        }

        // The brief argument, parsed by the tool's own parser (same case rules, same typed record), never by property name.
        (RunBrief? brief, string? briefError) = (null, null);
        if (args.TryGetValue("brief", out JsonElement briefElement))
            (brief, briefError) = RunBriefValidator.ParseJson(briefElement);
        if (briefError is not null)
            return "This connector cannot read the brief, so the run was not started.";

        BriefVerdict argVerdict = judgesVoices
            ? await JudgeBriefAsync(db, brief?.Voice, brief?.Avatar, likenessOut, voicesOut, projectId, utcNow, ct)
            : new BriefVerdict(null, null, false, false);
        if (argVerdict.Refusal is not null)
            return argVerdict.Refusal;

        // A voice-named argument at any level (top level or inside overrides / changes) names a vendor voice.
        if (judgesVoices && voicesOut && args.Where(kv => kv.Key != "brief").Any(kv => NameMentionsVoice(kv.Key) || HasVoiceKey(kv.Value)))
            return VoiceRefusal("an argument names a voice directly, not a consented project voice");

        foreach (RunSource source in sources)
        {
            foreach (StepFacts step in source.Steps)
            {
                foreach (string category in CategoriesOf(step.Type))
                {
                    if (excluded.Contains(category))
                        return $"This connector does not allow runs that reach {Plain(category)}, and this run has a {step.Type} step. Run it from the ReelBolt app instead.";
                }

                if (likenessOut && step.Type == StepType.VideoGenerate && ShowsAvatar(step.VideoGenerateConfig))
                    return "This connector does not allow runs that use a person's likeness, and this run has a video step with an avatar. Run it from the ReelBolt app instead.";
            }

            if (!judgesVoices || (!voicesOut && !likenessOut))
                continue;

            // The run's stored brief is re-applied by a replay, exactly like a brief argument.
            BriefVerdict stored = new(null, null, false, false);
            if (!string.IsNullOrWhiteSpace(source.StoredBriefJson))
            {
                StoredRunBrief? storedBrief = RunBriefJson.TryParse(source.StoredBriefJson);
                if (storedBrief is null)
                    return "This connector cannot read this run's stored brief, so the run was not started.";
                stored = await JudgeBriefAsync(db, storedBrief.Voice, storedBrief.Avatar, likenessOut, voicesOut, projectId, utcNow, ct);
                if (stored.Refusal is not null)
                    return stored.Refusal;
            }

            if (!voicesOut)
                continue;

            BriefVerdict effective = argVerdict.HasVoice ? argVerdict : stored;
            if (effective.NarrationOff)
                continue; // mode none: the run has no narration

            foreach (StepFacts step in source.Steps)
            {
                if (step.Type != StepType.Voiceover)
                    continue;
                VoiceoverStepConfig? config = string.IsNullOrWhiteSpace(step.VoiceoverConfig) ? null : VoiceoverStepConfig.Parse(step.VoiceoverConfig);
                if (config is null)
                    return VoiceRefusal("a narration step has no readable voice settings");
                if (config.VoiceFromAvatar)
                    return VoiceRefusal("a narration step takes its voice from an avatar, which cannot be checked here");
                if (config.VoiceCasting != VoiceCastingMode.Off)
                    return VoiceRefusal("a narration step picks voices automatically");
                if (config.Source?.Lines?.Any(l => !string.IsNullOrWhiteSpace(l.VoiceId)) == true)
                    return VoiceRefusal("a narration line names a vendor voice");

                Guid? projectVoiceId = effective.ProjectVoice ?? config.ProjectVoiceId;
                if (projectVoiceId is null)
                    return VoiceRefusal("a narration step has no project voice, so it would use the provider's default library voice");
                ProjectVoice? pv = await db.ProjectVoices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == projectVoiceId && x.ProjectId == projectId, ct);
                if (pv is null || pv.Source == ProjectVoiceSource.Library || !pv.IsSelectable(utcNow))
                    return VoiceRefusal("its voice is a library voice or has no live consent");
                if (!string.IsNullOrWhiteSpace(config.DefaultVoiceId)
                    && !string.Equals(config.DefaultVoiceId, pv.RemoteVoiceId, StringComparison.Ordinal))
                    return VoiceRefusal("a narration step also names a different vendor voice");
            }
        }

        return null;
    }

    private static async Task<BriefVerdict> JudgeBriefAsync(
        InferenceApiDbContext db, RunBriefVoice? voice, RunBriefAvatar? avatar, bool likenessOut, bool voicesOut,
        Guid? projectId, DateTime utcNow, CancellationToken ct)
    {
        if (likenessOut && avatar?.AvatarId is not null)
            return new BriefVerdict("This connector does not allow runs that use a person's likeness, and the brief names an avatar.", null, false, false);
        if (!voicesOut || voice is null)
            return new BriefVerdict(null, null, false, false);
        if (voice.LibraryVoiceId is not null)
            return new BriefVerdict(VoiceRefusal("the brief names a public library voice"), null, false, true);
        if (voice.Mode == RunBriefVoiceMode.None)
            return new BriefVerdict(null, null, true, true);
        if (voice.ProjectVoiceId is null)
        {
            return voice.Mode == RunBriefVoiceMode.Narrated
                ? new BriefVerdict(VoiceRefusal("the brief asks for narration without naming a consented project voice"), null, false, true)
                : new BriefVerdict(null, null, false, false);
        }

        Guid? ok = await ConsentedVoiceAsync(db, voice.ProjectVoiceId.Value, projectId, utcNow, ct);
        return ok is null
            ? new BriefVerdict(VoiceRefusal("the brief names a voice that is not a consented project voice"), null, false, true)
            : new BriefVerdict(null, ok, false, true);
    }

    private static async Task<bool> InOrganizationAsync(InferenceApiDbContext db, Guid projectId, Guid? organizationId, CancellationToken ct) =>
        organizationId is { } org && await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId && p.OrganizationId == org, ct);

    private const int MaxLineageRuns = 64;

    /// <summary>The runs of the execution's composition lineage: the run itself, the workspace origin, every version's run and every revision run with its source.</summary>
    private static async Task<List<RunSource>?> LineageSourcesAsync(InferenceApiDbContext db, Guid projectId, Guid executionId, CancellationToken ct)
    {
        HashSet<Guid> ids = [executionId];
        CompositionRevision? revision = await db.CompositionRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.ExecutionId == executionId && r.ProjectId == projectId, ct);
        Guid? workspaceId = revision?.WorkspaceId
            ?? await db.CompositionWorkspaces.AsNoTracking()
                .Where(w => w.OriginExecutionId == executionId && w.ProjectId == projectId).Select(w => (Guid?)w.Id).FirstOrDefaultAsync(ct)
            ?? await db.CompositionWorkspaceVersions.AsNoTracking()
                .Where(v => v.CreatedByExecutionId == executionId && v.ProjectId == projectId).Select(v => (Guid?)v.WorkspaceId).FirstOrDefaultAsync(ct);
        if (revision is not null)
            ids.Add(revision.SourceExecutionId);
        if (workspaceId is { } ws)
        {
            Guid? origin = await db.CompositionWorkspaces.AsNoTracking()
                .Where(w => w.Id == ws && w.ProjectId == projectId).Select(w => (Guid?)w.OriginExecutionId).FirstOrDefaultAsync(ct);
            if (origin is { } o)
                ids.Add(o);
            // Distinct, non-null ids in SQL BEFORE the row budget, so duplicates and nulls cannot fill it and push real
            // lineage rows past the cut. A query that still returns more than the cap means the lineage is too big to judge.
            List<Guid> versionRuns = await db.CompositionWorkspaceVersions.AsNoTracking()
                .Where(v => v.WorkspaceId == ws && v.ProjectId == projectId && v.CreatedByExecutionId != null)
                .Select(v => v.CreatedByExecutionId!.Value).Distinct().Take(MaxLineageRuns + 1).ToListAsync(ct);
            List<Guid> revisionRuns = await db.CompositionRevisions.AsNoTracking()
                .Where(r => r.WorkspaceId == ws && r.ProjectId == projectId)
                .Select(r => r.ExecutionId).Distinct().Take(MaxLineageRuns + 1).ToListAsync(ct);
            List<Guid> revisionSources = await db.CompositionRevisions.AsNoTracking()
                .Where(r => r.WorkspaceId == ws && r.ProjectId == projectId)
                .Select(r => r.SourceExecutionId).Distinct().Take(MaxLineageRuns + 1).ToListAsync(ct);
            if (versionRuns.Count > MaxLineageRuns || revisionRuns.Count > MaxLineageRuns || revisionSources.Count > MaxLineageRuns)
                return null;
            ids.UnionWith(versionRuns);
            ids.UnionWith(revisionRuns);
            ids.UnionWith(revisionSources);
        }

        if (ids.Count > MaxLineageRuns)
            return null;
        Guid[] bounded = ids.ToArray();
        var runs = await db.WorkflowExecutions.AsNoTracking()
            .Where(e => bounded.Contains(e.Id) && e.ProjectId == projectId)
            .Select(e => new { Definition = e.SnapshotDefinitionId ?? e.WorkflowDefinitionId, e.RunBriefJson })
            .ToListAsync(ct);
        if (runs.Count != bounded.Length)
            return null; // a run of the lineage is missing: cannot confirm, fail closed
        List<RunSource> sources = [];
        foreach (var run in runs)
            sources.Add(new RunSource(await StepsOfAsync(db, run.Definition, ct), run.RunBriefJson));
        return sources;
    }

    private static async Task<bool> CarriedOverridesHoldVoiceAsync(InferenceApiDbContext db, Guid projectId, Guid executionId, CancellationToken ct)
    {
        HashSet<Guid> seen = [];
        Queue<Guid> queue = new([executionId]);
        while (queue.Count > 0)
        {
            if (seen.Count >= MaxLineageRuns)
                return true; // work left over the cap: cannot confirm, fail closed
            Guid current = queue.Dequeue();
            if (!seen.Add(current))
                continue;
            var rows = await db.StepChangeRequests.AsNoTracking()
                .Where(r => r.ProjectId == projectId && r.ExecutionId == current)
                .Select(r => new { r.OverridesJson, r.SourceExecutionId }).ToListAsync(ct);
            foreach (var row in rows)
            {
                if (!string.IsNullOrWhiteSpace(row.OverridesJson))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(row.OverridesJson);
                        if (HasVoiceKey(doc.RootElement))
                            return true;
                    }
                    catch (JsonException)
                    {
                        return true; // unreadable stored overrides: fail closed
                    }
                }

                queue.Enqueue(row.SourceExecutionId);
            }
        }

        return false;
    }

    private static bool ShowsAvatar(string? videoGenerateConfigJson)
    {
        if (string.IsNullOrWhiteSpace(videoGenerateConfigJson))
            return false;
        try
        {
            VideoGenerateStepConfig? config = JsonSerializer.Deserialize<VideoGenerateStepConfig>(videoGenerateConfigJson, VideoGenerateStepConfig.JsonOptions);
            return config is null || config.HasAvatar; // unreadable: assume it does
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private const string Unresolvable = "This connector cannot tell which workflow this run would start, so it was not started.";

    private static string VoiceRefusal(string why) =>
        $"This connector only speaks in voices we hold consent for ({why}). Use a cloned voice with recorded consent, or run it from the ReelBolt app.";

    private static string Plain(string category) => category switch
    {
        McpListingPolicy.GenerateVideo => "AI video generation",
        McpListingPolicy.GenerateAudio => "AI speech, music or sound generation",
        McpListingPolicy.GenerateImage => "AI picture generation",
        _ => category,
    };

    private static async Task<List<StepFacts>> StepsOfAsync(InferenceApiDbContext db, Guid definitionId, CancellationToken ct)
    {
        var rows = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == definitionId)
            .Select(s => new { s.StepType, s.VoiceoverConfigJson, s.VideoGenerateConfigJson })
            .ToListAsync(ct);
        return rows.Select(r => new StepFacts(r.StepType, r.VoiceoverConfigJson, r.VideoGenerateConfigJson)).ToList();
    }

    private static async Task<Guid?> ConsentedVoiceAsync(InferenceApiDbContext db, Guid voiceId, Guid? projectId, DateTime utcNow, CancellationToken ct)
    {
        if (projectId is null)
            return null;
        ProjectVoice? pv = await db.ProjectVoices.AsNoTracking().FirstOrDefaultAsync(v => v.Id == voiceId && v.ProjectId == projectId, ct);
        return pv is not null && pv.Source != ProjectVoiceSource.Library && pv.IsSelectable(utcNow) ? voiceId : null;
    }

    private static bool TryGuid(IReadOnlyDictionary<string, JsonElement> args, string name, out Guid value)
    {
        value = Guid.Empty;
        return args.TryGetValue(name, out JsonElement e) && e.ValueKind == JsonValueKind.String && Guid.TryParse(e.GetString(), out value);
    }

    /// <summary>
    /// The member names that select a voice: a vendor voice id, a project voice, a library voice, the provider default, or
    /// the voice taken from an avatar. Exact names only (case-insensitive): <c>voiceover</c> is a script text override and
    /// is not a voice choice.
    /// </summary>
    private static readonly HashSet<string> VoiceSelectingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "voiceId", "projectVoiceId", "defaultVoiceId", "libraryVoiceId", "voiceFromAvatar",
    };

    private static bool NameMentionsVoice(string name) => VoiceSelectingKeys.Contains(name);

    /// <summary>True when any object member name, at any depth, mentions a voice (voiceId, projectVoiceId, defaultVoiceId, ...).</summary>
    private static bool HasVoiceKey(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
            return e.EnumerateObject().Any(p => NameMentionsVoice(p.Name) || HasVoiceKey(p.Value));
        return e.ValueKind == JsonValueKind.Array && e.EnumerateArray().Any(HasVoiceKey);
    }
}
