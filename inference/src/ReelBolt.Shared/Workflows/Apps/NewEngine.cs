using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>A run that cannot take its snapshot as it is: it ends Failed before its first step with this code and a plain sentence.</summary>
public sealed class NewEngineNotSupportedException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// The new engine: a run has its film made by <see cref="StepType.TimelineRender"/> of the run
/// timeline instead of the compile's own render, under the same recipe key, name, gallery entry and page. A recipe whose film the new
/// engine makes the same way is converted: every recipe with a compile has its film made from the run timeline.
/// The run's engine is a fact of its snapshot (<see cref="RunsOnNewEngine"/>), so Retry, Resume and change requests read nothing else.
/// The API's run-start refusal and the engine's snapshot both go through <see cref="Assess"/> and <see cref="Apply"/>, so they cannot disagree.
/// <para>
/// Branch shapes: every compile becomes a cut-only resolve step, a plan resolve step and a <see cref="StepType.TimelineRender"/> directly after
/// it. When two compiles can run on one path, each render carries <see cref="TimelineRenderStepConfig.ScopeStepIds"/> (its pair's step ids) and
/// renders ONLY that compile's batches (plus the batches of steps that are no compile's) folded onto the run timeline's seed, so a second
/// compile renders its own film and not both compiles' cuts. A run whose compiles never share a path keeps the plain render of the whole run
/// timeline, with no scope member. A branch or loop that jumps to the step right after a compile lands after the compile's render too (the
/// renumbering moves the reference with the step), so it skips the pair exactly as it skipped the compile.
/// </para>
/// </summary>
public static class NewEngine
{
    /// <summary>The recipes whose whole film the new engine makes, and the internal steps each one runs on.</summary>
    private static readonly IReadOnlyDictionary<string, string> Covered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [WorkflowTemplateCatalog.SoundEffectsTemplateKey] = WorkflowTemplateCatalog.SoundEffectsTemplateKey,
        [WorkflowTemplateCatalog.SubtitlesTemplateKey] = WorkflowTemplateCatalog.SubtitlesTemplateKey,
        ["lean-context-promo"] = "lean-context-promo",
        [WorkflowTemplateCatalog.StarterTemplateKey] = WorkflowTemplateCatalog.StarterTemplateKey,
        [WorkflowTemplateCatalog.QuickWinPromoDsTemplateKey] = WorkflowTemplateCatalog.QuickWinPromoDsTemplateKey,
        ["quick-win-promo-plates"] = "quick-win-promo-plates",
        [WorkflowTemplateCatalog.QuickWinPromoPlatesDsTemplateKey] = WorkflowTemplateCatalog.QuickWinPromoPlatesDsTemplateKey,
        [VideoAppTemplates.LanguagesKey] = VideoAppTemplates.LanguagesKey,
        [VideoAppTemplates.EditMyVideoKey] = VideoAppTemplates.EditMyVideoKey,
        [VideoAppTemplates.EffectsOnAClipKey] = VideoAppTemplates.EffectsOnAClipKey,
    };

    /// <summary>The key a recipe converted from each compile's own config is assessed under.</summary>
    public const string CustomFilmKey = "custom-film";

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
    /// What the new engine does with one recipe: <see cref="EditionKey"/> set means rewrite, unset means nothing to rewrite (the run starts as
    /// stored). <see cref="Custom"/> is set when the recipe has no matching edition and <see cref="Apply"/> builds one render from each compile's
    /// own config; such an assessment carries <see cref="CustomFilmKey"/> so a caller that already treats a non-null
    /// edition key as "convertible" keeps working. <see cref="UnreadableSetting"/> names the setting of a compile's config that could not be
    /// read: not a conversion, refused with <see cref="UnreadableCode"/>. <see cref="MissingPlanStep"/> names the scriptwriter or author a promo lost when it has no compile to film from either: its plan cannot be made, refused with <see cref="PlanMissingCode"/>.
    /// </summary>
    public sealed record Assessment(string? EditionKey, bool Custom = false, string? UnreadableSetting = null, string? MissingPlanStep = null)
    {
        public bool UnreadableConfig => UnreadableSetting is not null;
    }

    /// <summary>The renderer value a converted run records (the new engine's run timeline).</summary>
    public const string RunTimelineRenderer = "run_timeline";

    /// <summary>The recipe keys the new engine covers (for tests and docs).</summary>
    public static IReadOnlyCollection<string> CoveredKeys => [.. Covered.Keys];

    /// <summary>Whether <paramref name="type"/> makes a film outside the run timeline (see <see cref="FilmSteps"/>).</summary>
    public static bool IsFilmStep(StepType type) => FilmSteps.Contains(type);

    /// <summary>
    /// How the new engine makes this recipe's film, and from which internal steps. Judged on the ACTUAL steps: a covered recipe key counts only
    /// while its film-producing steps are exactly the template's (an edited recipe is judged as the recipe it now is), and a TimelineRender step
    /// never counts by being there. Every other recipe with a compile converts as a custom film from each compile's own config; a recipe with no
    /// compile has no film to convert and is left as stored. Only a compile config that cannot be read is not converted. Pure: the same inputs
    /// always answer the same.
    /// </summary>
    public static Assessment Assess(string? templateKey, IEnumerable<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType>? agentTypes = null)
    {
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        List<StepType> film = [.. ordered.Select(StoredFilmType).Where(FilmSteps.Contains)];
        if (templateKey is not null && Covered.TryGetValue(templateKey, out string? edition)
            && WorkflowTemplateCatalog.GetByKey(templateKey) is { } template)
        {
            List<StepType> expected = [.. template.Steps.Select(StoredFilmType).Where(FilmSteps.Contains)];
            bool lostPromoAgents = agentTypes is not null && NeedsPromoAgents(template)
                && !HasAgents(ordered, agentTypes, AgentType.ScriptwriterAgent, AgentType.AuthorAgent);
            if (lostPromoAgents && !film.Contains(StepType.VideoCompile))
                return new Assessment(null, MissingPlanStep: MissingPromoAgent(ordered, agentTypes!));
            if (film.SequenceEqual(expected) && !lostPromoAgents)
            {
                bool mediaFeed = ordered.Any(s => MediaFeedSteps.Contains(s.StepType));
                return film.Count == 0 && mediaFeed ? new Assessment(null) : new Assessment(edition);
            }
        }

        return AssessCustom(ordered, film);
    }

    /// <summary>
    /// Any recipe whose film steps include a compile converts through <see cref="Apply"/>'s per-compile render, whatever its template key,
    /// its branches and loops, its media steps and the agents it kept. Rooms alone decide an edit and make no film, so a recipe with rooms and no
    /// compile has nothing to rewrite.
    /// </summary>
    private static Assessment AssessCustom(List<WorkflowStep> ordered, List<StepType> film)
    {
        if (!film.Contains(StepType.VideoCompile))
            return new Assessment(null);
        foreach (WorkflowStep compile in ordered.Where(IsStoredCompile))
        {
            if (StoredCompileConfigReader.UnreadableSetting(compile.PlanConfigJson) is { } setting)
                return new Assessment(null, UnreadableSetting: setting);
        }

        return new Assessment(CustomFilmKey, Custom: true);
    }

    private static string MissingPromoAgent(IEnumerable<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType> agentTypes) =>
        HasAgents(steps, agentTypes, AgentType.ScriptwriterAgent) ? "author step" : "scriptwriter step";

    /// <summary>Whether a stored step is a compile: a stored <see cref="StepType.VideoCompile"/> or the render plan step that stands in for one.</summary>
    public static bool IsStoredCompile(WorkflowStep step) => IsStoredCompile(step.StepType, step.PlanConfigJson);

    /// <summary>The same check on the type and the config column of one stored step.</summary>
    public static bool IsStoredCompile(StepType stepType, string? planConfigJson) =>
        stepType == StepType.VideoCompile || RenderPlanStep.Is(stepType, planConfigJson);

    private static StepType StoredFilmType(WorkflowStep step) => RenderPlanStep.Is(step) ? StepType.VideoCompile : step.StepType;

    private static StepType StoredFilmType(WorkflowTemplateStepDefinition step) =>
        RenderPlanStep.Is(step.StepType, step.PlanConfigJson) ? StepType.VideoCompile : step.StepType;

    private static bool IsStoredCompile(WorkflowTemplateStepDefinition step) => IsStoredCompile(step.StepType, step.PlanConfigJson);

    private static bool NeedsPromoAgents(WorkflowTemplateDefinition template) =>
        template.Steps.Any(s => s.AgentType == AgentType.ScriptwriterAgent) && template.Steps.Any(s => s.AgentType == AgentType.AuthorAgent);

    private static bool HasAgents(IEnumerable<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType> agentTypes, params AgentType[] needed)
    {
        HashSet<AgentType> present = [.. steps.Where(s => s.StepType == StepType.Agent && agentTypes.ContainsKey(s.AgentDefinitionId)).Select(s => agentTypes[s.AgentDefinitionId])];
        return needed.All(present.Contains);
    }

    /// <summary>The same check on the two config columns of one step (the save paths).</summary>
    public static bool UsesNewEngineConfig(StepType stepType, string? timelineRenderConfigJson, string? planConfigJson) =>
        (stepType == StepType.ResolveRunTimeline && !string.IsNullOrWhiteSpace(planConfigJson))
        || (stepType == StepType.TimelineRender && HasTrue(timelineRenderConfigJson, "useRunTimeline"))
        || (stepType == StepType.VideoCompile && HasTrue(planConfigJson, "shadowOnly"));

    /// <summary>
    /// Whether these steps already hold the new engine's film: any render of the run timeline (<c>useRunTimeline</c>), wherever it sits among
    /// the steps. A video edit step that only plans (<c>shadowOnly</c>) with no such render is NOT converted: <see cref="Apply"/> adds the render.
    /// </summary>
    public static bool IsConverted(IEnumerable<WorkflowStep> steps) =>
        steps.Any(s => s.StepType == StepType.TimelineRender && HasTrue(s.TimelineRenderConfigJson, "useRunTimeline"));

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
    /// the run has an engine-taken snapshot: such a run is judged by that snapshot alone. A run with no snapshot yet has
    /// never run, so this and the engine's snapshot use the same rules: a recipe
    /// the new engine cannot read a compile's settings for is refused (<see cref="UnreadableCode"/>).
    /// </summary>
    public static StartRefusal? CheckStart(bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps) =>
        CheckStart(hasSnapshot, templateKey, steps, (IReadOnlyDictionary<Guid, AgentType>?)null);

    /// <summary>
    /// <see cref="CheckStart(bool, string?, IReadOnlyList{WorkflowStep})"/> with the agent type of each step's agent (by agent definition id), which
    /// <see cref="Assess"/> needs to refuse a covered promo that lost its scriptwriter or author. Every start surface and the snapshot pass them.
    /// </summary>
    public static StartRefusal? CheckStart(bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType>? agentTypes)
    {
        if (hasSnapshot)
            return null;
        Assessment assessment = Assess(templateKey, steps, agentTypes);
        if (assessment.UnreadableSetting is { } setting)
            return new StartRefusal(UnreadableCode, UnreadableMessage(setting));
        return assessment.MissingPlanStep is { } missing ? new StartRefusal(PlanMissingCode, PlanMissingMessage(missing)) : null;
    }

    /// <summary>
    /// The start check with the compile settings judged too: <see cref="CheckStart(bool, string?, IReadOnlyList{WorkflowStep})"/>, then every
    /// compile step's config as the compile will read it (<paramref name="steps"/> are already bound to the run's app input values, and
    /// <paramref name="context"/> names the compiles the run can reach). A config that cannot be read is refused with <see cref="UnreadableCode"/>,
    /// and a codec or encoder speed the render cannot take is refused with <see cref="TimelineEncodeCarry.CodecNotAllowedCode"/>: nothing unread
    /// counts as unset.
    /// </summary>
    public static StartRefusal? CheckStart(bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps, RunSettingContext? context) =>
        CheckStart(hasSnapshot, templateKey, steps, context, null);

    /// <summary>The start check with the compile settings judged and the agent types known (see the overload without them).</summary>
    public static StartRefusal? CheckStart(
        bool hasSnapshot, string? templateKey, IReadOnlyList<WorkflowStep> steps, RunSettingContext? context, IReadOnlyDictionary<Guid, AgentType>? agentTypes)
    {
        if (CheckStart(hasSnapshot, templateKey, steps, agentTypes) is { } refusal)
            return refusal;
        if (hasSnapshot)
            return null;
        IReadOnlySet<int>? reachable = context?.ReachableStepOrders;
        bool unreadable = false;
        foreach (WorkflowStep step in steps.Where(s => IsStoredCompile(s) && (reachable is null || reachable.Contains(s.StepOrder))))
        {
            if (!StoredCompileConfigReader.TryMembersSet(step.PlanConfigJson, out _))
            {
                unreadable = true;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(step.PlanConfigJson)
                && System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>(step.PlanConfigJson, StoredCompileConfigReader.ConfigJson) is { } parsed
                && TimelineEncodeCarry.InvalidWordMessage(parsed) is { } invalid)
                return new StartRefusal(TimelineEncodeCarry.CodecNotAllowedCode, invalid);
        }

        return unreadable
            ? new StartRefusal(UnreadableCode, UnreadableMessage(FirstUnreadableSetting(steps) ?? StoredCompileConfigReader.WholeConfig))
            : null;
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
    /// Lays each compile's encoder and delivery settings onto the run-timeline render that serves it (N18), by
    /// <see cref="TimelineEncodeCarry"/>: the render's Encode contract, its output name and its registration. A render
    /// served by compiles that disagree on a mapped member is replaced by one render per compile, each scoped to its compile
    /// (<see cref="TimelineRenderStepConfig.ScopeStepIds"/>) and carrying that compile's own settings, so every compile's film is
    /// made as that compile set it.
    /// </summary>
    public static void CarryEncodeSettings(IList<WorkflowStep> steps, string? runFileName)
    {
        List<(List<WorkflowStep> Compiles, WorkflowStep Render)> groups = [];
        List<WorkflowStep> compiles = [];
        foreach (WorkflowStep step in steps.OrderBy(s => s.StepOrder))
        {
            if (IsStoredCompile(step))
            {
                compiles.Add(step);
                continue;
            }

            if (step.StepType != StepType.TimelineRender || !HasTrue(step.TimelineRenderConfigJson, "useRunTimeline") || compiles.Count == 0)
                continue;

            groups.Add(([.. compiles], step));
            compiles.Clear();
        }

        foreach ((List<WorkflowStep> group, WorkflowStep render) in groups.OrderByDescending(g => g.Render.StepOrder))
        {
            List<WorkflowStepConfig> configs = [.. group.Select(c => new WorkflowStepConfig(c, RunTimelineConfig(c), RenderConfig(render)))];
            TimelineRenderEncodeStage? stage = GroupStage([.. configs.Select(c => c.Compile.EncodeStage)]);
            List<JsonObject> carried = [.. configs.Select(c => TimelineEncodeCarry.Carry(c.Compile, c.Render, runFileName, stage))];
            if (carried.All(x => JsonNode.DeepEquals(x, carried[0])))
            {
                render.TimelineRenderConfigJson = carried[0].ToJsonString();
                continue;
            }

            SplitPerCompile(steps, render, configs, runFileName);
        }

        static RunTimelineStepConfig RunTimelineConfig(WorkflowStep step) =>
            string.IsNullOrWhiteSpace(step.PlanConfigJson)
                ? System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>("{}", StoredCompileConfigReader.ConfigJson)!
                : System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>(step.PlanConfigJson, StoredCompileConfigReader.ConfigJson)!;

        static JsonObject RenderConfig(WorkflowStep step) =>
            string.IsNullOrWhiteSpace(step.TimelineRenderConfigJson)
                ? new JsonObject()
                : JsonNode.Parse(step.TimelineRenderConfigJson)!.AsObject();
    }

    private static void SplitPerCompile(IList<WorkflowStep> steps, WorkflowStep render, List<WorkflowStepConfig> configs, string? runFileName)
    {
        steps.Remove(render);
        foreach (WorkflowStepConfig config in configs.OrderByDescending(c => c.Step.StepOrder))
        {
            JsonObject own = TimelineEncodeCarry.Carry(config.Compile, config.Render, runFileName, GroupStage([config.Compile.EncodeStage]));
            JsonArray scope = [];
            if (steps.FirstOrDefault(s => s.StepType == StepType.ResolveRunTimeline && !IsStoredCompile(s) && s.StepOrder == config.Step.StepOrder - 1) is { } resolve)
                scope.Add(resolve.Id.ToString());
            scope.Add(config.Step.Id.ToString());
            own["scopeStepIds"] = scope;
            StepRenumbering.InsertAfter(steps, config.Step.StepOrder, new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = render.WorkflowDefinitionId,
                AgentDefinitionId = render.AgentDefinitionId,
                Label = render.Label,
                StepType = StepType.TimelineRender,
                TimelineRenderConfigJson = own.ToJsonString(),
            });
        }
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

    private sealed record WorkflowStepConfig(WorkflowStep Step, RunTimelineStepConfig Compile, JsonObject Render);

    /// <summary>The code of the refusal of a recipe whose video edit steps no longer match the edition they were judged against.</summary>
    public const string RecipeShapeCode = "RENDER_RECIPE_SHAPE";

    /// <summary>The refusal's text for <see cref="RecipeShapeCode"/>.</summary>
    public const string RecipeShapeMessage = "This recipe's video edit steps changed while it was being prepared, so its film could not be planned. Run it again, or pick another recipe.";

    /// <summary>The code of the refusal of a promo whose scriptwriter or author is gone and that has no video edit step to film from.</summary>
    public const string PlanMissingCode = "RENDER_PLAN_MISSING";

    /// <summary>The refusal's text for <see cref="PlanMissingCode"/>, naming the missing step.</summary>
    public static string PlanMissingMessage(string step) =>
        $"This recipe has no {step}, so its film cannot be planned. Put the {step} back, or pick another recipe.";

    /// <summary>The code of the refusal of a compile step's config that cannot be read.</summary>
    public const string UnreadableCode = "RENDER_SETTING_UNREADABLE";

    /// <summary>The refusal's text when a compile step's config cannot be read: the unreadable setting is named.</summary>
    public static string UnreadableMessage(string setting) =>
        $"This recipe's video edit step has a setting that could not be read: {setting}. Reset it to the default, or pick another recipe.";

    /// <summary>The first compile step's unreadable setting, named for the customer, or null when every compile config reads.</summary>
    public static string? FirstUnreadableSetting(IEnumerable<WorkflowStep> steps) =>
        steps.Where(IsStoredCompile).Select(s => StoredCompileConfigReader.UnreadableSetting(s.PlanConfigJson)).FirstOrDefault(n => n is not null);

    /// <summary>
    /// Rewrites <paramref name="steps"/> (a run's own copy of the recipe's steps) for the new engine when <paramref name="assessment"/> names an
    /// internal steps list: the compile steps hand their decisions to the run timeline without encoding, and the render of the run timeline
    /// is added. An edition with one trailing render gets it last on <paramref name="renderAgentId"/>; an edition whose branches each end in a
    /// film (a render after each compile) gets one render directly after each film-producing compile, every later step and reference renumbered
    /// by <see cref="StepRenumbering"/>. Only the edition's render steps are ever taken from it: every other step of the run stays the run's own
    /// (its binding and permission checks have already been applied to it). Each compile that only plans (<c>shadowOnly</c>) ends as a plan-mode
    /// <see cref="StepType.ResolveRunTimeline"/> at its own order and id (<see cref="RenderPlanStep"/>). Returns whether anything changed.
    /// </summary>
    public static bool Apply(Assessment assessment, IList<WorkflowStep> steps, Guid renderAgentId)
    {
        bool changed = Rewrite(assessment, steps, renderAgentId);
        if (changed)
            RenderPlanStep.Retire(steps);
        return changed;
    }

    private static bool Rewrite(Assessment assessment, IList<WorkflowStep> steps, Guid renderAgentId)
    {
        if (assessment.EditionKey is not { } key || steps.Count == 0)
            return false;
        if (IsConverted(steps))
            return false; // already rewritten (a converted saved workflow): never a second render
        if (assessment.Custom)
            return ApplyCustom(steps, renderAgentId);
        if (WorkflowTemplateCatalog.GetByKey(key) is not { } edition)
            return false;
        if (RendersFollowCompiles(edition)
            && steps.Count(s => s.StepType == StepType.VideoCompile) != edition.Steps.Count(IsStoredCompile))
            throw new NewEngineNotSupportedException(RecipeShapeCode, RecipeShapeMessage);
        bool shadow = edition.Steps.Any(IsStoredCompile);
        if (shadow)
            MarkShadow(steps);

        WorkflowStep NewRender(WorkflowTemplateStepDefinition render) => new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = steps[0].WorkflowDefinitionId,
            AgentDefinitionId = renderAgentId,
            Label = render.Label,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = WithoutScopeOrders(render.TimelineRenderConfigJson),
        };

        bool scoped = CompilesShareAPath(steps);
        IReadOnlyDictionary<Guid, Guid> resolveOf = AddResolveSteps(steps);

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
            if (IsStoredCompile(edition.Steps[i]))
                seen++;
            else if (edition.Steps[i].StepType == StepType.TimelineRender)
                pairs.Add((seen - 1, edition.Steps[i]));
        }

        foreach ((int compile, WorkflowTemplateStepDefinition render) in pairs)
        {
            WorkflowStep inserted = NewRender(render);
            if (scoped)
                inserted.TimelineRenderConfigJson = Scoped(inserted.TimelineRenderConfigJson, compiles[compile].Id, resolveOf);
            StepRenumbering.InsertAfter(steps, compiles[compile].StepOrder, inserted);
        }

        return true;
    }

    private static void MarkShadow(IEnumerable<WorkflowStep> steps)
    {
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            JsonObject config = JsonNode.Parse(step.PlanConfigJson ?? "{}")!.AsObject();
            config["shadowTimeline"] = true;
            config["shadowOnly"] = true;
            step.PlanConfigJson = config.ToJsonString();
        }
    }

    private static bool ApplyCustom(IList<WorkflowStep> steps, Guid renderAgentId)
    {
        bool scoped = CompilesShareAPath(steps);
        MarkShadow(steps);
        IReadOnlyDictionary<Guid, Guid> resolveOf = AddResolveSteps(steps);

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
                TimelineRenderConfigJson = CustomRenderConfig(compile.PlanConfigJson),
            };
            if (scoped)
                render.TimelineRenderConfigJson = Scoped(render.TimelineRenderConfigJson, compile.Id, resolveOf);
            StepRenumbering.InsertAfter(steps, compile.StepOrder, render);
        }

        return true;
    }

    private static string? Scoped(string? renderConfigJson, Guid compileId, IReadOnlyDictionary<Guid, Guid> resolveOf)
    {
        JsonObject render = JsonNode.Parse(renderConfigJson ?? "{}")!.AsObject();
        render["scopeStepIds"] = new JsonArray(resolveOf[compileId].ToString(), compileId.ToString());
        return render.ToJsonString();
    }

    private const string CustomRenderLabel = "Render the film from the run timeline";

    /// <summary>The render config that carries a plan step's encode settings (the render of a template's film).</summary>
    internal static string RenderConfigFor(string? planConfigJson) => CustomRenderConfig(planConfigJson);

    private static string? WithoutScopeOrders(string? renderConfigJson)
    {
        if (string.IsNullOrWhiteSpace(renderConfigJson) || JsonNode.Parse(renderConfigJson) is not JsonObject config || !config.ContainsKey("scopeStepOrders"))
            return renderConfigJson;
        config.Remove("scopeStepOrders");
        return config.ToJsonString();
    }

    private static string CustomRenderConfig(string? compileConfigJson)
    {
        JsonObject render = JsonNode.Parse(TemplateRenders.DefaultRenderConfigJson)!.AsObject();
        if (string.IsNullOrWhiteSpace(compileConfigJson))
            return render.ToJsonString();
        RunTimelineStepConfig? config = System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>(
            compileConfigJson, StoredCompileConfigReader.ConfigJson);
        return config is null
            ? render.ToJsonString()
            : TimelineEncodeCarry.Carry(config, render, runFileName: null, stage: GroupStage([config.EncodeStage])).ToJsonString();
    }

    /// <summary>
    /// Inserts the hidden <see cref="StepType.ResolveRunTimeline"/> step directly before each <see cref="StepType.VideoCompile"/> of the run,
    /// carrying the compile's cut-planning config. Running before the compile makes its <c>Replace</c> batch commit first, so the fold replays
    /// the cut prefix before the compile's suffix; every reference to a moved step moves with <see cref="StepRenumbering"/>.
    /// </summary>
    internal static IReadOnlyDictionary<Guid, Guid> AddResolveSteps(IList<WorkflowStep> steps, IEnumerable<WorkflowStep>? only = null)
    {
        Dictionary<Guid, Guid> resolveOf = [];
        List<WorkflowStep> compiles = [.. (only ?? steps.Where(IsStoredCompile)).OrderByDescending(s => s.StepOrder)];
        foreach (WorkflowStep compile in compiles)
        {
            int order = compile.StepOrder;
            foreach (WorkflowStep step in steps)
            {
                StepRenumbering.ShiftReferences(step, order, 1, blockEntryOrder: order);
                if (step.StepOrder >= order)
                    step.StepOrder++;
            }

            Guid resolveId = Guid.NewGuid();
            resolveOf[compile.Id] = resolveId;
            steps.Insert(steps.IndexOf(compile), new WorkflowStep
            {
                Id = resolveId,
                WorkflowDefinitionId = compile.WorkflowDefinitionId,
                AgentDefinitionId = compile.AgentDefinitionId,
                Label = ResolveStepLabel,
                StepOrder = order,
                StepType = StepType.ResolveRunTimeline,
                PlanConfigJson = ResolveStepConfig(compile.PlanConfigJson),
                InputMappingJson = ResolveStepLanesJson,
            });
        }

        return resolveOf;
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
            if (edition.Steps[i].StepType == StepType.TimelineRender && (i == 0 || !IsStoredCompile(edition.Steps[i - 1])))
                throw new InvalidOperationException($"A timeline edition's render must directly follow the compile it renders, or be the one last step ({edition.Key}).");
        }

        return renders > 0;
    }

    /// <summary>
    /// True when a compile can run after another compile on one path. Each compile of the run becomes a cut-only resolve step, a plan resolve
    /// step and a render of ONLY that compile's batches (<see cref="TimelineRenderStepConfig.ScopeStepIds"/>), folded onto the run timeline's
    /// seed, so a second compile on one path renders its own film and not both compiles' cuts. A run whose compiles never share a path keeps
    /// the plain render of the whole run timeline (no scope member). A branch or loop that jumps to the step right after a compile lands after
    /// the compile's render as well (the renumbering moves it with the step), so it skips the pair exactly as it skipped the compile.
    /// Control flow as the engine reads it: a Conditional with no expression takes its true branch; any other takes either; a ReviewLoop
    /// continues or loops back.
    /// </summary>
    internal static bool CompilesShareAPath(IEnumerable<WorkflowStep> steps)
    {
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        int end = ordered.Count;
        int Target(string? branch, int fallThrough)
        {
            if (string.Equals(branch?.Trim(), StaticBranchResolver.EndToken, StringComparison.OrdinalIgnoreCase))
                return end;
            return int.TryParse(branch, out int order) && ordered.FindIndex(s => s.StepOrder == order) is var at and >= 0 ? at : fallThrough;
        }

        int[][] BuildNext(IReadOnlyDictionary<string, bool>? decided)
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
                }
                else if (step.StepType == StepType.ReviewLoop && step.LoopTargetStepOrder is { } loop && ordered.FindIndex(x => x.StepOrder == loop) is var target and >= 0)
                {
                    next[i] = [i + 1, target];
                }
                else
                {
                    next[i] = [i + 1];
                }
            }

            return next;
        }

        List<string> inputDecided =
        [
            .. ordered.Where(s => s.StepType == StepType.Conditional && !StaticBranchResolver.DecidesByModel(s.ConditionalConfigJson) && !string.IsNullOrWhiteSpace(s.ConditionExpression) && StaticBranchResolver.IsInputDecided(s.ConditionExpression))
                .Select(s => s.ConditionExpression!).Distinct(StringComparer.Ordinal)
        ];
        if (inputDecided.Count > MaxInputDecidedConditions)
            inputDecided = [];

        for (long mask = 0; mask < (1L << inputDecided.Count); mask++)
        {
            Dictionary<string, bool> decided = [];
            for (int bit = 0; bit < inputDecided.Count; bit++)
                decided[inputDecided[bit]] = (mask & (1L << bit)) != 0;
            if (CompileFollowsCompile(ordered, BuildNext(decided), end))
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
            if (!IsStoredCompile(ordered[c]) || !started.Contains(c))
                continue;
            HashSet<int> seen = [];
            Stack<int> pending = new(next[c]);
            while (pending.Count > 0)
            {
                int at = Math.Clamp(pending.Pop(), 0, end);
                if (at == end || !seen.Add(at))
                    continue;
                if (at != c && IsStoredCompile(ordered[at]))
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
    /// makes it. Throws <see cref="NewEngineNotSupportedException"/> for a compile setting that cannot be read or one the run timeline does not carry;
    /// the run then ends Failed with that code and sentence.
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
        if (steps.Count == 0)
            return StoredRunConversion.None;
        if (IsConverted(steps))
            return RenderPlanStep.Retire(steps)
                ? new StoredRunConversion(true, null, null, steps.ToDictionary(s => s.StepOrder, s => s.StepOrder))
                : StoredRunConversion.None;
        List<StepType> film = FilmTypes(steps);
        if (templateKey is null && film.Count == 0)
            return StoredRunConversion.None;

        string resolvedKey = templateKey ?? ResolveKeyByStepSequence(steps, agentTypes);
        if (CheckStart(hasSnapshot: false, resolvedKey, steps, context, agentTypes) is { } refusal)
            throw new NewEngineNotSupportedException(refusal.Code, refusal.Message);
        Assessment assessment = Assess(resolvedKey, steps, agentTypes);
        if (assessment.EditionKey is null)
            return StoredRunConversion.None;
        if (renderAgentId == Guid.Empty)
            throw new InvalidOperationException("The render agent is not available.");

        Dictionary<Guid, int> before = steps.ToDictionary(s => s.Id, s => s.StepOrder);
        HashSet<Guid> beforeIds = [.. before.Keys];
        WorkflowStep? filmStep = filmStepOrder is { } order ? steps.FirstOrDefault(s => s.StepOrder == order) : null;
        Guid? filmStepId = filmStep is not null && IsFilmStep(filmStep.StepType) ? filmStep.Id : null;

        Apply(assessment, steps, renderAgentId);
        if (!IsConverted(steps))
            return StoredRunConversion.None;
        CarryEncodeSettings(steps, runFileName);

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
        if (!typesKnown)
            return null;
        List<(StepType Type, AgentType Agent)> actual = [.. ordered.Select(s => (s.StepType, agentTypes![s.AgentDefinitionId]))];
        List<string> matches = [.. Covered.Keys.Where(key =>
            WorkflowTemplateCatalog.GetByKey(key) is { } template
            && template.Steps.Select(s => (s.StepType, s.AgentType)).SequenceEqual(actual))];
        return matches.Count == 1 ? matches[0] : null;
    }

    private static List<StepType> FilmTypes(IEnumerable<WorkflowStep> steps) =>
        [.. steps.OrderBy(s => s.StepOrder).Select(s => s.StepType).Where(IsFilmStep)];
}
