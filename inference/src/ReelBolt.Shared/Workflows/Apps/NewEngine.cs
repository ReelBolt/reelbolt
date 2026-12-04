using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>A run that cannot take its snapshot under the switch as it is: it ends Failed before its first step with this code and a plain sentence.</summary>
public sealed class NewEngineNotSupportedException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// The new engine switch: one setting, <c>Engine:TimelineRender:Enabled</c> (env <c>ENGINE_TIMELINE_RENDER_ENABLED</c>, default false).
/// Off, a run is exactly what it was. On, a run starting now has its film made by <see cref="StepType.TimelineRender"/> of the run
/// timeline instead of the compile's own render, under the same recipe key, name, gallery entry and page. A recipe whose film the new
/// engine cannot make yet is refused at run start (<see cref="RefusalCode"/>), never run on the old one in silence.
/// The run's engine is a fact of its snapshot (<see cref="RunsOnNewEngine"/>), so Retry, Resume and change requests never read the setting.
/// The API's run-start refusal and the engine's snapshot both go through <see cref="Assess"/> and <see cref="Apply"/>, so they cannot disagree.
/// </summary>
public static class NewEngine
{
    /// <summary>The configuration key of the switch.</summary>
    public const string EnabledKey = "Engine:TimelineRender:Enabled";

    /// <summary>The code of the refusal at run start.</summary>
    public const string RefusalCode = "RENDER_NOT_SUPPORTED_YET";

    /// <summary>The recipes whose whole film the new engine makes, and the internal steps each one runs on.</summary>
    private static readonly IReadOnlyDictionary<string, string> Covered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [WorkflowTemplateCatalog.SoundEffectsTemplateKey] = TimelineRenderEditions.SoundEffectsKey,
        [WorkflowTemplateCatalog.SubtitlesTemplateKey] = TimelineRenderEditions.SubtitlesKey,
        ["lean-context-promo"] = TimelineRenderEditions.PromoKey,
        [WorkflowTemplateCatalog.StarterTemplateKey] = TimelineRenderEditions.QuickWinPromoKey,
        [WorkflowTemplateCatalog.QuickWinPromoDsTemplateKey] = TimelineRenderEditions.QuickWinPromoDsKey,
        ["quick-win-promo-plates"] = TimelineRenderEditions.QuickWinPromoPlatesKey,
        [WorkflowTemplateCatalog.QuickWinPromoPlatesDsTemplateKey] = TimelineRenderEditions.QuickWinPromoPlatesDsKey,
        [VideoAppTemplates.LanguagesKey] = VideoAppTemplates.LanguagesTimelineKey,
        [VideoAppTemplates.EditMyVideoKey] = VideoAppTemplates.EditMyVideoTimelineKey,
        [VideoAppTemplates.EffectsOnAClipKey] = VideoAppTemplates.EffectsOnAClipTimelineKey,
    };

    /// <summary>The step types that make a film outside the run timeline; a recipe with one that is not covered is refused.</summary>
    private static readonly StepType[] FilmSteps =
        [StepType.VideoCompile, StepType.EditRoom, StepType.GraphicsRoom, StepType.ColorGradeRoom, StepType.DailiesRoom];

    /// <summary>The room steps that decide an edit instead of making a film of their own: on the new engine they stay decision sources beside a compile.</summary>
    private static readonly StepType[] RoomSteps =
        [StepType.EditRoom, StepType.GraphicsRoom, StepType.ColorGradeRoom, StepType.DailiesRoom];

    /// <summary>
    /// The step kinds that make media for another step rather than the film. Alone in a recipe their output IS the run's result and nothing is
    /// rewritten, so they run as today. Next to a film the new engine would render from the sources and drop their output, so that shape is refused.
    /// </summary>
    private static readonly StepType[] MediaFeedSteps = [StepType.VideoEnhance, StepType.AudioCleanup];

    /// <summary>
    /// What the new engine does with one recipe: <see cref="EditionKey"/> set means rewrite, unset and supported means nothing to rewrite.
    /// <see cref="Custom"/> is set when the recipe has no matching edition and <see cref="Apply"/> builds one render from each compile's own
    /// config; such an assessment carries <see cref="TimelineRenderEditions.CustomFilmKey"/> so a caller that already treats a non-null
    /// edition key as "convertible" keeps working.
    /// </summary>
    public sealed record Assessment(
        bool Supported, string? EditionKey, StepType? UncoveredStep, bool Custom = false, bool UnreadableConfig = false, string? Reason = null);

    /// <summary>The renderer value a converted run records (the new engine's run timeline).</summary>
    public const string RunTimelineRenderer = "run_timeline";

    /// <summary>The renderer value a run records when it runs on the previous renderer (the compile's own render).</summary>
    public const string PreviousRenderer = "video_compile";

    /// <summary>The stable codes that name why a run starts on the previous renderer (recorded on the run, read by support).</summary>
    public static class PreviousRendererReasons
    {
        public const string BranchShape = "branch_shape";
        public const string PromoMissingAgents = "promo_missing_agents";
        public const string RoomWithoutCompile = "room_without_compile";
        public const string MediaBesideFilm = "media_beside_film";
        public const string Uncovered = "uncovered";
    }

    /// <summary>
    /// The reason code of an assessment that starts on the previous renderer, or null when it does not. The code is decided where the
    /// decline is decided; a decline that names none is <see cref="PreviousRendererReasons.Uncovered"/>.
    /// </summary>
    public static string? PreviousRendererReason(Assessment assessment) =>
        FallsBackToPreviousRenderer(assessment) ? assessment.Reason ?? PreviousRendererReasons.Uncovered : null;

    /// <summary>Whether the switch is on; unset or unreadable is off.</summary>
    public static bool IsEnabled(IConfiguration configuration) =>
        bool.TryParse(configuration[EnabledKey], out bool on) && on;

    /// <summary>The recipe keys the new engine covers (for tests and docs).</summary>
    public static IReadOnlyCollection<string> CoveredKeys => [.. Covered.Keys];

    /// <summary>Whether <paramref name="type"/> makes a film outside the run timeline (see <see cref="FilmSteps"/>).</summary>
    public static bool IsFilmStep(StepType type) => FilmSteps.Contains(type);

    /// <summary>
    /// Can the new engine make this recipe's film, and from which internal steps. Judged on the ACTUAL steps: a covered recipe key counts only
    /// while its film-producing steps are exactly the template's (an edited recipe is judged as the recipe it now is), and a TimelineRender step
    /// never makes a recipe supported by being there. Pure: the same inputs always answer the same.
    /// </summary>
    public static Assessment Assess(string? templateKey, IEnumerable<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType>? agentTypes = null)
    {
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        List<StepType> film = [.. ordered.Select(s => s.StepType).Where(FilmSteps.Contains)];
        if (templateKey is not null && Covered.TryGetValue(templateKey, out string? edition)
            && WorkflowTemplateCatalog.GetByKey(templateKey) is { } template)
        {
            List<StepType> expected = [.. template.Steps.Select(s => s.StepType).Where(FilmSteps.Contains)];
            if (film.SequenceEqual(expected))
            {
                StepType? mediaFeed = ordered.Select(s => (StepType?)s.StepType).FirstOrDefault(t => MediaFeedSteps.Contains(t!.Value));
                // A recipe whose branches each end in a film gets a render after each compile: that only works when no two compiles can both
                // run on one path and no branch jumps over a compile's render. Anything else is refused by name, never run without a render.
                bool perCompile = RendersFollowCompiles(WorkflowTemplateCatalog.GetEditionByKey(edition));
                if (perCompile && HasUnsupportedBranchShape(steps))
                    return new Assessment(false, null, StepType.VideoCompile, Reason: PreviousRendererReasons.BranchShape);
                // A covered promo needs its scriptwriter and author: its plan on the run timeline is written from them. Judged when the agents
                // are known (the engine's snapshot and the API's start check); a recipe that lost one is refused by name, never run without its plan.
                if (agentTypes is not null && NeedsPromoAgents(template)
                    && !HasAgents(steps, agentTypes, AgentType.ScriptwriterAgent, AgentType.AuthorAgent))
                    return new Assessment(false, null, StepType.Agent, Reason: PreviousRendererReasons.PromoMissingAgents);
                if (film.Count == 0)
                    return mediaFeed is null ? new Assessment(true, edition, null) : new Assessment(true, null, null);
                return mediaFeed is null ? new Assessment(true, edition, null) : new Assessment(false, null, mediaFeed, Reason: PreviousRendererReasons.MediaBesideFilm);
            }
        }

        return AssessCustom(ordered, film, templateKey, agentTypes);
    }

    /// <summary>
    /// Any recipe whose film steps are compiles (and optionally rooms) converts through <see cref="Apply"/>'s per-compile render, whatever its
    /// template key. Two shapes decline by name: a branch shape one render per compile cannot serve, and a promo whose scriptwriter or author
    /// is gone (when the agents are known). A compile is required: rooms alone decide an edit and make no film.
    /// </summary>
    private static Assessment AssessCustom(
        List<WorkflowStep> ordered, List<StepType> film, string? templateKey, IReadOnlyDictionary<Guid, AgentType>? agentTypes)
    {
        if (film.Count == 0)
            return new Assessment(true, null, null);
        StepType? feed = ordered.Select(s => (StepType?)s.StepType).FirstOrDefault(t => MediaFeedSteps.Contains(t!.Value));
        if (feed is not null)
            return new Assessment(false, null, feed, Reason: PreviousRendererReasons.MediaBesideFilm);
        if (!film.Contains(StepType.VideoCompile))
            return new Assessment(false, null, film[0], Reason: PreviousRendererReasons.RoomWithoutCompile);
        foreach (WorkflowStep compile in ordered.Where(s => s.StepType == StepType.VideoCompile))
        {
            if (!ReelBolt.Shared.Editing.VideoCompileParityInventory.TryMembersSet(compile.VideoCompileConfigJson, out _))
                return new Assessment(false, null, StepType.VideoCompile, UnreadableConfig: true);
        }
        if (HasUnsupportedBranchShape(ordered))
            return new Assessment(false, null, StepType.VideoCompile, Reason: PreviousRendererReasons.BranchShape);
        if (agentTypes is not null && templateKey is not null && WorkflowTemplateCatalog.GetByKey(templateKey) is { } template
            && NeedsPromoAgents(template) && !HasAgents(ordered, agentTypes, AgentType.ScriptwriterAgent, AgentType.AuthorAgent))
            return new Assessment(false, null, StepType.Agent, Reason: PreviousRendererReasons.PromoMissingAgents);

        return new Assessment(true, TimelineRenderEditions.CustomFilmKey, null, Custom: true);
    }

    /// <summary>
    /// Whether an unsupported recipe starts on the previous renderer instead of being refused, with its reason recorded: every residual shape
    /// does (a branch one render per compile cannot serve, a promo missing its scriptwriter or author, rooms with no compile), except a media
    /// step beside a film, whose output the new engine would drop (a correctness refusal, not a shape the run can fall back from).
    /// </summary>
    public static bool FallsBackToPreviousRenderer(Assessment assessment) =>
        !assessment.Supported && !assessment.UnreadableConfig
        && assessment.UncoveredStep is not (StepType.VideoEnhance or StepType.AudioCleanup);

    private static bool NeedsPromoAgents(WorkflowTemplateDefinition template) =>
        template.Steps.Any(s => s.AgentType == AgentType.ScriptwriterAgent) && template.Steps.Any(s => s.AgentType == AgentType.AuthorAgent);

    private static bool HasAgents(IEnumerable<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType> agentTypes, params AgentType[] needed)
    {
        HashSet<AgentType> present = [.. steps.Where(s => s.StepType == StepType.Agent && agentTypes.ContainsKey(s.AgentDefinitionId)).Select(s => agentTypes[s.AgentDefinitionId])];
        return needed.All(present.Contains);
    }

    /// <summary>The switch as the host read it once at startup (<see cref="Configure"/>), for the save checks that have no configuration of their own. Nothing else changes it.</summary>
    public static bool SwitchOn { get; private set; }

    /// <summary>Records the switch from <paramref name="configuration"/> for the save checks. Called once by each host at startup.</summary>
    public static void Configure(IConfiguration configuration) => SwitchOn = IsEnabled(configuration);

    /// <summary>
    /// Whether these steps are the new engine's own: a render of the run timeline or a compile that only plans. Such steps may not be saved
    /// or started while the switch is off, so the switch cannot be bypassed by a stored recipe.
    /// </summary>
    public static bool UsesNewEngineSteps(IEnumerable<WorkflowStep> steps) =>
        steps.Any(s => UsesNewEngineConfig(s.StepType, s.TimelineRenderConfigJson, s.VideoCompileConfigJson));

    /// <summary>The same check on the two config columns of one step (the save paths).</summary>
    public static bool UsesNewEngineConfig(StepType stepType, string? timelineRenderConfigJson, string? videoCompileConfigJson) =>
        (stepType == StepType.ResolveRunTimeline && !string.IsNullOrWhiteSpace(videoCompileConfigJson))
        || (stepType == StepType.TimelineRender && HasTrue(timelineRenderConfigJson, "useRunTimeline"))
        || (stepType == StepType.VideoCompile && HasTrue(videoCompileConfigJson, "shadowOnly"));

    /// <summary>
    /// Whether these steps already hold the new engine's film: any render of the run timeline (<c>useRunTimeline</c>), wherever it sits among
    /// the steps. A video edit step that only plans (<c>shadowOnly</c>) with no such render is NOT converted: <see cref="Apply"/> adds the render.
    /// </summary>
    public static bool IsConverted(IEnumerable<WorkflowStep> steps) =>
        steps.Any(s => s.StepType == StepType.TimelineRender && HasTrue(s.TimelineRenderConfigJson, "useRunTimeline"));

    /// <summary>The refusal of a save or start while the switch is off.</summary>
    public const string OffCode = "RENDER_SETTING_UNAVAILABLE";

    /// <summary>The save error's text.</summary>
    public const string OffMessage = OffCode + ": this setting is not available.";

    private static bool HasTrue(string? json, string member)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            return JsonNode.Parse(json) is JsonObject o
                && o.Any(p => string.Equals(p.Key, member, StringComparison.OrdinalIgnoreCase) && p.Value is JsonValue v && v.TryGetValue(out bool b) && b);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>A refusal at run start: its code and text.</summary>
    public sealed record StartRefusal(string Code, string Message);

    /// <summary>
    /// The refusal of a run start (Execute, Retry, Resume, the assistant and MCP starts), or null. <paramref name="hasSnapshot"/> is whether
    /// the run has an engine-taken snapshot: such a run is judged by that snapshot alone, never by the switch. A run with no snapshot yet has
    /// never run: it takes the switch's value at its first snapshot, so this and the engine's snapshot use the same rules. On: a recipe
    /// the new engine cannot make is refused (<see cref="RefusalCode"/>). Off: a stored recipe holding the new engine's own steps is refused
    /// (<see cref="OffCode"/>).
    /// </summary>
    public static StartRefusal? CheckStart(bool enabled, bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps) =>
        CheckStart(enabled, hasSnapshot, templateKey, steps, (IReadOnlyDictionary<Guid, AgentType>?)null);

    /// <summary>
    /// <see cref="CheckStart(bool, bool, string?, IReadOnlyList{WorkflowStep})"/> with the agent type of each step's agent (by agent definition id), which
    /// <see cref="Assess"/> needs to refuse a covered promo that lost its scriptwriter or author. Every start surface and the snapshot pass them.
    /// </summary>
    public static StartRefusal? CheckStart(bool enabled, bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType>? agentTypes)
    {
        if (hasSnapshot)
            return null;
        if (!enabled)
            return UsesNewEngineSteps(steps) ? new StartRefusal(OffCode, "This recipe uses a setting that is not available.") : null;
        Assessment assessment = Assess(templateKey, steps, agentTypes);
        if (assessment.Supported)
            return null;
        return assessment.UnreadableConfig
            ? new StartRefusal(OffCode, UnreadableMessage)
            : new StartRefusal(RefusalCode, RefusalMessage(assessment.UncoveredStep!.Value));
    }

    /// <summary>
    /// The start check with the compile settings judged too: <see cref="CheckStart(bool, bool, string?, IReadOnlyList{WorkflowStep})"/>, then every
    /// compile step's config as the compile will read it (<paramref name="steps"/> are already bound to the run's app input values, and
    /// <paramref name="context"/> adds what the run's style and brief set). With the switch on, a setting the run timeline does not carry
    /// yet (an open member of the parity inventory) that is set away from its default is refused with <see cref="OffCode"/>, and a config that
    /// cannot be read is refused the same way: nothing unread counts as unset.
    /// </summary>
    public static StartRefusal? CheckStart(bool enabled, bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps, RunSettingContext? context) =>
        CheckStart(enabled, hasSnapshot, templateKey, steps, context, null);

    /// <summary>The start check with the compile settings judged and the agent types known (see the overload without them).</summary>
    public static StartRefusal? CheckStart(
        bool enabled, bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps, RunSettingContext? context, IReadOnlyDictionary<Guid, AgentType>? agentTypes)
    {
        if (CheckStart(enabled, hasSnapshot, templateKey, steps, agentTypes) is { } refusal)
            return refusal;
        if (hasSnapshot || !enabled)
            return null;
        UnavailableSet open = UnavailableSettingsBySource(steps, context, out bool unreadable);
        if (!open.IsEmpty)
            return new StartRefusal(OffCode, UnavailableMessage(open));
        if (unreadable)
            return new StartRefusal(OffCode, UnreadableMessage);
        return null;
    }

    /// <summary>
    /// A copy of <paramref name="steps"/> with the run's app input values bound in (the binder the snapshot uses, with the same model resolver and avatar
    /// flag). A value that no longer binds leaves the steps as they were: the snapshot gives the stale-input answer.
    /// </summary>
    public static IReadOnlyList<WorkflowStep> BoundCopy(
        IReadOnlyList<WorkflowStep> steps, AppManifest? manifest, ReelBolt.Shared.Briefs.StoredRunBrief? brief,
        AppModelResolver? resolveModel = null)
    {
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? values = brief?.Inputs;
        if (values is not null && values.ContainsKey(MediaEgressPermission.InputId) && !MediaEgressPermission.IsGrantor(brief!.AllowMediaEgressBy))
            values = values.Where(p => p.Key != MediaEgressPermission.InputId).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder).Select(s => ReelBolt.Shared.Workflows.Replay.WorkflowStepCloner.Clone(s, s.WorkflowDefinitionId))];
        IReadOnlyList<AppBindingStep> bindingSteps = [.. ordered.Select(AppBindingStep.From)];
        if (values is not { Count: > 0 } || (!AppInputUsage.Uses(manifest, bindingSteps) && !MediaEgressPermission.IsRequested(values)))
            return ordered;

        AppInputBindResult bound = AppInputBinder.Bind(
            manifest ?? new AppManifest(), bindingSteps, values, resolveModel: resolveModel, briefAvatar: brief?.Avatar?.AvatarId is not null);
        if (bound.IsValid)
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                if (bound.Steps[i].Changed)
                    AppBindingStep.SetConfigJson(ordered[i], bound.Steps[i].Step.ConfigJson);
            }
        }

        return ordered;
    }

    /// <summary>
    /// The step orders a run can reach with its chosen app input values (only the stored inputs; the manifest's defaults are not filled in), or null when they cannot be read:
    /// the start check then judges every compile of the recipe.
    /// </summary>
    public static IReadOnlySet<int>? ReachableStepOrders(AppManifest? manifest, IReadOnlyList<WorkflowStep> steps, ReelBolt.Shared.Briefs.StoredRunBrief? brief)
    {
        if (manifest is null)
            return null;
        IReadOnlyList<AppBindingStep> bindingSteps = [.. steps.OrderBy(s => s.StepOrder).Select(AppBindingStep.From)];
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? stored = brief?.Inputs;
        if (stored is not { Count: > 0 })
            return StaticBranchResolver.StrictReachableStepOrders(bindingSteps, null);
        AppInputCheckResult check = AppInputValueChecker.Check(manifest, bindingSteps, stored);
        if (check.Problems.Count != 0)
            return null;
        Dictionary<string, System.Text.Json.JsonElement> asStored = check.Values.Where(v => stored.ContainsKey(v.Key)).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
        return StaticBranchResolver.StrictReachableStepOrders(bindingSteps, asStored);
    }

    /// <summary>
    /// The refusal at render time: the compiles of this run (those in <paramref name="ran"/>, or every compile when null) that set a member the
    /// inventory marks Open, in words, or null.
    /// </summary>
    public static string? RenderTimeRefusal(IEnumerable<WorkflowStep> steps, IReadOnlySet<Guid>? ran)
    {
        List<string> members = [];
        foreach (WorkflowStep step in steps.Where(x => x.StepType == StepType.VideoCompile && (ran is null || ran.Contains(x.Id))))
        {
            if (!ReelBolt.Shared.Editing.VideoCompileParityInventory.TryMembersSet(step.VideoCompileConfigJson, out IReadOnlyList<string> set))
                return UnreadableMessage;
            members.AddRange(ReelBolt.Shared.Editing.VideoCompileParityInventory.OpenOnly(set));
            if (!string.IsNullOrWhiteSpace(step.VideoCompileConfigJson)
                && System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>(step.VideoCompileConfigJson, ReelBolt.Shared.Editing.VideoCompileParityInventory.ConfigJson) is { } parsed)
                members.AddRange(TimelineEncodeCarry.RefusedMembers(parsed));
        }

        return members.Count == 0 ? null : UnavailableMessage([.. members.Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal)]);
    }

    /// <summary>The open settings of a start, by where they live: the saved recipe, the run's chosen style, the run's brief, the run's chosen output format.</summary>
    public sealed record UnavailableSet(IReadOnlyList<string> Recipe, IReadOnlyList<string> Style, IReadOnlyList<string> Brief, IReadOnlyList<string>? Chosen = null)
    {
        public IReadOnlyList<string> Format => Chosen ?? [];

        public bool IsEmpty => Recipe.Count == 0 && Style.Count == 0 && Brief.Count == 0 && Format.Count == 0;
    }

    /// <summary>
    /// The compile settings these steps set away from their defaults (the recipe), and those the run's own choices set (its style, its brief),
    /// that the render of the run timeline does not carry yet (the open members of the parity inventory), in name order.
    /// <paramref name="unreadable"/> is true when a step's config could not be read. Moving a member to parity lifts its refusal.
    /// </summary>
    public static UnavailableSet UnavailableSettingsBySource(IEnumerable<WorkflowStep> steps, RunSettingContext? context, out bool unreadable)
    {
        unreadable = false;
        List<string> recipe = [], style = [], brief = [], format = [];
        IReadOnlySet<int>? reachable = context?.ReachableStepOrders;
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile && (reachable is null || reachable.Contains(s.StepOrder))))
        {
            if (!ReelBolt.Shared.Editing.VideoCompileParityInventory.TryMembersSet(step.VideoCompileConfigJson, out IReadOnlyList<string> set))
            {
                unreadable = true;
                continue;
            }

            recipe.AddRange(ReelBolt.Shared.Editing.VideoCompileParityInventory.OpenOnly(set));
            VideoCompileStepConfig? parsed = string.IsNullOrWhiteSpace(step.VideoCompileConfigJson)
                ? null
                : System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>(
                    step.VideoCompileConfigJson, ReelBolt.Shared.Editing.VideoCompileParityInventory.ConfigJson);
            if (parsed is not null)
                recipe.AddRange(TimelineEncodeCarry.RefusedMembers(parsed));
            if (context is not null && !string.IsNullOrWhiteSpace(step.VideoCompileConfigJson))
            {
                VideoCompileStepConfig? config = parsed;
                if (config is not null)
                {
                    foreach ((string member, RunSettingContext.Source from) in context.OpenSettingsSetBy(config))
                        (from == RunSettingContext.Source.Style ? style : from == RunSettingContext.Source.Format ? format : brief).Add(member);
                }
            }
        }

        static IReadOnlyList<string> Sorted(List<string> l) => [.. l.Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal)];
        return new UnavailableSet(Sorted(recipe), Sorted(style), Sorted(brief), Sorted(format));
    }

    /// <summary>The members of <see cref="UnavailableSettingsBySource"/> in one list, in name order.</summary>
    public static IReadOnlyList<string> UnavailableSettings(IEnumerable<WorkflowStep> steps, RunSettingContext? context, out bool unreadable)
    {
        UnavailableSet set = UnavailableSettingsBySource(steps, context, out unreadable);
        return [.. set.Recipe.Concat(set.Style).Concat(set.Brief).Concat(set.Format).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Lays each compile's encoder and delivery settings onto the run-timeline render that serves it (N18), by
    /// <see cref="TimelineEncodeCarry"/>: the render's Encode contract, its output name and its registration. A render
    /// served by compiles that disagree on a mapped member carries none of them and returns those members, so the
    /// caller refuses the run by name rather than ignoring one compile's settings.
    /// </summary>
    public static IReadOnlyList<string> CarryEncodeSettings(IList<WorkflowStep> steps, string? runFileName)
    {
        List<string> uncarried = [];
        List<WorkflowStep> compiles = [];
        foreach (WorkflowStep step in steps.OrderBy(s => s.StepOrder))
        {
            if (step.StepType == StepType.VideoCompile)
            {
                compiles.Add(step);
                continue;
            }

            if (step.StepType != StepType.TimelineRender || !HasTrue(step.TimelineRenderConfigJson, "useRunTimeline") || compiles.Count == 0)
                continue;

            List<WorkflowStepConfig> configs = [.. compiles.Select(c => new WorkflowStepConfig(VideoCompileConfig(c), RenderConfig(step)))];
            TimelineRenderEncodeStage? stage = GroupStage([.. configs.Select(c => c.Compile.EncodeStage)]);
            List<JsonObject> carried = [.. configs.Select(c => TimelineEncodeCarry.Carry(c.Compile, c.Render, runFileName, stage))];
            if (carried.All(x => JsonNode.DeepEquals(x, carried[0])))
            {
                step.TimelineRenderConfigJson = carried[0].ToJsonString();
            }
            else
            {
                uncarried.AddRange(configs.SelectMany(c => VideoCompileParityInventory.MembersSet(c.Compile))
                    .Where(m => TimelineEncodeCarry.MappedMembers.Contains(m)));
            }

            compiles.Clear();
        }

        return [.. uncarried.Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal)];

        static VideoCompileStepConfig VideoCompileConfig(WorkflowStep step) =>
            string.IsNullOrWhiteSpace(step.VideoCompileConfigJson)
                ? System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>("{}", VideoCompileParityInventory.ConfigJson)!
                : System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>(step.VideoCompileConfigJson, VideoCompileParityInventory.ConfigJson)!;

        static JsonObject RenderConfig(WorkflowStep step) =>
            string.IsNullOrWhiteSpace(step.TimelineRenderConfigJson)
                ? new JsonObject()
                : JsonNode.Parse(step.TimelineRenderConfigJson)!.AsObject();
    }

    /// <summary>
    /// The stage one render takes when the compiles that feed it commit to one: the run encodes once when any compile names the Final stage (or
    /// names none, which is every pass), and plans only when every compile that names a stage names Plan; null when none names one, so an absent
    /// setting stays absent.
    /// </summary>
    internal static TimelineRenderEncodeStage? GroupStage(IReadOnlyList<CompileEncodeStage?> stages) =>
        stages.All(s => s is null) ? null
        : stages.Any(s => s != CompileEncodeStage.Plan) ? TimelineRenderEncodeStage.Final
        : TimelineRenderEncodeStage.Plan;

    private sealed record WorkflowStepConfig(VideoCompileStepConfig Compile, JsonObject Render);

    private static string Named(IReadOnlyList<string> members)
    {
        List<string> labels = [.. members.Select(ReelBolt.Shared.Editing.VideoCompileParityInventory.LabelOf).Distinct(StringComparer.Ordinal)];
        return string.Join(", ", labels.Take(8)) + (labels.Count > 8 ? $" and {labels.Count - 8} more" : string.Empty);
    }

    /// <summary>The refusal's text for settings of the saved recipe, in the customer's words: at most eight, then how many more.</summary>
    public static string UnavailableMessage(IReadOnlyList<string> members) =>
        members.Select(ReelBolt.Shared.Editing.VideoCompileParityInventory.LabelOf).Distinct(StringComparer.Ordinal).Count() == 1
            ? $"This recipe uses a setting that is not available yet: {Named(members)}. Reset it to the default, or pick another recipe."
            : $"This recipe uses settings that are not available yet: {Named(members)}. Reset them to the defaults, or pick another recipe.";

    /// <summary>
    /// The refusal's text: each source says which choice to change. The saved recipe's settings are reset in the recipe; the run's style and
    /// the run's brief are changed in the run.
    /// </summary>
    public static string UnavailableMessage(UnavailableSet set)
    {
        List<string> parts = [];
        if (set.Recipe.Count > 0)
            parts.Add(UnavailableMessage(set.Recipe));
        if (set.Style.Count > 0)
            parts.Add($"The editing style you chose for this run needs {Named(set.Style)}, which this recipe cannot make yet. Choose another style, or run without one.");
        if (set.Brief.Count > 0)
            parts.Add($"What you asked for in this run's brief needs {Named(set.Brief)}, which this recipe cannot make yet. Remove it from the brief, or pick another recipe.");
        if (set.Format.Count > 0)
            parts.Add($"The output format you chose for this run needs {Named(set.Format)}, which this recipe cannot make yet. Choose the original format, or pick another recipe.");
        return string.Join(" ", parts);
    }

    /// <summary>The refusal's text when a compile step's settings cannot be read.</summary>
    public const string UnreadableMessage = "This recipe's video edit settings could not be read, so it cannot run. Reset them to the defaults, or pick another recipe.";

    /// <summary>The refusal's text: the step in plain words.</summary>
    public static string RefusalMessage(StepType step) =>
        $"This recipe cannot run yet because of its {Describe(step)}. Pick another recipe, or remove that step from your copy of it.";

    private static string Describe(StepType step) => step switch
    {
        StepType.VideoCompile => "video edit step",
        StepType.EditRoom => "edit room step",
        StepType.GraphicsRoom => "graphics room step",
        StepType.ColorGradeRoom => "colour grade room step",
        StepType.DailiesRoom => "dailies room step",
        StepType.VideoEnhance => "video enhance step",
        StepType.Agent => "script or author step",
        StepType.AudioCleanup => "audio cleanup step",
        _ => "step",
    };

    /// <summary>
    /// Rewrites <paramref name="steps"/> (a run's own copy of the recipe's steps) for the new engine when <paramref name="assessment"/> names an
    /// internal steps list: the compile steps hand their decisions to the run timeline without encoding, and the render of the run timeline
    /// is added. An edition with one trailing render gets it last on <paramref name="renderAgentId"/>; an edition whose branches each end in a
    /// film (a render after each compile) gets one render directly after each film-producing compile, every later step and reference renumbered
    /// by <see cref="StepRenumbering"/>. Only the edition's render steps are ever taken from it: every other step of the run stays the run's own
    /// (its binding and permission checks have already been applied to it). Returns whether anything changed.
    /// </summary>
    public static bool Apply(Assessment assessment, IList<WorkflowStep> steps, Guid renderAgentId)
    {
        if (assessment.EditionKey is not { } key || steps.Count == 0)
            return false;
        if (IsConverted(steps))
            return false; // already rewritten (a converted saved workflow): never a second render
        if (assessment.Custom)
            return ApplyCustom(steps, renderAgentId);
        if (WorkflowTemplateCatalog.GetEditionByKey(key) is not { } edition)
            return false;
        // A branch shape this edition was not assessed for is refused here too, with the code Assess gives, before anything is changed.
        if (RendersFollowCompiles(edition)
            && (HasUnsupportedBranchShape(steps) || steps.Count(s => s.StepType == StepType.VideoCompile) != edition.Steps.Count(s => s.StepType == StepType.VideoCompile)))
            throw new NewEngineNotSupportedException(RefusalCode, RefusalMessage(StepType.VideoCompile));
        bool shadow = edition.Steps.Any(s => s.StepType == StepType.VideoCompile
            && s.VideoCompileConfigJson is { } json && JsonNode.Parse(json)?["shadowOnly"]?.GetValue<bool>() == true);
        if (shadow)
            MarkShadow(steps);

        WorkflowStep NewRender(WorkflowTemplateStepDefinition render) => new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = steps[0].WorkflowDefinitionId,
            AgentDefinitionId = renderAgentId,
            Label = render.Label,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = render.TimelineRenderConfigJson,
        };

        AddResolveSteps(steps);

        if (!RendersFollowCompiles(edition))
        {
            WorkflowStep trailing = NewRender(edition.Steps[^1]);
            trailing.StepOrder = steps.Max(s => s.StepOrder) + 1;
            steps.Add(trailing);
            return true;
        }

        List<WorkflowStep> compiles = [.. steps.Where(s => s.StepType == StepType.VideoCompile).OrderBy(s => s.StepOrder)];
        List<(int Compile, WorkflowTemplateStepDefinition Render)> pairs = [];
        int seen = 0;
        for (int i = 0; i < edition.Steps.Count; i++)
        {
            if (edition.Steps[i].StepType == StepType.VideoCompile)
                seen++;
            else if (edition.Steps[i].StepType == StepType.TimelineRender)
                pairs.Add((seen - 1, edition.Steps[i]));
        }

        foreach ((int compile, WorkflowTemplateStepDefinition render) in pairs)
            StepRenumbering.InsertAfter(steps, compiles[compile].StepOrder, NewRender(render));
        return true;
    }

    private static void MarkShadow(IEnumerable<WorkflowStep> steps)
    {
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            JsonObject config = JsonNode.Parse(step.VideoCompileConfigJson ?? "{}")!.AsObject();
            config["shadowTimeline"] = true;
            config["shadowOnly"] = true;
            step.VideoCompileConfigJson = config.ToJsonString();
        }
    }

    private static bool ApplyCustom(IList<WorkflowStep> steps, Guid renderAgentId)
    {
        if (HasUnsupportedBranchShape(steps))
            throw new NewEngineNotSupportedException(RefusalCode, RefusalMessage(StepType.VideoCompile));

        MarkShadow(steps);
        AddResolveSteps(steps);

        List<WorkflowStep> compiles = [.. steps.Where(s => s.StepType == StepType.VideoCompile).OrderByDescending(s => s.StepOrder)];
        Guid definitionId = steps[0].WorkflowDefinitionId;
        foreach (WorkflowStep compile in compiles)
        {
            WorkflowStep render = new()
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = definitionId,
                AgentDefinitionId = renderAgentId,
                Label = CustomRenderLabel,
                StepType = StepType.TimelineRender,
                TimelineRenderConfigJson = CustomRenderConfig(compile.VideoCompileConfigJson),
            };
            StepRenumbering.InsertAfter(steps, compile.StepOrder, render);
        }

        return true;
    }

    private const string CustomRenderLabel = "Render the film from the run timeline";

    private static string CustomRenderConfig(string? compileConfigJson)
    {
        JsonObject render = JsonNode.Parse(TimelineRenderEditions.DefaultRenderConfigJson)!.AsObject();
        if (string.IsNullOrWhiteSpace(compileConfigJson))
            return render.ToJsonString();
        VideoCompileStepConfig? config = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>(
            compileConfigJson, VideoCompileParityInventory.ConfigJson);
        return config is null
            ? render.ToJsonString()
            : TimelineEncodeCarry.Carry(config, render, runFileName: null, stage: GroupStage([config.EncodeStage])).ToJsonString();
    }

    /// <summary>
    /// Inserts the hidden <see cref="StepType.ResolveRunTimeline"/> step directly before each <see cref="StepType.VideoCompile"/> of the run,
    /// carrying the compile's cut-planning config. Running before the compile makes its <c>Replace</c> batch commit first, so the fold replays
    /// the cut prefix before the compile's suffix; every reference to a moved step moves with <see cref="StepRenumbering"/>.
    /// </summary>
    internal static void AddResolveSteps(IList<WorkflowStep> steps)
    {
        List<WorkflowStep> compiles = [.. steps.Where(s => s.StepType == StepType.VideoCompile).OrderByDescending(s => s.StepOrder)];
        foreach (WorkflowStep compile in compiles)
        {
            int order = compile.StepOrder;
            foreach (WorkflowStep step in steps)
            {
                StepRenumbering.ShiftReferences(step, order, 1, blockEntryOrder: order);
                if (step.StepOrder >= order)
                    step.StepOrder++;
            }

            steps.Insert(steps.IndexOf(compile), new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = compile.WorkflowDefinitionId,
                AgentDefinitionId = compile.AgentDefinitionId,
                Label = ResolveStepLabel,
                StepOrder = order,
                StepType = StepType.ResolveRunTimeline,
                VideoCompileConfigJson = ResolveStepConfig(compile.VideoCompileConfigJson),
                InputMappingJson = ResolveStepLanesJson,
            });
        }
    }

    private const string ResolveStepLabel = "Resolve run timeline";
    private const string ResolveStepLanesJson = "{\"lanes\":{\"reads\":[\"Cut\"],\"writes\":[\"Cut\"]}}";

    private static string? ResolveStepConfig(string? compileConfigJson)
    {
        if (string.IsNullOrWhiteSpace(compileConfigJson))
            return compileConfigJson;
        try
        {
            if (JsonNode.Parse(compileConfigJson) is not JsonObject config)
                return compileConfigJson;
            config.Remove("shadowTimeline");
            config.Remove("shadowOnly");
            return config.ToJsonString();
        }
        catch (System.Text.Json.JsonException)
        {
            return compileConfigJson;
        }
    }

    /// <summary>
    /// True when an edition's renders each sit directly after the compile they render (a recipe whose branches each end in a film), false for
    /// the one trailing render. Only the edition's own shape counts, so every single-render edition keeps its exact result.
    /// </summary>
    private static bool RendersFollowCompiles(WorkflowTemplateDefinition? edition)
    {
        if (edition is null)
            return false;
        int renders = edition.Steps.Count(s => s.StepType == StepType.TimelineRender);
        if (renders == 1 && edition.Steps[^1].StepType == StepType.TimelineRender)
            return false;
        for (int i = 0; i < edition.Steps.Count; i++)
        {
            if (edition.Steps[i].StepType == StepType.TimelineRender && (i == 0 || edition.Steps[i - 1].StepType != StepType.VideoCompile))
                throw new InvalidOperationException($"A timeline edition's render must directly follow the compile it renders, or be the one last step ({edition.Key}).");
        }

        return renders > 0;
    }

    /// <summary>
    /// True when these steps cannot take one render after each film-producing compile: a compile can run after another compile on one path (its
    /// film would be rendered from a run timeline holding both), or a branch or loop jumps to the step right after a compile, over its render.
    /// Control flow as the engine reads it: a Conditional with no expression takes its true branch; any other takes either; a ReviewLoop
    /// continues or loops back.
    /// </summary>
    private static bool HasUnsupportedBranchShape(IEnumerable<WorkflowStep> steps)
    {
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        int end = ordered.Count;
        int Target(string? branch, int fallThrough)
        {
            if (string.Equals(branch?.Trim(), StaticBranchResolver.EndToken, StringComparison.OrdinalIgnoreCase))
                return end;
            return int.TryParse(branch, out int order) && ordered.FindIndex(s => s.StepOrder == order) is var at and >= 0 ? at : fallThrough;
        }

        List<(int From, int To)> jumps = [];
        int[][] BuildNext(IReadOnlyDictionary<string, bool>? decided, bool recordJumps)
        {
            int[][] next = new int[end][];
            for (int i = 0; i < end; i++)
            {
                WorkflowStep step = ordered[i];
                if (step.StepType == StepType.Conditional)
                {
                    int whenTrue = Target(step.TrueBranchStepOrder, i + 1);
                    int whenFalse = Target(step.FalseBranchStepOrder, i + 1);
                    bool alwaysTrue = string.IsNullOrWhiteSpace(step.ConditionExpression) && string.IsNullOrWhiteSpace(step.ConditionalConfigJson);
                    bool? fixedValue = step.ConditionExpression is { } expression && decided is not null && decided.TryGetValue(expression, out bool v) && !StaticBranchResolver.DecidesByModel(step.ConditionalConfigJson) ? v : null;
                    next[i] = alwaysTrue ? [whenTrue] : fixedValue is { } taken ? [taken ? whenTrue : whenFalse] : [whenTrue, whenFalse];
                    if (recordJumps)
                    {
                        jumps.Add((i, whenTrue));
                        if (!alwaysTrue)
                            jumps.Add((i, whenFalse));
                    }
                }
                else if (step.StepType == StepType.ReviewLoop && step.LoopTargetStepOrder is { } loop && ordered.FindIndex(x => x.StepOrder == loop) is var target and >= 0)
                {
                    next[i] = [i + 1, target];
                    if (recordJumps)
                        jumps.Add((i, target));
                }
                else
                {
                    next[i] = [i + 1];
                }
            }

            return next;
        }

        BuildNext(null, true);
        List<string> inputDecided =
        [
            .. ordered.Where(s => s.StepType == StepType.Conditional && !StaticBranchResolver.DecidesByModel(s.ConditionalConfigJson) && !string.IsNullOrWhiteSpace(s.ConditionExpression) && StaticBranchResolver.IsInputDecided(s.ConditionExpression))
                .Select(s => s.ConditionExpression!).Distinct(StringComparer.Ordinal)
        ];
        if (inputDecided.Count > MaxInputDecidedConditions)
            inputDecided = [];

        for (int c = 0; c < end; c++)
        {
            if (ordered[c].StepType == StepType.VideoCompile && jumps.Any(j => j.To == c + 1 && j.From != c && j.To < end && j.To != j.From + 1))
                return true;
        }

        for (long mask = 0; mask < (1L << inputDecided.Count); mask++)
        {
            Dictionary<string, bool> decided = [];
            for (int bit = 0; bit < inputDecided.Count; bit++)
                decided[inputDecided[bit]] = (mask & (1L << bit)) != 0;
            if (CompileFollowsCompile(ordered, BuildNext(decided, false), end))
                return true;
        }

        return false;
    }

    private const int MaxInputDecidedConditions = 12;

    private static bool CompileFollowsCompile(List<WorkflowStep> ordered, int[][] next, int end)
    {
        HashSet<int> started = [];
        Stack<int> toStart = new([0]);
        while (toStart.Count > 0)
        {
            int at = Math.Clamp(toStart.Pop(), 0, end);
            if (at == end || !started.Add(at))
                continue;
            foreach (int to in next[at])
                toStart.Push(to);
        }

        for (int c = 0; c < end; c++)
        {
            if (ordered[c].StepType != StepType.VideoCompile || !started.Contains(c))
                continue;
            HashSet<int> seen = [];
            Stack<int> pending = new(next[c]);
            while (pending.Count > 0)
            {
                int at = Math.Clamp(pending.Pop(), 0, end);
                if (at == end || !seen.Add(at))
                    continue;
                if (at != c && ordered[at].StepType == StepType.VideoCompile)
                    return true;
                foreach (int to in next[at])
                    pending.Push(to);
            }
        }

        return false;
    }

    /// <summary>Whether a run's own steps are the new engine's: the film is a render of the run timeline. A legacy run or one with no snapshot is not.</summary>
    public static bool RunsOnNewEngine(IEnumerable<WorkflowStep> snapshotSteps) =>
        ReelBolt.Shared.Workflows.ChangeRequests.StepChangeCapabilities.RunsOnNewEngine(snapshotSteps);

    /// <summary>What one rewrite of a stored run did: whether it changed, the edition, the render that now makes a named film step, and every original step order's new order.</summary>
    public sealed record StoredRunConversion(
        bool Converted,
        string? EditionKey,
        int? FilmRenderStepOrder,
        IReadOnlyDictionary<int, int> OrderMap)
    {
        /// <summary>A run that needed no rewrite.</summary>
        public static readonly StoredRunConversion None = new(false, null, null, new Dictionary<int, int>());
    }

    /// <summary>
    /// Rewrites a stored run's own steps for the new engine (the same <see cref="Assess"/>/<see cref="Apply"/> a fresh snapshot uses), for
    /// the dispatch seam and for the replay builders that must see the converted steps before they plan. <paramref name="templateKey"/>
    /// may be null (a deleted source workflow): the edition is then resolved by the steps' full signature. <paramref name="filmStepOrder"/>,
    /// when given, names the step that made a replay's film; <see cref="StoredRunConversion.FilmRenderStepOrder"/> is the render that now
    /// makes it. Throws <see cref="NewEngineNotSupportedException"/> for a shape the new engine cannot make, or a setting it does not carry;
    /// the dispatch seam catches it and leaves the run on the previous renderer.
    /// </summary>
    public static StoredRunConversion ConvertStoredRun(
        string? templateKey,
        List<WorkflowStep> steps,
        IReadOnlyDictionary<Guid, AgentType>? agentTypes,
        RunSettingContext? context,
        Guid renderAgentId,
        string? runFileName,
        int? filmStepOrder = null)
    {
        if (steps.Count == 0 || IsConverted(steps))
            return StoredRunConversion.None;
        List<StepType> film = FilmTypes(steps);
        if (templateKey is null && film.Count == 0)
            return StoredRunConversion.None;

        string resolvedKey = templateKey ?? ResolveKeyByStepSequence(steps, agentTypes);
        if (CheckStart(enabled: true, hasSnapshot: false, resolvedKey, steps, context, agentTypes) is { } refusal)
            throw new NewEngineNotSupportedException(refusal.Code, refusal.Message);
        Assessment assessment = Assess(resolvedKey, steps, agentTypes);
        if (assessment.EditionKey is null)
            return StoredRunConversion.None;
        if (renderAgentId == Guid.Empty)
            throw new InvalidOperationException("The render agent is not available.");

        Dictionary<Guid, int> before = steps.ToDictionary(s => s.Id, s => s.StepOrder);
        HashSet<Guid> beforeIds = [.. before.Keys];
        Guid? filmStepId = filmStepOrder is { } order ? steps.FirstOrDefault(s => s.StepOrder == order)?.Id : null;

        Apply(assessment, steps, renderAgentId);
        if (!IsConverted(steps))
            return StoredRunConversion.None;
        IReadOnlyList<string> uncarried = CarryEncodeSettings(steps, runFileName);
        if (uncarried.Count > 0)
            throw new NewEngineNotSupportedException(OffCode, UnavailableMessage(uncarried));

        Dictionary<int, int> map = [];
        foreach (WorkflowStep step in steps.Where(s => before.ContainsKey(s.Id)))
            map[before[step.Id]] = step.StepOrder;

        int? renderOrder = null;
        if (filmStepId is { } id && steps.FirstOrDefault(s => s.Id == id) is { } target)
        {
            List<WorkflowStep> added = [.. steps
                .Where(s => s.StepType == StepType.TimelineRender && !beforeIds.Contains(s.Id))
                .OrderBy(s => s.StepOrder)];
            renderOrder = (added.FirstOrDefault(r => r.StepOrder == target.StepOrder + 1)
                ?? added.FirstOrDefault(r => r.StepOrder > target.StepOrder))?.StepOrder;
        }

        return new StoredRunConversion(true, assessment.EditionKey, renderOrder, map);
    }

    private static string? ResolveKeyByStepSequence(IEnumerable<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType>? agentTypes)
    {
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        bool typesKnown = agentTypes is not null && ordered.All(s => agentTypes.ContainsKey(s.AgentDefinitionId));
        StepType named = ordered.FirstOrDefault(s => IsFilmStep(s.StepType))?.StepType ?? StepType.VideoCompile;
        if (!typesKnown)
            throw new NewEngineNotSupportedException(RefusalCode, RefusalMessage(named));
        List<(StepType Type, AgentType Agent)> actual = [.. ordered.Select(s => (s.StepType, agentTypes![s.AgentDefinitionId]))];
        List<string> matches = [.. Covered.Keys.Where(key =>
            WorkflowTemplateCatalog.GetByKey(key) is { } template
            && template.Steps.Select(s => (s.StepType, s.AgentType)).SequenceEqual(actual))];
        return matches.Count == 1 ? matches[0] : null;
    }

    private static List<StepType> FilmTypes(IEnumerable<WorkflowStep> steps) =>
        [.. steps.OrderBy(s => s.StepOrder).Select(s => s.StepType).Where(IsFilmStep)];
}
