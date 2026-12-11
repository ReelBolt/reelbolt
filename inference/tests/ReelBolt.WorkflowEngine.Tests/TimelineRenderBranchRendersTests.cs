#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A run's own copy of a recipe's steps with every column the template sets, as the snapshot clones them.</summary>
internal static class RecipeSteps
{
    private static readonly PropertyInfo[] SharedProperties =
    [
        .. typeof(WorkflowTemplateStepDefinition).GetProperties().Where(p => p.Name != nameof(WorkflowStep.StepType) && p.Name != "EqualityContract")
            .Where(p => typeof(WorkflowStep).GetProperty(p.Name) is { CanWrite: true } t && t.PropertyType == p.PropertyType),
    ];

    /// <summary>
    /// The shape a workflow made from <paramref name="template"/> was stored in before templates authored their renders: no cut-only resolve
    /// step and no render, each render plan step a compile with its config as authored. Stored data the legacy converter still reads.
    /// </summary>
    public static WorkflowTemplateDefinition Legacy(WorkflowTemplateDefinition template)
    {
        List<WorkflowStep> steps = Current(template);
        Dictionary<Guid, WorkflowTemplateStepDefinition> defs = steps.Select((s, i) => (s.Id, template.Steps[i])).ToDictionary(x => x.Id, x => x.Item2);
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            bool cutBeforePlan = RenderPlanStep.IsCutOnly(steps[i]) && i + 1 < steps.Count && RenderPlanStep.Is(steps[i + 1]);
            if (steps[i].StepType != StepType.TimelineRender && !cutBeforePlan)
                continue;
            if (steps[i].StepType == StepType.TimelineRender && i > 0 && RenderPlanStep.Is(steps[i - 1])
                && JsonNode.Parse(steps[i].TimelineRenderConfigJson ?? "{}")?["encode"]?["stage"] is JsonValue stage)
            {
                JsonObject plan = JsonNode.Parse(steps[i - 1].PlanConfigJson!)!.AsObject();
                plan["encodeStage"] = stage.GetValue<string>();
                steps[i - 1].PlanConfigJson = plan.ToJsonString();
            }

            int order = steps[i].StepOrder;
            steps.RemoveAt(i);
            foreach (WorkflowStep step in steps)
            {
                StepRenumbering.ShiftReferences(step, order + 1, -1);
                if (step.StepOrder > order)
                    step.StepOrder--;
            }
        }

        List<WorkflowTemplateStepDefinition> legacy = [];
        foreach (WorkflowStep step in steps)
        {
            WorkflowTemplateStepDefinition def = defs[step.Id] with { };
            foreach (PropertyInfo p in SharedProperties)
                p.SetValue(def, typeof(WorkflowStep).GetProperty(p.Name)!.GetValue(step));
            if (RenderPlanStep.Is(step))
            {
                JsonObject config = JsonNode.Parse(step.PlanConfigJson!)!.AsObject();
                config.Remove("shadowTimeline");
                config.Remove("shadowOnly");
                def = def with { StepType = StepType.VideoCompile, PlanConfigJson = config.ToJsonString() };
            }

            legacy.Add(def with { SelectedPriorStepOrders = step.SelectedPriorStepOrdersJson is { } prior ? JsonSerializer.Deserialize<List<int>>(prior) : null });
        }

        return template with { Steps = legacy };
    }

    /// <summary>The template <paramref name="key"/> in its <see cref="Legacy"/> shape, or null.</summary>
    public static WorkflowTemplateDefinition? LegacyByKey(string key) => WorkflowTemplateCatalog.GetByKey(key) is { } t ? Legacy(t) : null;

    /// <summary>A stored copy of a workflow made from <paramref name="template"/> before templates authored their renders (see <see cref="Legacy"/>).</summary>
    public static List<WorkflowStep> Of(WorkflowTemplateDefinition template) => Current(Legacy(template));

    /// <summary>A run's own copy of <paramref name="template"/>'s steps as the template authors them today.</summary>
    public static List<WorkflowStep> Current(WorkflowTemplateDefinition template)
    {
        Guid workflowId = Guid.NewGuid();
        List<WorkflowStep> steps = [];
        for (int i = 0; i < template.Steps.Count; i++)
        {
            WorkflowTemplateStepDefinition def = template.Steps[i];
            WorkflowStep step = new()
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = workflowId,
                AgentDefinitionId = Guid.NewGuid(),
                StepOrder = i + 1,
                StepType = def.StepType,
            };
            foreach (PropertyInfo p in SharedProperties)
                typeof(WorkflowStep).GetProperty(p.Name)!.SetValue(step, p.GetValue(def));
            if (def.SelectedPriorStepOrders is { } prior)
                step.SelectedPriorStepOrdersJson = JsonSerializer.Serialize(prior);
            steps.Add(step);
        }

        return steps;
    }

    public static List<WorkflowStep> Of(string key) => Of(WorkflowTemplateCatalog.GetByKey(key)!);

    /// <summary>The text columns of a step that can hold a step order (every walked JSON column and the branch texts).</summary>
    public static IEnumerable<(string Name, string? Value)> Columns(WorkflowStep step) =>
        typeof(WorkflowStep).GetProperties().Where(p => p.PropertyType == typeof(string) && p.CanWrite && p.Name != nameof(WorkflowStep.ParallelAgentIdsJson))
            .Select(p => (p.Name, (string?)p.GetValue(step)));
}

/// <summary>
/// A recipe whose branches each end in a film (languages): one run-timeline render after each film-producing compile, every reference renumbered,
/// each branch reaching its own render, and every step the run already had left as it was.
/// </summary>
public class TimelineRenderBranchRendersTests
{
    private static IEnumerable<WorkflowTemplateDefinition> ShippedRecipes() => WorkflowTemplateCatalog.GetAll();

    // ---- a reading of the references that does not share the helper's list: any member named ...StepOrder or ...StepOrders ----

    private static bool IsOrderKey(string key) => key.EndsWith("StepOrder", StringComparison.OrdinalIgnoreCase);

    private static bool IsOrderListKey(string key) => key.EndsWith("StepOrders", StringComparison.OrdinalIgnoreCase);

    private static void Walk(JsonNode? node, string path, List<(string Slot, int Order)> found)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (KeyValuePair<string, JsonNode?> p in o)
                {
                    if (IsOrderKey(p.Key) && p.Value is JsonValue v && v.TryGetValue(out int n))
                        found.Add(($"{path}/{p.Key}", n));
                    else if (IsOrderListKey(p.Key) && p.Value is JsonArray a)
                        found.AddRange(a.Select((x, i) => ($"{path}/{p.Key}[{i}]", x!.GetValue<int>())));
                    else
                        Walk(p.Value, $"{path}/{p.Key}", found);
                }

                break;
            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                    Walk(arr[i], $"{path}[{i}]", found);
                break;
        }
    }

    /// <summary>Each reference of each step as (step id, slot, the id of the step it points at, or the literal when it points at no step).</summary>
    private static List<string> References(IReadOnlyList<WorkflowStep> steps)
    {
        Dictionary<int, Guid> byOrder = steps.ToDictionary(s => s.StepOrder, s => s.Id);
        string Target(int order) => byOrder.TryGetValue(order, out Guid id) ? id.ToString() : $"none:{order}";
        List<string> refs = [];
        foreach (WorkflowStep s in steps)
        {
            if (s.LoopTargetStepOrder is { } loop)
                refs.Add($"{s.Id}|loop|{Target(loop)}");
            foreach ((string slot, string? text) in new[] { ("true", s.TrueBranchStepOrder), ("false", s.FalseBranchStepOrder) })
            {
                if (text is null)
                    continue;
                refs.Add($"{s.Id}|{slot}|{(int.TryParse(text, out int order) ? Target(order) : text)}");
            }

            foreach ((string name, string? json) in RecipeSteps.Columns(s))
            {
                if (string.IsNullOrWhiteSpace(json) || name is nameof(WorkflowStep.Label) or nameof(WorkflowStep.ConditionExpression) or nameof(WorkflowStep.LoopSourceExpression)
                    or nameof(WorkflowStep.TrueBranchStepOrder) or nameof(WorkflowStep.FalseBranchStepOrder))
                    continue;
                if (name == nameof(WorkflowStep.SelectedPriorStepOrdersJson))
                {
                    refs.AddRange(JsonNode.Parse(json)!.AsArray().Select((x, i) => $"{s.Id}|{name}[{i}]|{Target(x!.GetValue<int>())}"));
                    continue;
                }

                List<(string Slot, int Order)> found = [];
                try
                {
                    Walk(JsonNode.Parse(json), name, found);
                }
                catch (JsonException)
                {
                    continue;
                }

                refs.AddRange(found.Select(f => $"{s.Id}|{f.Slot}|{Target(f.Order)}"));
            }
        }

        return refs;
    }

    [Fact]
    public void Inserting_a_step_after_any_step_of_any_shipped_recipe_leaves_every_reference_on_the_same_logical_step()
    {
        int recipes = 0, insertions = 0, references = 0;
        foreach (WorkflowTemplateDefinition template in ShippedRecipes())
        {
            recipes++;
            for (int after = 1; after <= template.Steps.Count; after++)
            {
                List<WorkflowStep> steps = RecipeSteps.Current(template);
                List<string> before = References(steps);
                references += before.Count;
                WorkflowStep marker = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = steps[0].WorkflowDefinitionId, StepType = StepType.TimelineRender };

                StepRenumbering.InsertAfter(steps, after, marker);
                insertions++;

                List<string> now = References(steps);
                now.Should().BeEquivalentTo(before, $"{template.Key}: inserting after step {after} must not move any reference off its step");
                steps.Select(s => s.StepOrder).Should().Equal(Enumerable.Range(1, steps.Count), $"{template.Key}: orders stay 1..n in list order");
                steps[after].Id.Should().Be(marker.Id);
                marker.StepOrder.Should().Be(after + 1);
            }
        }

        recipes.Should().BeGreaterThan(20);
        insertions.Should().BeGreaterThan(200);
        references.Should().BeGreaterThan(500, "the shipped recipes hold plenty of step references to move");
    }

    [Fact]
    public void Renumbering_moves_every_kind_of_reference_and_leaves_the_end_token_and_agent_ids_alone()
    {
        WorkflowStep conditional = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.Conditional, TrueBranchStepOrder = "end", FalseBranchStepOrder = "3", ParallelAgentIdsJson = "[3,4]" };
        WorkflowStep review = new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.ReviewLoop, LoopTargetStepOrder = 3, SelectedPriorStepOrdersJson = "[1,3,4]" };
        WorkflowStep compile = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.VideoCompile,
            PlanConfigJson = """{"version":1,"decision":{"from":"Step","stepOrder":3},"analysisStepOrder":1,"voiceoverStepOrder":4,"pickupVoiceoverStepOrder":2,"nested":{"deeper":[{"stepOrder":4}]}}""",
            InputMappingJson = """{"a":"$.x","sourceStepOrder":3}""",
        };
        WorkflowStep team = new() { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.Team, TeamConfigJson = """{"leadStepOrder":3,"adviserStepOrders":[1,3],"memberStepOrders":[4]}""" };
        List<WorkflowStep> steps = [conditional, review, compile, team];

        StepRenumbering.InsertAfter(steps, 2, new WorkflowStep { Id = Guid.NewGuid(), StepType = StepType.TimelineRender });

        conditional.TrueBranchStepOrder.Should().Be("end");
        conditional.FalseBranchStepOrder.Should().Be("4");
        conditional.ParallelAgentIdsJson.Should().Be("[3,4]");
        review.LoopTargetStepOrder.Should().Be(4);
        review.SelectedPriorStepOrdersJson.Should().Be("[1,4,5]");
        compile.StepOrder.Should().Be(4);
        JsonNode.Parse(compile.PlanConfigJson!)!.ToJsonString().Should().Be(
            """{"version":1,"decision":{"from":"Step","stepOrder":4},"analysisStepOrder":1,"voiceoverStepOrder":5,"pickupVoiceoverStepOrder":2,"nested":{"deeper":[{"stepOrder":5}]}}""");
        compile.InputMappingJson.Should().Be("""{"a":"$.x","sourceStepOrder":4}""");
        team.TeamConfigJson.Should().Be("""{"leadStepOrder":4,"adviserStepOrders":[1,4],"memberStepOrders":[5]}""");
        steps.Select(s => s.StepOrder).Should().Equal(1, 2, 3, 4, 5);
    }

    [Fact]
    public void A_config_with_nothing_to_move_comes_back_as_the_same_string()
    {
        const string json = """{"version":1,"analysisStepOrder":1,  "mode":"Reencode"}""";
        StepRenumbering.ShiftJson(json, 5, 1).Should().BeSameAs(json);
        StepRenumbering.ShiftJson("not json", 1, 1).Should().Be("not json");
        StepRenumbering.ShiftJson(null, 1, 1).Should().BeNull();
    }

    [Fact]
    public void Inserting_after_a_step_that_does_not_exist_is_refused_by_name()
    {
        List<WorkflowStep> steps = [new() { StepOrder = 1 }];
        Action act = () => StepRenumbering.InsertAfter(steps, 7, new WorkflowStep());
        act.Should().Throw<InvalidOperationException>().WithMessage("*order 7*");
    }

    // ---- the drift tests: a member that holds a step order cannot be added without the helper learning it ----

    private static IEnumerable<Type> ConfigTypes()
    {
        // Every assembly the engine loads: the shared one, the engine's own and the API's (a config may be declared in any of them).
        Assembly[] engineAssemblies =
        [
            typeof(WorkflowStep).Assembly,
            typeof(TimelineRenderStepConfig).Assembly,
            typeof(ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor).Assembly,
            typeof(ReelBolt.Inference.Api.Controllers.WorkflowsController).Assembly,
        ];
        bool Ours(Assembly a) => a.GetName().Name!.StartsWith("ReelBolt.", StringComparison.Ordinal);
        HashSet<Type> seen = [];
        Stack<Type> pending = new(engineAssemblies.Distinct().SelectMany(a => a.GetTypes()).Where(t => t.Name.EndsWith("StepConfig", StringComparison.Ordinal)));
        while (pending.Count > 0)
        {
            Type t = pending.Pop();
            if (!seen.Add(t))
                continue;
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Type pt = p.PropertyType;
                if (Nullable.GetUnderlyingType(pt) is { } u)
                    pt = u;
                IEnumerable<Type> parts = pt.IsArray ? [pt.GetElementType()!] : pt.IsGenericType ? pt.GetGenericArguments() : [pt];
                foreach (Type part in parts.Select(x => Nullable.GetUnderlyingType(x) ?? x))
                {
                    if (Ours(part.Assembly) && part.Namespace != "ReelBolt.Shared.Data.Models" && (part.IsClass || (part.IsValueType && !part.IsEnum && !part.IsPrimitive)) && part != typeof(string))
                        pending.Push(part);
                }
            }
        }

        return seen;
    }

    private static bool HoldsInts(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        return t == typeof(int) || (t != typeof(string) && typeof(IEnumerable).IsAssignableFrom(t)
            && (t.IsArray ? t.GetElementType() : t.IsGenericType ? t.GetGenericArguments()[0] : null) == typeof(int));
    }

    /// <summary>
    /// The numbers (or lists of numbers) of a step config that are NOT the order of a step: sizes, times, counts, seeds, versions. Anything numeric on a
    /// config must be in <see cref="StepRenumbering"/> or here, so a new member that holds a step order cannot be added unnoticed.
    /// </summary>
    private static readonly HashSet<string> NotStepOrders = new(StringComparer.Ordinal)
    {
        "TeamStepConfig.MinScore", "TeamStepConfig.MaxTurns", "TeamStepConfig.MaxTurnsPerMember", "TeamStepConfig.ExtensionTurns", "TeamStepConfig.MaxCustomerQuestions",
        "TeamStepConfig.MaxAsks", "TeamStepConfig.MaxAsksPerTurn", "TeamStepConfig.MaxPreviews",
        "VoiceoverStepConfig.MaxPronunciationEntries", "VideoGenerateStepConfig.DurationSeconds",
        "VideoGenerateStepConfig.Takes", "VideoGenerateStepConfig.MaxClips", "VideoGenerateStepConfig.PollIntervalSeconds",
        "VideoGenerateStepConfig.TimeoutSeconds", "VideoGenerateStepConfig.ConformFps", "VideoGenerateStepConfig.ConformHeight",
        "VideoSourceRef.TimelineRevision", "VideoEnhanceStepConfig.MaxSourceSeconds", "VideoEnhanceStepConfig.UpscaleFactor", "VideoEnhanceStepConfig.TargetHeight",
        "VideoEnhanceStepConfig.FrameMultiplier", "VideoEnhanceStepConfig.ShutterAngle", "VideoEnhanceStepConfig.SourceWidth",
        "VideoEnhanceStepConfig.SourceHeight", "RunTimelineStepConfig.Version", "RunTimelineStepConfig.PrePaddingMs",
        "RunTimelineStepConfig.PostPaddingMs", "RunTimelineStepConfig.MinSegmentMs", "RunTimelineStepConfig.MaxSegments",
        "RunTimelineStepConfig.Crf", "RunTimelineStepConfig.MaxOverlays", "RunTimelineStepConfig.OverlayShortMs",
        "RunTimelineStepConfig.OverlayMediumMs", "RunTimelineStepConfig.OverlayHoldMs", "RunTimelineStepConfig.OverlayFadeMs",
        "RunTimelineStepConfig.OverlayFontSizePct", "RunTimelineStepConfig.OverlayBoxHeightPct", "RunTimelineStepConfig.OverlayBoxWidthPct",
        "RunTimelineStepConfig.MaxOverlayTextChars", "RunTimelineStepConfig.MaxOverlaySubtextChars", "RunTimelineStepConfig.MusicFadeInMs",
        "RunTimelineStepConfig.MusicFadeOutMs", "RunTimelineStepConfig.MusicBedQuietDb", "RunTimelineStepConfig.MusicBedBalancedDb",
        "RunTimelineStepConfig.MusicBedFeatureDb", "RunTimelineStepConfig.MusicDuckLightDb", "RunTimelineStepConfig.MusicDuckNormalDb",
        "RunTimelineStepConfig.MusicDuckHeavyDb", "RunTimelineStepConfig.MusicDuckRampMs", "RunTimelineStepConfig.MinMusicLiftWindowMs",
        "RunTimelineStepConfig.MaxMusicLiftWindows", "RunTimelineStepConfig.MusicLiftMergeMs", "RunTimelineStepConfig.ProgramFadeInMs",
        "RunTimelineStepConfig.ProgramFadeOutMs", "RunTimelineStepConfig.ProgramAudioFadeInMs", "RunTimelineStepConfig.ProgramAudioFadeOutMs",
        "RunTimelineStepConfig.AudioSeamRampMs", "RunTimelineStepConfig.SoftCutMs", "RunTimelineStepConfig.DissolveMs",
        "RunTimelineStepConfig.DipToBlackMs", "RunTimelineStepConfig.DipCutMs", "RunTimelineStepConfig.MaxTransitionMs",
        "RunTimelineStepConfig.MaxTransitionRatioPct", "RunTimelineStepConfig.MaxTransitionSegments", "RunTimelineStepConfig.SectionBreakGapMs",
        "RunTimelineStepConfig.MaxInserts", "RunTimelineStepConfig.MaxInsertExprKeyframes", "RunTimelineStepConfig.MaxInsertMeshCells",
        "RunTimelineStepConfig.MaxSfxCues", "RunTimelineStepConfig.SfxSubtleDb", "RunTimelineStepConfig.SfxNormalDb",
        "RunTimelineStepConfig.SfxStrongDb", "RunTimelineStepConfig.SfxLeadMs", "RunTimelineStepConfig.SfxLagMs",
        "RunTimelineStepConfig.SfxFadeOutMs", "RunTimelineStepConfig.MaxGeneratedClips", "RunTimelineStepConfig.CaptionFontSizePct",
        "RunTimelineStepConfig.CaptionMaxCharsPerCue", "RunTimelineStepConfig.MaxCaptionCues", "RunTimelineStepConfig.VoiceoverDuckDb",
        "RunTimelineStepConfig.VoiceoverDuckRampMs", "RunTimelineStepConfig.MaxSeamBridgeMs", "RunTimelineStepConfig.TargetDurationSec",
        "RunTimelineStepConfig.InsertAudioGainDb", "RunTimelineStepConfig.SourceFits", "RunTimelineStepConfig.MaxMediaOverlays",
        "RunTimelineStepConfig.SourceInputProfiles", "RunTimelineStepConfig.VideoBitrateKbps", "RunTimelineStepConfig.MaxMotionCues",
        "SilencePolicy.MinSilenceMs", "SilencePolicy.PadMs", "SilencePolicy.MaxGapMs",
        "FollowSubjectRequest.SourceIndex", "VideoMediaOverlay.OpacityPercent", "VideoReframe.SourceIndex",
        "VideoInsertContentAssignment.SourceIndex", "VideoAnalyzeStepConfig.Version", "VideoAnalyzeStepConfig.MinSilenceMs",
        "VideoAnalyzeStepConfig.MaxAsrChunkBytes", "VideoAnalyzeStepConfig.MaxDurationSeconds", "VideoAnalyzeStepConfig.MaxOutputChars",
        "VideoAnalyzeStepConfig.MaxViewSegments", "VideoAnalyzeStepConfig.MaxSegmentTextChars", "VideoAnalyzeStepConfig.VisualGridWidth",
        "VideoAnalyzeStepConfig.VisualGridHeight", "VideoAnalyzeStepConfig.MaxVisualSampleFrames", "VideoAnalyzeStepConfig.MinStillWindowMs",
        "VideoAnalyzeStepConfig.MaxStillWindowsPerShot", "VideoAnalyzeStepConfig.DuplicateWindowShots", "VideoAnalyzeStepConfig.MaxViewDuplicateGroups",
        "VideoAnalyzeStepConfig.MaxCaptionedShots", "VideoAnalyzeStepConfig.KeyframeMaxWidth", "VideoAnalyzeStepConfig.VisionTimeoutSeconds",
        "VideoAnalyzeStepConfig.MaxCaptionChars", "VideoAnalyzeStepConfig.MaxPlacementsPerShot", "VideoAnalyzeStepConfig.MaxPlacements",
        "VideoAnalyzeStepConfig.MaxTimeSlicesPerRegion", "VideoAnalyzeStepConfig.MaxMusicTracks", "VideoAnalyzeStepConfig.MaxViewLookGroups",
        "VideoAnalyzeStepConfig.KeyframesPerShot", "VideoAnalyzeStepConfig.MaxSharpnessShots", "VideoAnalyzeStepConfig.InsertGridWidth",
        "VideoAnalyzeStepConfig.InsertGridHeight", "VideoAnalyzeStepConfig.MaxInsertSampleFrames", "VideoAnalyzeStepConfig.MaxInsertRegions",
        "VideoAnalyzeStepConfig.MaxInsertPlatesPerFrame", "VideoAnalyzeStepConfig.MaxSfxClips", "VideoAnalyzeStepConfig.ObjectTrackMaxSide",
        "VideoAnalyzeStepConfig.MaxObjectDetectFrames", "VideoAnalyzeStepConfig.MaxObjectTracks", "VideoAnalyzeStepConfig.MinShotMs",
        "VideoAnalyzeStepConfig.MaxSubjectShots", "VideoAnalyzeStepConfig.MaxBeatAnalyzedTracks", "VideoAnalyzeStepConfig.MaxSubShotsPerShot",
        "VideoAnalyzeStepConfig.MaxSegmentationSeconds", "VideoAnalyzeStepConfig.MaxSegmentationObjects", "VideoAnalyzeStepConfig.SegmentationTimeoutSeconds",
        "VideoAnalyzeStepConfig.MaxOverlayWindows", "VideoAnalyzeStepConfig.MaxOverlayMedia", "VideoAnalyzeStepConfig.SourceInputProfiles",
        "VideoAnalyzeStepConfig.MaxEvents", "VideoAnalyzeStepConfig.MaxDescribedEvents", "VideoAnalyzeExpectation.MinShots",
        "VideoAnalyzeExpectation.MinTranscriptSegments", "VideoAnalyzeExpectation.MinShotsWithVisuals", "TimelineRenderStepConfig.Version",
        "TimelineRenderStepConfig.Revision", "TimelineRenderEncodeSettings.Width", "TimelineRenderEncodeSettings.Height",
        "TimelineRenderEncodeSettings.Crf", "TimelineRenderEncodeSettings.AudioBitrateKbps", "TimelineRenderEncodeSettings.VideoBitrateKbps",
        "ThumbnailGenerateStepConfig.Version", "ThumbnailGenerateStepConfig.SourceIndex", "ThumbnailGenerateStepConfig.Width",
        "ThumbnailGenerateStepConfig.Height", "ThumbnailGenerateStepConfig.JpegQuality", "ThumbnailGenerateStepConfig.MaxCandidates",
        "ThumbnailGenerateStepConfig.OverlayFontSizePct", "ThumbnailGenerateStepConfig.MaxOverlayChars", "IRoomStepConfig.Rounds",
        "IRoomStepConfig.ClampedMaxTurns", "IRoomStepConfig.MinConvergenceRounds", "IRoomStepConfig.MaxTurnTokens",
        "IRoomStepConfig.MaxHistoryChars", "IRoomStepConfig.RoomTimeoutSeconds", "IRoomStepConfig.MaxSynthesisAttempts",
        "ReviewLoopStepConfig.Version", "ReviewLoopStepConfig.TimeoutSeconds", "ReviewLoopStepConfig.ClampedTimeoutSeconds",
        "VisualCheckConfig.Frames", "VisualCheckConfig.FailScoreCap", "VisualCheckConfig.MaxExtraRounds",
        "VisualCheckConfig.MaxFramesPerRound", "VisualCheckConfig.ClampedExtraRounds", "VisualCheckConfig.ClampedFramesPerRound",
        "VisualCheckConfig.ClampedFrames", "VisualCheckConfig.ClampedFailScoreCap", "ImageGenerateStepConfig.Variations",
        "ImageGenerateStepConfig.Width", "ImageGenerateStepConfig.Height", "ImageGenerateStepConfig.OutputWidth",
        "ImageGenerateStepConfig.OutputHeight", "ImageGenerateStepConfig.ImageCount", "ImageGenerateStepConfig.BriefFileCap",
        "GraphicsRoomStepConfig.Version", "GraphicsRoomStepConfig.Rounds", "GraphicsRoomStepConfig.MaxTurns",
        "GraphicsRoomStepConfig.MinConvergenceRounds", "GraphicsRoomStepConfig.MaxTurnTokens", "GraphicsRoomStepConfig.MaxHistoryChars",
        "GraphicsRoomStepConfig.RoomTimeoutSeconds", "GraphicsRoomStepConfig.MaxSynthesisAttempts", "GraphicsRoomStepConfig.ClampedMaxTurns",
        "ExtractStepConfig.Version", "ExtractStepConfig.Take", "ExtractStepConfig.Skip",
        "ExtractStepConfig.MaxCharsPerFile", "ExtractStepConfig.MaxOutputChars", "ExtractExpectation.MinItems",
        "ExtractExpectation.MaxItems", "ExtractFrameStepConfig.MaxLongSide", "EditRoomStepConfig.Version",
        "EditRoomStepConfig.Rounds", "EditRoomStepConfig.MaxTurns", "EditRoomStepConfig.MinConvergenceRounds",
        "EditRoomStepConfig.MaxTurnTokens", "EditRoomStepConfig.MaxHistoryChars", "EditRoomStepConfig.RoomTimeoutSeconds",
        "EditRoomStepConfig.MaxSynthesisAttempts", "EditRoomStepConfig.ClampedMaxTurns", "DesignSystemStepConfig.Version",
        "DesignSystemParseOptions.MaxFiles", "DesignSystemParseOptions.MaxBytesPerFile", "DesignSystemParseOptions.MaxTotalBytes",
        "DailiesRoomStepConfig.Version", "DailiesRoomStepConfig.Rounds", "DailiesRoomStepConfig.MaxTurns",
        "DailiesRoomStepConfig.MinConvergenceRounds", "DailiesRoomStepConfig.MaxTurnTokens", "DailiesRoomStepConfig.MaxHistoryChars",
        "DailiesRoomStepConfig.RoomTimeoutSeconds", "DailiesRoomStepConfig.MaxSynthesisAttempts", "DailiesRoomStepConfig.ClampedMaxTurns",
        "ConditionalStepConfig.Version", "ConditionalStepConfig.TimeoutSeconds", "ConditionalStepConfig.ClampedTimeoutSeconds",
        "ColorGradeRoomStepConfig.Version", "ColorGradeRoomStepConfig.Rounds", "ColorGradeRoomStepConfig.MaxTurns",
        "ColorGradeRoomStepConfig.MinConvergenceRounds", "ColorGradeRoomStepConfig.MaxTurnTokens", "ColorGradeRoomStepConfig.MaxHistoryChars",
        "ColorGradeRoomStepConfig.RoomTimeoutSeconds", "ColorGradeRoomStepConfig.MaxSynthesisAttempts", "ColorGradeRoomStepConfig.ClampedMaxTurns",
        "AudioGenerateStepConfig.Takes", "AudioCleanupStepConfig.MaxSourceMinutes",
    };

    [Fact]
    public void Every_numeric_config_member_is_either_a_listed_step_order_or_named_as_not_one()
    {
        List<string> unclassified = [];
        int numeric = 0;
        foreach (Type type in ConfigTypes())
        {
            foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!HoldsInts(p.PropertyType))
                    continue;
                numeric++;
                bool list = p.PropertyType != typeof(int) && p.PropertyType != typeof(int?);
                bool listed = list
                    ? StepRenumbering.OrderListMembers.Contains(p.Name) || StepRenumbering.OrderKeyedMembers.Contains(p.Name)
                    : StepRenumbering.OrderMembers.Contains(p.Name);
                if (!listed && !NotStepOrders.Contains($"{type.Name}.{p.Name}"))
                    unclassified.Add($"{type.Name}.{p.Name}");
            }
        }

        numeric.Should().BeGreaterThan(50);
        unclassified.Should().BeEmpty("a numeric config member must be listed in StepRenumbering (it holds a step order) or in NotStepOrders (it does not)");
    }

    [Fact]
    public void No_member_is_both_a_listed_step_order_and_named_as_not_one() =>
        NotStepOrders.Where(n => StepRenumbering.OrderMembers.Concat(StepRenumbering.OrderListMembers).Concat(StepRenumbering.OrderKeyedMembers).Contains(n[(n.IndexOf('.') + 1)..], StringComparer.OrdinalIgnoreCase)).Should().BeEmpty();

    [Fact]
    public void Every_listed_member_exists_on_some_config_so_the_lists_do_not_rot()
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (Type type in ConfigTypes())
            names.UnionWith(type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name));
        StepRenumbering.OrderMembers.Concat(StepRenumbering.OrderListMembers).Concat(StepRenumbering.OrderKeyedMembers).Where(m => !names.Contains(m)).Should().BeEmpty();
    }

    [Fact]
    public void Every_step_order_key_in_a_shipped_recipes_config_is_in_the_renumbering_lists()
    {
        List<string> unknown = [];
        foreach (WorkflowTemplateDefinition template in ShippedRecipes())
        {
            foreach (WorkflowStep step in RecipeSteps.Of(template))
            {
                foreach ((string name, string? json) in RecipeSteps.Columns(step))
                {
                    if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{') || !name.EndsWith("Json", StringComparison.Ordinal))
                        continue;
                    JsonNode? root;
                    try { root = JsonNode.Parse(json); } catch (JsonException) { continue; }
                    List<string> keys = [];
                    CollectKeys(root, keys);
                    unknown.AddRange(keys.Where(k => k.Contains("steporder", StringComparison.OrdinalIgnoreCase)
                        && !StepRenumbering.OrderMembers.Contains(k) && !StepRenumbering.OrderListMembers.Contains(k)).Select(k => $"{template.Key}:{name}:{k}"));
                }
            }
        }

        unknown.Distinct().Should().BeEmpty();
    }

    private static void CollectKeys(JsonNode? node, List<string> keys)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (KeyValuePair<string, JsonNode?> p in o)
                {
                    keys.Add(p.Key);
                    CollectKeys(p.Value, keys);
                }

                break;
            case JsonArray a:
                foreach (JsonNode? x in a)
                    CollectKeys(x, keys);
                break;
        }
    }

    [Fact]
    public void Every_text_column_of_a_step_is_either_walked_or_named_as_holding_no_orders()
    {
        string[] columns = [.. typeof(WorkflowStep).GetProperties().Where(p => p.PropertyType == typeof(string) && p.Name.EndsWith("Json", StringComparison.Ordinal)).Select(p => p.Name)];
        columns.Except(StepRenumbering.WalkedColumns).Except(StepRenumbering.ColumnsWithoutOrders).Should().BeEmpty("a new JSON column must be walked or named as order-free");
        StepRenumbering.WalkedColumns.Should().OnlyContain(c => typeof(WorkflowStep).GetProperty(c) != null);
    }

    // ---- Apply on languages ----

    private static (NewEngine.Assessment Assessment, List<WorkflowStep> Run, List<WorkflowStep> Before) Applied(Action<List<WorkflowStep>>? edit = null)
    {
        List<WorkflowStep> run = RecipeSteps.Of(VideoAppTemplates.LanguagesKey);
        edit?.Invoke(run);
        List<WorkflowStep> before = [.. run.Select(Copy)];
        NewEngine.Assessment assessment = NewEngine.Assess(VideoAppTemplates.LanguagesKey, run);
        if (assessment.EditionKey is not null)
            NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();
        return (assessment, run, before);
    }

    private static WorkflowStep Copy(WorkflowStep s)
    {
        WorkflowStep c = new();
        foreach (PropertyInfo p in typeof(WorkflowStep).GetProperties().Where(p => p.CanWrite && p.PropertyType.Namespace != "System.Collections.Generic"
            && !typeof(IEnumerable).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(string)))
        {
            if (p.CanWrite && p.PropertyType != typeof(WorkflowDefinition) && p.PropertyType != typeof(AgentDefinition))
                p.SetValue(c, p.GetValue(s));
        }

        return c;
    }

    private static WorkflowStep ByLabel(IEnumerable<WorkflowStep> steps, string label) => steps.Single(s => s.Label == label);

    /// <summary>
    /// The steps one run visits, as the engine walks them: a Conditional with no expression takes its true branch, the others take what
    /// <paramref name="decide"/> says by label; "end" finishes the run; a review passes.
    /// </summary>
    private static List<WorkflowStep> Walk(IReadOnlyList<WorkflowStep> steps, Func<string, bool> decide, int reviewLoops = 0)
    {
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        List<WorkflowStep> visited = [];
        int i = 0, loops = reviewLoops;
        while (i < ordered.Count)
        {
            WorkflowStep s = ordered[i];
            visited.Add(s);
            if (visited.Count > 200)
                throw new InvalidOperationException("a run that never ends");
            if (s.StepType == StepType.Conditional)
            {
                bool value = string.IsNullOrWhiteSpace(s.ConditionExpression) || decide(s.Label!);
                string? branch = value ? s.TrueBranchStepOrder : s.FalseBranchStepOrder;
                if (string.Equals(branch, "end", StringComparison.OrdinalIgnoreCase))
                    break;
                i = int.TryParse(branch, out int order) && ordered.FindIndex(x => x.StepOrder == order) is var at and >= 0 ? at : i + 1;
            }
            else if (s.StepType == StepType.ReviewLoop && loops-- > 0)
            {
                i = ordered.FindIndex(x => x.StepOrder == s.LoopTargetStepOrder);
            }
            else
            {
                i++;
            }
        }

        return visited;
    }

    private static readonly (string Name, bool Dub, bool Translate, string Compile)[] Branches =
    [
        ("plain subtitles", false, false, "Burn in the subtitles"),
        ("translated subtitles", false, true, "Burn in the translated subtitles"),
        ("dub", true, false, "Compile the dubbed video"),
    ];

    [Fact]
    public void Languages_is_covered_and_applying_it_adds_three_renders_one_directly_after_each_compile()
    {
        NewEngine.CoveredKeys.Should().Contain(VideoAppTemplates.LanguagesKey);
        (NewEngine.Assessment assessment, List<WorkflowStep> run, List<WorkflowStep> before) = Applied();

        assessment.UnreadableConfig.Should().BeFalse();
        assessment.EditionKey.Should().Be(VideoAppTemplates.LanguagesKey);
        run.Should().HaveCount(before.Count + 3 + run.Count(s => RenderPlanStep.Is(s)));
        run.Select(s => s.StepOrder).Should().Equal(Enumerable.Range(1, run.Count));
        for (int i = 0; i < run.Count; i++)
        {
            if (RenderPlanStep.Is(run[i]))
                run[i + 1].StepType.Should().Be(StepType.TimelineRender, "the render is directly after its compile");
        }

        run.Count(s => s.StepType == StepType.TimelineRender).Should().Be(3);
        NewEngine.RunsOnNewEngine(run).Should().BeTrue();
        run.Where(s => RenderPlanStep.Is(s)).Should().OnlyContain(s => JsonNode.Parse(s.PlanConfigJson!)!["shadowOnly"]!.GetValue<bool>());
        run.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        RecipeSteps.LegacyByKey(VideoAppTemplates.LanguagesKey)!.Steps.Should().OnlyContain(s => s.StepType != StepType.TimelineRender, "the catalogue recipe is never edited");
    }

    [Fact]
    public void Each_branch_of_a_languages_run_reaches_exactly_one_compile_and_the_render_directly_after_it()
    {
        (_, List<WorkflowStep> run, _) = Applied();
        foreach ((string name, bool dub, bool translate, string compileLabel) in Branches)
        {
            List<WorkflowStep> path = Walk(run, label => label == "Dub?" ? dub : translate);

            path.Where(s => RenderPlanStep.Is(s)).Select(s => s.Label).Should().Equal([compileLabel], name);
            WorkflowStep compile = path.Single(s => RenderPlanStep.Is(s));
            List<WorkflowStep> renders = [.. path.Where(s => s.StepType == StepType.TimelineRender)];
            renders.Should().HaveCount(1, name);
            renders[0].StepOrder.Should().Be(compile.StepOrder + 1, $"{name}: the render of this branch's own compile");
            path.IndexOf(renders[0]).Should().Be(path.IndexOf(compile) + 1, name);
            JsonNode.Parse(renders[0].TimelineRenderConfigJson!)!["useRunTimeline"]!.GetValue<bool>().Should().BeTrue();
            JsonNode.Parse(renders[0].TimelineRenderConfigJson!)!["captions"]?.GetValue<string>().Should().Be(dub ? null : "Both", name);
        }
    }

    [Fact]
    public void The_dub_review_loops_back_over_the_compile_and_its_render_and_reads_the_renders_film()
    {
        (_, List<WorkflowStep> run, _) = Applied();
        WorkflowStep review = run.Single(s => s.StepType == StepType.ReviewLoop);
        WorkflowStep story = ByLabel(run, "Decide which spans to keep");
        WorkflowStep compile = ByLabel(run, "Compile the dubbed video");
        WorkflowStep render = run.Single(s => s.StepOrder == compile.StepOrder + 1);

        review.LoopTargetStepOrder.Should().Be(story.StepOrder, "the loop still goes back to the story step");
        review.StepOrder.Should().Be(render.StepOrder + 1, "the render is the step right before the review, so the review reads its film");
        render.StepType.Should().Be(StepType.TimelineRender);

        List<WorkflowStep> twice = Walk(run, label => label == "Dub?", reviewLoops: 1);
        twice.Count(s => s.Id == compile.Id).Should().Be(2, "a loop-back runs the compile again");
        twice.Count(s => s.Id == render.Id).Should().Be(2, "and renders it again");
        twice.Count(s => s.Id == review.Id).Should().Be(2);
        for (int i = 0; i < twice.Count; i++)
        {
            if (twice[i].Id == compile.Id)
                twice[i + 1].Id.Should().Be(render.Id);
            if (twice[i].Id == review.Id)
                twice[i - 1].Id.Should().Be(render.Id, "the review always follows the render of this pass");
        }
    }

    [Fact]
    public void Applying_changes_nothing_a_run_already_had_except_the_references_the_new_steps_move_and_the_compiles_shadow_flags()
    {
        (_, List<WorkflowStep> run, List<WorkflowStep> before) = Applied(r =>
        {
            // Settings an edition must never bring in: generation and egress settings on the run's own steps, and the run's own agent and model.
            ByLabel(r, "Speak the dub").VoiceoverConfigJson = """{"source":{"kind":"NarrationPlan","narrationWriterStepOrder":9},"allowMediaEgress":true,"model":"run-own"}""";
            ByLabel(r, "Listen to the video").VideoAnalyzeConfigJson = """{"version":1,"egress":"run-own","source":{"kind":"ProjectFile"}}""";
            ByLabel(r, "Translate what is said into the other language").VideoGenerateConfigJson = """{"model":"run-own-model","prompt":"mine"}""";
        });

        static JsonNode? Strip(JsonNode? node, bool shadow)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (string key in o.Select(p => p.Key).ToList())
                    {
                        if (IsOrderKey(key) || IsOrderListKey(key) || (shadow && key is "shadowTimeline" or "shadowOnly"))
                            o.Remove(key);
                        else
                            Strip(o[key], shadow);
                    }

                    break;
                case JsonArray a:
                    foreach (JsonNode? x in a)
                        Strip(x, shadow);
                    break;
            }

            return node;
        }

        string Normal(WorkflowStep s)
        {
            List<string> parts = [];
            foreach (PropertyInfo p in typeof(WorkflowStep).GetProperties().Where(p => p.CanWrite && p.Name != nameof(WorkflowStep.StepOrder)
                && p.Name is not (nameof(WorkflowStep.LoopTargetStepOrder) or nameof(WorkflowStep.TrueBranchStepOrder) or nameof(WorkflowStep.FalseBranchStepOrder) or nameof(WorkflowStep.SelectedPriorStepOrdersJson))
                && p.PropertyType != typeof(WorkflowDefinition) && p.PropertyType != typeof(AgentDefinition) && !typeof(ICollection<WorkflowStepResult>).IsAssignableFrom(p.PropertyType)))
            {
                object? value = p.Name == nameof(WorkflowStep.StepType) ? (RenderPlanStep.Is(s) ? StepType.VideoCompile : s.StepType) : p.GetValue(s);
                if (value is string text && p.Name.EndsWith("Json", StringComparison.Ordinal) && text.TrimStart().StartsWith('{'))
                    value = Strip(JsonNode.Parse(text), NewEngine.IsStoredCompile(s))?.ToJsonString();
                parts.Add($"{p.Name}={value}");
            }

            return string.Join("|", parts);
        }

        foreach (WorkflowStep original in before)
        {
            WorkflowStep now = run.Single(s => s.Id == original.Id);
            Normal(now).Should().Be(Normal(original), $"{original.Label}: nothing but references and shadow flags may differ");
        }

        run.Where(s => before.All(b => b.Id != s.Id)).Should().OnlyContain(s => s.StepType == StepType.TimelineRender || s.StepType == StepType.ResolveRunTimeline, "the only new steps are the renders and the resolve steps before the compiles");
        // The run's own settings survive on the steps that were the run's.
        ByLabel(run, "Speak the dub").VoiceoverConfigJson.Should().Contain("run-own").And.Contain("allowMediaEgress");
        ByLabel(run, "Translate what is said into the other language").VideoGenerateConfigJson.Should().Be("""{"model":"run-own-model","prompt":"mine"}""");
        // The renders carry the edition's render settings and nothing else of the edition.
        foreach (WorkflowStep render in run.Where(s => s.StepType == StepType.TimelineRender))
        {
            render.PlanConfigJson.Should().BeNull();
            render.VoiceoverConfigJson.Should().BeNull();
            render.VideoGenerateConfigJson.Should().BeNull();
        }
    }

    private static string Record(WorkflowStep s) => string.Join("|", typeof(WorkflowStep).GetProperties()
        .Where(p => p.CanWrite && p.Name != nameof(WorkflowStep.Id) && p.PropertyType != typeof(WorkflowDefinition) && p.PropertyType != typeof(AgentDefinition)
            && !typeof(ICollection<WorkflowStepResult>).IsAssignableFrom(p.PropertyType))
        .Select(p => $"{p.Name}={p.GetValue(s)}"));

    // ---- an edited recipe is judged by what it now is ----

    [Fact]
    public void An_edited_languages_recipe_with_another_film_step_converts_through_its_own_compiles()
    {
        (NewEngine.Assessment assessment, List<WorkflowStep> run, _) = Applied(r => r.Add(new WorkflowStep { StepOrder = 99, StepType = StepType.EditRoom, WorkflowDefinitionId = r[0].WorkflowDefinitionId }));

        assessment.UnreadableConfig.Should().BeFalse();
        assessment.Custom.Should().BeTrue();
        run.Should().Contain(s => s.StepType == StepType.EditRoom, "a room stays a decision source");
        run.Count(s => s.StepType == StepType.TimelineRender).Should().Be(run.Count(s => RenderPlanStep.Is(s)));
    }

    [Fact]
    public void An_edited_languages_recipe_where_two_compiles_can_run_one_after_the_other_converts_with_a_render_scoped_to_each()
    {
        List<WorkflowStep> edited = RecipeSteps.Of(VideoAppTemplates.LanguagesKey);
        edited.First(s => s.StepType == StepType.Conditional && s.TrueBranchStepOrder == "end").TrueBranchStepOrder = null;

        NewEngine.Assessment assessment = NewEngine.Assess(VideoAppTemplates.LanguagesKey, edited);

        assessment.UnreadableConfig.Should().BeFalse();
        NewEngine.CheckStart(false, VideoAppTemplates.LanguagesKey, edited).Should().BeNull();
        NewEngine.Apply(assessment, edited, Guid.NewGuid()).Should().BeTrue();
        edited.Where(s => s.StepType == StepType.TimelineRender).Should().OnlyContain(s => JsonNode.Parse(s.TimelineRenderConfigJson!)!["scopeStepIds"] != null);
    }

    [Fact]
    public void An_edited_languages_recipe_with_a_branch_that_jumps_over_a_compiles_render_converts_and_the_jump_skips_the_pair()
    {
        List<WorkflowStep> edited = RecipeSteps.Of(VideoAppTemplates.LanguagesKey);
        WorkflowStep plain = ByLabel(edited, "Burn in the subtitles");
        ByLabel(edited, "Translate?").FalseBranchStepOrder = (plain.StepOrder + 1).ToString();

        NewEngine.Assessment assessment = NewEngine.Assess(VideoAppTemplates.LanguagesKey, edited);

        assessment.UnreadableConfig.Should().BeFalse();
        NewEngine.Apply(assessment, edited, Guid.NewGuid()).Should().BeTrue();
        WorkflowStep convertedPlain = ByLabel(edited, "Burn in the subtitles");
        WorkflowStep jump = ByLabel(edited, "Translate?");
        int target = int.Parse(jump.FalseBranchStepOrder!);
        target.Should().Be(convertedPlain.StepOrder + 2, "the jump lands after the compile's render, exactly as it landed after the compile");
    }

    [Fact]
    public void A_shipped_languages_recipe_passes_the_start_check_with_the_switch_on_and_an_edit_that_keeps_its_shape_still_does()
    {
        List<WorkflowStep> run = RecipeSteps.Of(VideoAppTemplates.LanguagesKey);
        NewEngine.CheckStart(false, VideoAppTemplates.LanguagesKey, run).Should().BeNull();

        ByLabel(run, "Review edit quality").MinScore = 7;
        NewEngine.Assess(VideoAppTemplates.LanguagesKey, run).UnreadableConfig.Should().BeFalse();
    }

    // ---- the promo shadow write is for the promo chain only ----

    private static ReelBolt.WorkflowEngine.Execution.StepExecutionContext ContextOf(string key)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(key)!);
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        for (int i = 0; i < steps.Count; i++)
            steps[i].AgentDefinition = new AgentDefinition { AgentType = template.Steps[i].AgentType };
        return new ReelBolt.WorkflowEngine.Execution.StepExecutionContext
        {
            AllSteps = steps,
            Execution = new WorkflowExecution(),
            Step = steps[0],
            AccumulatedOutput = string.Empty,
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "test",
            StepOutputHistory = [],
            CancellationToken = System.Threading.CancellationToken.None
        };
    }

    [Theory]
    [InlineData("lean-context-promo", true)]
    [InlineData("quick-win-promo", true)]
    [InlineData("quick-win-promo-ds", true)]
    [InlineData("quick-win-promo-plates", true)]
    [InlineData("quick-win-promo-plates-ds", true)]
    [InlineData(VideoAppTemplates.LanguagesKey, false)]
    [InlineData("video-sound-effects", false)]
    [InlineData(VideoAppTemplates.EditMyVideoKey, false)]
    public void Only_the_promo_chain_has_a_promo_plan_to_record(string key, bool promo) =>
        ReelBolt.WorkflowEngine.Execution.PromoShadowTimelineWriter.IsPromoChain(ContextOf(key)).Should().Be(promo, key);

    // ---- Apply refuses what Assess refuses; an edited promo without its scriptwriter or author ----

    [Fact]
    public void Applying_an_assessment_to_steps_that_lost_a_compile_is_refused_and_changes_nothing()
    {
        List<WorkflowStep> edited = RecipeSteps.Of(VideoAppTemplates.LanguagesKey);
        edited.Remove(ByLabel(edited, "Burn in the subtitles"));
        List<string> before = [.. edited.Select(Record)];
        NewEngine.Assessment shipped = NewEngine.Assess(VideoAppTemplates.LanguagesKey, RecipeSteps.Of(VideoAppTemplates.LanguagesKey));

        Action apply = () => NewEngine.Apply(shipped, edited, Guid.NewGuid());

        apply.Should().Throw<NewEngineNotSupportedException>().Which.Code.Should().Be(NewEngine.RecipeShapeCode);
        edited.Select(Record).Should().Equal(before, "nothing was shadowed or inserted");
    }

    private static Dictionary<Guid, AgentType> AgentsOf(WorkflowTemplateDefinition template, List<WorkflowStep> steps) =>
        steps.Select((s, i) => (s.AgentDefinitionId, template.Steps[i].AgentType)).ToDictionary(x => x.AgentDefinitionId, x => x.AgentType);

    [Theory]
    [InlineData("lean-context-promo", AgentType.ScriptwriterAgent)]
    [InlineData("lean-context-promo", AgentType.AuthorAgent)]
    [InlineData("quick-win-promo", AgentType.ScriptwriterAgent)]
    [InlineData("quick-win-promo-plates", AgentType.AuthorAgent)]
    public void An_edited_covered_promo_without_its_scriptwriter_or_author_is_refused_naming_the_missing_step(string key, AgentType missing)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(key)!);
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        Dictionary<Guid, AgentType> agents = AgentsOf(template, steps);

        NewEngine.Assess(key, steps, agents).UnreadableConfig.Should().BeFalse("the shipped promo has both");

        foreach (WorkflowStep step in steps.Where(s => agents[s.AgentDefinitionId] == missing))
            agents[step.AgentDefinitionId] = AgentType.VideoTransform;
        NewEngine.Assessment refused = NewEngine.Assess(key, steps, agents);

        refused.EditionKey.Should().BeNull();
        refused.MissingPlanStep.Should().Be(missing == AgentType.ScriptwriterAgent ? "scriptwriter step" : "author step");
        NewEngine.CheckStart(false, key, steps, agents)!.Code.Should().Be(NewEngine.PlanMissingCode);
    }

    [Fact]
    public void A_recipe_that_is_not_a_promo_is_not_asked_for_a_scriptwriter_or_author()
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(VideoAppTemplates.LanguagesKey)!);
        List<WorkflowStep> steps = RecipeSteps.Of(template);

        NewEngine.Assess(VideoAppTemplates.LanguagesKey, steps, AgentsOf(template, steps)).UnreadableConfig.Should().BeFalse();
    }
}
