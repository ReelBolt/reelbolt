using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Wave-A acceptance tests for the generated-clip PLACEMENT TABLE in
/// <see cref="RunTimelinePlanner"/> (T-302): manifest resolution, the per-clip degrade
/// vocabulary, the Cutaway picture-only overlay, the ColdOpen/EndCard concat segments, the
/// <c>MaxGeneratedClips</c> cap, and the load-bearing byte-identity guarantee that
/// <c>EnableGeneratedClips = false</c> (the default) changes nothing at all.
/// </summary>
/// <remarks>
/// <para>
/// Self-contained on purpose: this file copies the small harness pieces it needs from
/// <see cref="RunTimelinePlannerTests"/> (artifact/decision/context construction, the
/// ffmpeg-argv capture, the media-probe stub) rather than editing that file, which this ticket's
/// <c>files:</c> list does not include. One addition is genuinely required and is why the harness
/// could not simply be reused verbatim: <see cref="GeneratedClipNormalizer"/> probes each
/// downloaded clip through <see cref="IVideoToolRunner.RunFfprobeAsync"/>, which the older harness
/// never stubs.
/// </para>
/// <para>
/// No real ffmpeg runs and no network is touched: every ffmpeg/ffprobe call goes through a Moq
/// <see cref="IVideoToolRunner"/>, every media probe through a Moq <see cref="IMediaProbe"/>, and
/// every byte the executor "downloads" comes from an in-test string.
/// </para>
/// </remarks>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class RunTimelineGeneratedClipsTests
{
    private const string ProjectFileStorageRoot = "video-compile-generated-clips-tests";

    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid ExecutionId = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly Guid CompileStepId = Guid.Parse("13572468-1357-2468-1357-246811111111");

    private const string AnalysisKey = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";
    private const string SourceVideoKey = "projects/p/outputFiles/e/render.mp4";
    private const string ManifestKey = "projects/p/agentFiles/video-analysis/e/step-3-generated-clips.json";
    private const string EdlKey = "projects/p/agentFiles/video-analysis/e/step-4-edl.json";

    private const int CompileStepOrder = 4;
    private const int ManifestStepOrder = 3;

    /// <summary>Wave C: where a dailies room's TakeSelectionOutput sits in history when a test supplies one.</summary>
    private const int TakeSelectionStepOrder = 5;

    /// <summary>A generated clip key under THIS project's own generated root — the only prefix the ScreenContent route composites.</summary>
    private static string OwnGeneratedKey(int ordinal) => $"projects/{ProjectId}/agentFiles/generated/{ExecutionId}/step-3-v{ordinal}.mp4";

    /// <summary>
    /// Wave C: the exact single-source <c>-filter_complex</c> this fixture's EnableGeneratedClips=false
    /// compile emits — pinned as a literal, independently of the code that produces it, exactly like
    /// <c>VoiceoverBackwardCompatibilityTests.PreVoiceoverFilterGraph</c>. The differential
    /// assertions in the byte-identity test prove "same as without the ref"; this proves "same as
    /// before the feature existed", which a differential test cannot (both sides could drift together).
    /// </summary>
    private const string PreGeneratedClipsFilterGraph =
        "[0:v]fps=30/1:start_time=0,tpad=stop=-1:stop_mode=clone,trim=end=20.066667,select='gte(t,0)*lt(t,20)',setpts=N/FRAME_RATE/TB[vout];" +
        "[0:a]aselect='gte(t,0)*lt(t,20)',asetpts=N/SR/TB[aout]";

    private static string ClipKey(int ordinal) => $"projects/p/agentFiles/generated/e/step-3-v{ordinal}.mp4";

    // ==========================================================================================
    // (1) Byte identity: EnableGeneratedClips = false is the untouched pre-wave compile path
    // ==========================================================================================

    // ==========================================================================================
    // (7) Wave C: the dailies room's take selection
    // ==========================================================================================

    private static string TakeSelectionJson(params string[] takeIds) =>
        JsonSerializer.Serialize(new
        {
            selected = takeIds.Select(id => new { takeId = id, reason = "test" }),
            planRationale = "test"
        });

    private static JsonObject Take(string clipId, int shotIndex, int take, string anchor, int ordinal) =>
        Clip(clipId, purpose: "Cutaway", status: "succeeded", storageKey: ClipKey(ordinal), anchor: anchor) is var c
            ? Mutate(c, o => { o["shotIndex"] = shotIndex; o["take"] = take; })
            : throw new InvalidOperationException();

    private static JsonObject Mutate(JsonObject o, Action<JsonObject> edit)
    {
        edit(o);
        return o;
    }

    [Fact]
    public async Task TakeSelection_places_only_the_chosen_take_of_a_shot_and_the_first_delivered_take_of_an_unselected_shot()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)],
            offeredIds: ["s0", "s1"]);
        string decisionJson = BuildDecisionJson(("s0", "s1", "keep"));

        // Shot 1 (v1t1/v1t2) anchors s0, shot 2 (v2t1/v2t2) anchors s1. The room picked v1t2 and
        // left shot 2 unselected.
        string manifest = ManifestJson(
            Take("v1t1", 0, 1, "s0", 1),
            Take("v1t2", 0, 2, "s0", 2),
            Take("v2t1", 1, 1, "s1", 3),
            Take("v2t2", 1, 2, "s1", 4));

        var run = new RunResult();
        await RunCompileAsync(
            artifact, decisionJson, manifest,
            cfg => WithGeneratedClips()(cfg) with { TakeSelection = new ExtractInputRef(ExtractInputSource.Step, StepOrder: TakeSelectionStepOrder) },
            run, takeSelectionJson: TakeSelectionJson("v1t2"));

        run.Status.Should().Be(StepStatus.Completed, run.Result.ErrorDetails ?? run.OutputJson);

        JsonObject node = GeneratedClipsNode(run);
        node["appliedCount"]!.GetValue<int>().Should().Be(2, "one take per shot: the chosen v1t2 and shot 2's first delivered v2t1");
        node["cutawaysApplied"]!.GetValue<int>().Should().Be(2);

        node["dropped"]!.AsArray()
            .Select(d => (d!["clipId"]!.GetValue<string>(), d["reason"]!.GetValue<string>()))
            .Should().Equal(("v1t1", "take_not_selected"), ("v2t2", "take_not_selected"));

        JsonObject selection = (JsonObject)node["takeSelection"]!;
        selection["configured"]!.GetValue<bool>().Should().BeTrue();
        selection["applied"]!.GetValue<bool>().Should().BeTrue();
        selection["selectedTakeIds"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("v1t2");

        // The dropped takes were never fetched: only the two placed clips' keys appear anywhere in the argv.
        run.FfmpegInvocations.SelectMany(a => a).Should().NotContain(a => a.Contains("step-3-v1.mp4") || a.Contains("step-3-v4.mp4"));
    }

    [Fact]
    public async Task An_unresolvable_TakeSelection_degrades_to_no_filter_and_says_so_on_the_node()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)],
            offeredIds: ["s0", "s1"]);
        string decisionJson = BuildDecisionJson(("s0", "s1", "keep"));
        string manifest = ManifestJson(Take("v1t1", 0, 1, "s0", 1), Take("v1t2", 0, 2, "s0", 2));

        var run = new RunResult();
        await RunCompileAsync(
            artifact, decisionJson, manifest,
            // Step 9 exists nowhere in history.
            cfg => WithGeneratedClips()(cfg) with { TakeSelection = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 9) },
            run);

        run.Status.Should().Be(StepStatus.Completed);
        JsonObject node = GeneratedClipsNode(run);
        JsonObject selection = (JsonObject)node["takeSelection"]!;
        selection["applied"]!.GetValue<bool>().Should().BeFalse();
        selection["reason"]!.GetValue<string>().Should().Contain("TakeSelection");
        node["dropped"]!.AsArray().Should().NotContain(d => d!["reason"]!.GetValue<string>() == "take_not_selected",
            "with no usable selection every take flows exactly as it did before the feature");
    }

    [Fact]
    public async Task Without_a_TakeSelection_the_node_carries_no_takeSelection_key()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)],
            offeredIds: ["s0", "s1"]);
        string decisionJson = BuildDecisionJson(("s0", "s1", "keep"));

        var run = new RunResult();
        await RunCompileAsync(artifact, decisionJson, ManifestJson(Take("v1", 0, 1, "s0", 1)), WithGeneratedClips(), run);

        GeneratedClipsNode(run).ContainsKey("takeSelection").Should().BeFalse("absent, not null — the pre-wave-C node shape");
        GeneratedClipsNode(run).ContainsKey("screenContentRoutedToInserts").Should().BeFalse();
    }

    // ==========================================================================================
    // (8) Wave C: ScreenContent rides the tracked-insert path
    // ==========================================================================================

    private static VideoInsertRegionTrack ChromaPlate(string id, string shotId, double startSec, double endSec) => new(
        Id: id, ShotId: shotId, StartSec: startSec, EndSec: endSec,
        Keyframes:
        [
            new VideoInsertQuadKeyframe(startSec, 0.30, 0.20, 0.60, 0.22, 0.31, 0.70, 0.61, 0.72),
            new VideoInsertQuadKeyframe(endSec, 0.35, 0.20, 0.65, 0.22, 0.36, 0.70, 0.66, 0.72)
        ],
        Confidence: 0.9, MeanAreaRatio: 0.12, MeanAspectRatio: 0.6,
        MotionClass: "Slow", ColorName: "green");

    private static readonly Guid RegisteredGeneratedFileId = Guid.Parse("00000000-0000-4000-8000-0000000000c1");

    private static void ServeOwnGeneratedClips(Mock<IProjectFileWorkspace> workspace)
    {
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(
                It.IsAny<Guid>(), It.Is<string>(k => k.StartsWith($"projects/{ProjectId}/agentFiles/generated/", StringComparison.Ordinal)),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                File.WriteAllBytes(destPath, [0x0A, 0x0B, 0x0C]);
                return Task.CompletedTask;
            });
        workspace
            .Setup(w => w.RegisterStoredObjectAsync(
                It.IsAny<Guid>(), It.Is<string>(k => k.StartsWith($"projects/{ProjectId}/agentFiles/generated/", StringComparison.Ordinal)),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus summary,
                FileIndexingStatus indexing, CancellationToken _, string category) =>
                new ProjectWorkspaceFile(RegisteredGeneratedFileId, projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null));
    }

    [Fact]
    public void A_registered_generated_clip_is_kept_by_the_insert_carry_with_its_file_id()
    {
        ResolvedScreenInsert resolved = new(
            "r0", OwnGeneratedKey(1), 10, 20,
            [new InsertQuadFrame(0, 100, 100, 500, 100, 100, 400, 500, 400), new InsertQuadFrame(30, 120, 100, 520, 100, 120, 400, 520, 400)], 30, 1);
        JsonObject node = new()
        {
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentFileId"] = RegisteredGeneratedFileId.ToString() })
        };
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };

        AnchorInsert kept = RunTimelinePlanner.BuildKeptInserts(config, [resolved], node, 1920, 1080).Single();

        kept.ContentFileId.Should().Be(RegisteredGeneratedFileId);
    }

    [Fact]
    public async Task ScreenContent_with_no_offered_plate_at_its_anchor_degrades_with_no_insert_region_at_anchor()
    {
        // The only plate lives entirely inside s0; the clip anchors s1.
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)],
            offeredIds: ["s0", "s1"]) with
        {
            InsertRegions = [ChromaPlate("r0", "s0", 1.0, 5.0)],
            OfferedInsertRegionIds = ["r0"]
        };
        string decisionJson = BuildDecisionJson(("s0", "s1", "keep"));
        string manifest = ManifestJson(Clip("v1", purpose: "ScreenContent", status: "succeeded", storageKey: OwnGeneratedKey(1), anchor: "s1"));

        var run = new RunResult();
        await RunCompileAsync(
            artifact, decisionJson, manifest,
            cfg => WithGeneratedClips()(cfg) with { EnableInserts = true },
            run, configureWorkspace: ServeOwnGeneratedClips);

        run.Status.Should().Be(StepStatus.Completed);
        GeneratedClipsNode(run)["dropped"]!.AsArray()
            .Select(d => (d!["clipId"]!.GetValue<string>(), d["reason"]!.GetValue<string>()))
            .Should().Equal(("v1", "no_insert_region_at_anchor"));
        run.FfmpegInvocations.SelectMany(a => a).Should().NotContain(a => a.Contains("step-3-v1.mp4"), "a clip with nowhere to go is never fetched");
    }

    [Fact]
    public async Task ScreenContent_whose_key_is_outside_this_projects_generated_root_is_refused_before_any_fetch()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)],
            offeredIds: ["s0", "s1"]) with
        {
            InsertRegions = [ChromaPlate("r0", "s1", 12.0, 18.0)],
            OfferedInsertRegionIds = ["r0"]
        };
        string decisionJson = BuildDecisionJson(("s0", "s1", "keep"));
        // ClipKey() is "projects/p/..." — a DIFFERENT project's root — and the second is a traversal.
        string manifest = ManifestJson(
            Clip("v1", purpose: "ScreenContent", status: "succeeded", storageKey: ClipKey(1), anchor: "s1"),
            Clip("v2", purpose: "ScreenContent", status: "succeeded", storageKey: $"projects/{ProjectId}/agentFiles/generated/../../userFiles/x.mp4", anchor: "s1"));

        var run = new RunResult();
        await RunCompileAsync(
            artifact, decisionJson, manifest,
            cfg => WithGeneratedClips()(cfg) with { EnableInserts = true },
            run, configureWorkspace: ServeOwnGeneratedClips);

        run.Status.Should().Be(StepStatus.Completed);
        GeneratedClipsNode(run)["dropped"]!.AsArray()
            .Select(d => d!["reason"]!.GetValue<string>())
            .Should().Equal("clip_key_outside_generated_prefix", "clip_key_outside_generated_prefix");
        ((JsonObject)OutputSummary(run)["inserts"]!)["appliedInsertCount"]!.GetValue<int>().Should().Be(0);
    }

    // ==========================================================================================
    // (2) The wave's NOT-IN-THIS-WAVE vocabulary, and the per-clip degrade reasons
    // ==========================================================================================

    [Fact]
    public async Task A_deferred_purpose_is_never_silently_placed_as_a_cutaway_or_a_segment()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)],
            offeredIds: ["s0", "s1"]);
        string decisionJson = BuildDecisionJson(("s0", "s1", "keep"));

        // ScreenContent carries a perfectly valid anchor and a real storage key. If the placement
        // table fell through to "anything with an anchor is a cutaway", this clip would composite —
        // that is exactly the silent misplacement the wave forbids. Wave C routes it to the
        // tracked-insert path instead, which this config keeps OFF, so it must still touch nothing.
        string manifest = ManifestJson(
            Clip("v1", purpose: "ScreenContent", status: "succeeded", storageKey: ClipKey(1), anchor: "s1"));

        var baseline = new RunResult();
        await RunCompileAsync(artifact, decisionJson, ManifestJson(), WithGeneratedClips(), baseline);

        var run = new RunResult();
        await RunCompileAsync(artifact, decisionJson, manifest, WithGeneratedClips(), run);

        NormalizedInvocations(run).Should().BeEquivalentTo(
            NormalizedInvocations(baseline), o => o.WithStrictOrdering());

        string graph = run.FilterGraph!;
        graph.Should().NotContain("overlay=x=0:y=0", "a deferred purpose must never be composited as a cutaway");
        graph.Should().NotContain("[1:v]", "a deferred purpose must never reach the filtergraph at all");
        run.FfmpegInvocations.SelectMany(a => a).Should().NotContain(ClipKey(1));
    }

    // ==========================================================================================
    // (3) Cutaway: picture-only, over the anchor's OUTPUT window
    // ==========================================================================================

    [Fact]
    public async Task A_bridge_whose_anchor_the_whole_shot_fit_dropped_is_reported_unplaced_not_silently_cut()
    {
        // A 5 s target leaves only the 3 s opener, so s1 — the bridge's anchor — is not in the cut at all.
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 3.0), ("s1", 4.0, 8.0), ("s2", 9.0, 19.0)],
            offeredIds: ["s0", "s1", "s2"]);
        string decisionJson = BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep"), ("s2", "s2", "keep"));
        string manifest = ManifestJson(
            Clip("v1", purpose: "SeamBridge", status: "succeeded", storageKey: ClipKey(1), anchor: "s1"));

        var run = new RunResult();
        await RunCompileAsync(artifact, decisionJson, manifest, WithGeneratedClipsAndWholeShots(5), run);

        run.Status.Should().Be(StepStatus.Completed, because: run.OutputJson);

        JsonObject fitted = OutputSummary(run)["length"]!["fitted"]!.AsObject();
        fitted["achievedSec"]!.GetValue<double>().Should().Be(3);
        fitted["droppedSpans"]!.AsArray().Select(s => s!["index"]!.GetValue<int>()).Should().Equal(1, 2);

        // The bridge cannot play without its anchor, and the report says so instead of claiming a bridge
        // the finished piece does not contain (which is what fitting after the splice did).
        GeneratedClipsNode(run)["seamBridgesApplied"]!.GetValue<int>().Should().Be(0);
        JsonArray dropped = GeneratedClipsNode(run)["dropped"]!.AsArray();
        dropped.Select(d => d!["reason"]!.GetValue<string>()).Should().Equal("anchor_not_in_output");
        dropped[0]!["clipId"]!.GetValue<string>().Should().Be("v1");
        dropped[0]!["purpose"]!.GetValue<string>().Should().Be("seambridge");

        run.FilterGraph!.Should().NotContain("[1:v]");
        OutputSummary(run)["outputDurationSec"]!.GetValue<double>().Should().BeApproximately(3.0, 0.1);
    }

    // ==========================================================================================
    // (4) Cold open / end card: concat segments, and the program envelope counts them
    // ==========================================================================================

    // ==========================================================================================
    // (5) The one hard error, and the purely-soft manifest failures
    // ==========================================================================================

    [Fact]
    public async Task EnableGeneratedClips_with_StreamCopy_fails_GENERATED_CLIPS_REQUIRE_REENCODE()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);
        string decisionJson = BuildDecisionJson(("s0", "s0", "keep"));

        var run = new RunResult();
        await RunCompileAsync(
            artifact, decisionJson, ManifestJson(),
            cfg => WithGeneratedClips()(cfg) with { Mode = RunTimelineMode.StreamCopy, AllowKeyframeSnapping = true },
            run);

        run.Status.Should().Be(StepStatus.Failed);
        ErrorCode(run).Should().Be("GENERATED_CLIPS_REQUIRE_REENCODE");
        run.FfmpegInvocations.Should().BeEmpty("the config error is caught before any encode work");
    }

    [Fact]
    public async Task An_unresolvable_manifest_degrades_softly_with_plan_unresolved_and_never_fails_the_compile()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)],
            offeredIds: ["s0", "s1"]);
        string decisionJson = BuildDecisionJson(("s0", "s1", "keep"));

        var baseline = new RunResult();
        await RunCompileAsync(artifact, decisionJson, ManifestJson(), WithGeneratedClips(), baseline);

        // No manifest storage key on the generating step's history entry: the compile has nothing
        // to place and must behave exactly as if no clips had been planned.
        var run = new RunResult();
        await RunCompileAsync(
            artifact, decisionJson, ManifestJson(),
            WithGeneratedClips(), run, manifestAvailable: false);

        run.Status.Should().Be(StepStatus.Completed);
        GeneratedClipsNode(run)["reason"]!.GetValue<string>().Should().Be("plan_unresolved");
        GeneratedClipsNode(run)["appliedCount"]!.GetValue<int>().Should().Be(0);

        NormalizedInvocations(run).Should().BeEquivalentTo(
            NormalizedInvocations(baseline), o => o.WithStrictOrdering());
        OutputWithoutGeneratedClips(run.OutputJson).Should().Be(OutputWithoutGeneratedClips(baseline.OutputJson));
    }

    // ==========================================================================================
    // Config / manifest JSON helpers
    // ==========================================================================================

    /// <summary>
    /// The opt-in compile config every placement test starts from. <c>PrePaddingMs</c>/
    /// <c>PostPaddingMs</c> are zeroed so the resolved spans (and therefore the cutaway windows)
    /// are exactly the artifact's own segment times.
    /// </summary>
    private static Func<RunTimelineStepConfig, RunTimelineStepConfig> WithGeneratedClipsAndWholeShots(int targetSec) =>
        cfg => WithGeneratedClips()(cfg) with
        {
            TargetDurationSec = targetSec,
            TargetDurationMode = TargetDurationMode.WholeShots
        };

    private static Func<RunTimelineStepConfig, RunTimelineStepConfig> WithGeneratedClips() =>
        cfg => cfg with
        {
            EnableGeneratedClips = true,
            GeneratedClips = new ExtractInputRef(ExtractInputSource.Step, StepOrder: ManifestStepOrder),
            MaxGeneratedClips = 8,
            PrePaddingMs = 0,
            PostPaddingMs = 0
        };

    private static string ManifestJson(params JsonObject[] clips)
    {
        var manifest = new JsonObject
        {
            ["version"] = 1,
            ["planStepOrder"] = ManifestStepOrder,
            ["analysisStepOrder"] = 1,
            ["providerId"] = Guid.NewGuid().ToString(),
            ["model"] = "MiniMax-H3",
            ["resolution"] = "768P",
            ["ratio"] = "16:9",
            ["takes"] = 1,
            ["clips"] = new JsonArray(clips.Select(c => (JsonNode)c).ToArray()),
            ["meta"] = new JsonObject()
        };
        return manifest.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    /// <summary>One manifest clip in the exact shape <c>VideoGenerateStepExecutor</c> writes.</summary>
    private static JsonObject Clip(
        string clipId,
        string purpose,
        string status,
        string? storageKey,
        string anchor = "s0",
        int durationSeconds = 5) => new()
        {
            ["clipId"] = clipId,
            ["shotIndex"] = 1,
            ["take"] = 1,
            ["purpose"] = purpose,
            ["anchor"] = anchor,
            ["firstFrame"] = null,
            ["lastFrame"] = null,
            ["camera"] = "Static",
            ["duration"] = "Short",
            ["durationSeconds"] = durationSeconds,
            ["status"] = status,
            ["storageKey"] = storageKey,
            ["cost"] = 0.32m,
            ["costBasis"] = "actual",
            ["keyframeRequested"] = false,
            ["keyframeApplied"] = false,
            ["keyframeReason"] = null,
            ["failureReason"] = null,
            ["detail"] = null,
            ["skipReason"] = null
        };

    private static string BuildDecisionJson(params (string FromId, string ToId, string Reason)[] spans)
    {
        var keep = spans.Select(s => new { fromId = s.FromId, toId = s.ToId, reason = s.Reason });
        return JsonSerializer.Serialize(new { keep, editRationale = "test", suggestedTitle = "Test Edit" });
    }

    private static VideoAnalysisArtifact BuildArtifact(
        (string Id, double Start, double End)[] shots,
        string[] offeredIds,
        double? durationSec = null,
        int fpsNum = 30,
        int fpsDen = 1)
    {
        double duration = durationSec ?? shots.Max(s => s.End);
        return new VideoAnalysisArtifact(
            Version: 1,
            Media: new VideoAnalysisMedia(duration, fpsNum, fpsDen, 1920, 1080),
            Shots: shots.Select(s => new VideoAnalysisShot(s.Id, s.Start, s.End)).ToList(),
            SilenceSpans: [],
            Segments: [],
            Words: [],
            OfferedIds: offeredIds.ToList(),
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));
    }

    private static JsonSerializerOptions ConfigOptions() => new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static JsonSerializerOptions ArtifactOptions() => new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    // ==========================================================================================
    // Assertion helpers
    // ==========================================================================================

    /// <summary>Everything one compile run produced, for comparing two runs against each other.</summary>
    private sealed class RunResult
    {
        public StepExecutionResult Result { get; set; } = null!;
        public string OutputJson => Result.Output;
        public StepStatus Status => Result.Status;
        public string? EdlJson { get; set; }

        /// <summary>The run's scratch root, so two runs' argv can be compared on their content rather than on their temp paths.</summary>
        public string ScratchRoot { get; set; } = string.Empty;

        /// <summary>The encode's filtergraph, read off disk WHILE ffmpeg is being invoked (the scratch space is disposed before <c>ExecuteAsync</c> returns).</summary>
        public string? FilterGraph { get; set; }

        public List<List<string>> FfmpegInvocations { get; } = new();
    }

    /// <summary>
    /// The single ENCODE invocation, with the run's scratch root folded out.
    /// <para>
    /// Discriminated on <c>-map</c>: that is emitted by the encode and by nothing else, whereas
    /// <see cref="GeneratedClipNormalizer"/>'s own per-clip re-encode (which runs for every clip
    /// the placement table gets as far as downloading) is captured by the same mock.
    /// </para>
    /// </summary>
    private static List<string> EncodeInvocation(RunResult run)
    {
        List<List<string>> encodes = run.FfmpegInvocations.Where(a => a.Contains("-map")).ToList();
        encodes.Should().HaveCount(1, "these compiles issue exactly one encode call");
        return Normalize(encodes[0], run.ScratchRoot);
    }

    /// <summary>Every captured ffmpeg invocation, scratch-path-normalized so two runs are comparable.</summary>
    private static List<List<string>> NormalizedInvocations(RunResult run) =>
        run.FfmpegInvocations.Select(a => Normalize(a, run.ScratchRoot)).ToList();

    private static List<string> Normalize(IReadOnlyList<string> args, string scratchRoot)
    {
        string root = Path.GetFullPath(scratchRoot);
        return args
            .Select(a => a.StartsWith(root, StringComparison.Ordinal)
                ? "<scratch>" + a[root.Length..].Replace('\\', '/')
                : a)
            .ToList();
    }

    private static JsonObject OutputSummary(RunResult run) => (JsonObject)JsonNode.Parse(run.OutputJson)!;

    private static JsonObject GeneratedClipsNode(RunResult run) =>
        (JsonObject)OutputSummary(run)["generatedClips"]!;

    private static string OutputWithoutGeneratedClips(string outputJson)
    {
        var node = (JsonObject)JsonNode.Parse(outputJson)!;
        node.Remove("generatedClips");
        // The registered render's key carries a fresh file id per run ({fileId}.mp4), so two runs differ there by design.
        if (node["outputStorageKey"] is JsonValue key && key.GetValue<string>().Contains("/outputFiles/", StringComparison.Ordinal))
            node["outputStorageKey"] = "<registered render>";
        return node.ToJsonString();
    }

    private static string ErrorCode(RunResult run)
    {
        using JsonDocument doc = JsonDocument.Parse(run.OutputJson);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }

    /// <summary>The single-source path's inline <c>-filter_complex</c> value.</summary>
    private static string FilterComplex(IReadOnlyList<string> args)
    {
        int index = args.ToList().IndexOf("-filter_complex");
        index.Should().BeGreaterThan(-1, "the single-source path passes its filtergraph inline");
        return args[index + 1];
    }

    private static string FilterScriptPath(IReadOnlyList<string> args)
    {
        int index = args.ToList().IndexOf("-filter_complex_script");
        index.Should().BeGreaterThan(-1, "the segmented path always scripts its filtergraph to a file");
        return args[index + 1];
    }

    private static (double Start, double End) ExtractCutawayWindow(string filterGraph)
    {
        System.Text.RegularExpressions.Match match = Regex.Match(filterGraph, @"enable='between\(t,([0-9.]+),([0-9.]+)\)'");
        match.Success.Should().BeTrue($"expected a bounded cutaway window in: {filterGraph}");
        return (
            double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    // ==========================================================================================
    // Execution harness
    // ==========================================================================================

    /// <summary>
    /// Runs one full compile for <paramref name="artifact"/>/<paramref name="decisionJson"/> and
    /// records the EDL and every ffmpeg invocation into <paramref name="capture"/>.
    /// </summary>
    private static async Task RunCompileAsync(
        VideoAnalysisArtifact artifact,
        string decisionJson,
        string manifestJson,
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configOverride,
        RunResult capture,
        bool manifestAvailable = true,
        // Wave C (appended, defaulted): the dailies room's TakeSelectionOutput, served as history
        // step TakeSelectionStepOrder, and a hook for per-test workspace setups (e.g. a generated
        // clip key under THIS project's own generated prefix).
        string? takeSelectionJson = null,
        Action<Mock<IProjectFileWorkspace>>? configureWorkspace = null)
    {
        StepExecutionContext context = CreateContext(
            artifact, decisionJson, manifestJson, out Mock<IProjectFileWorkspace> workspace,
            configOverride, manifestAvailable, takeSelectionJson);
        // Re-configured AFTER CreateContext's own upload setup (Moq resolves overlapping setups to
        // the most recently configured one) so the EDL's bytes can be captured while the temp file
        // still exists. The EDL is uploaded twice — the second write carries timelineStorageKey —
        // and the last write wins, which is the complete document.
        workspace
            .Setup(w => w.UploadArtifactAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<Guid, string, string, string, CancellationToken, string>((_, path, _, _, _, _) =>
            {
                if (path.EndsWith("edl.json", StringComparison.OrdinalIgnoreCase))
                {
                    capture.EdlJson = File.ReadAllText(path);
                }
            })
            .ReturnsAsync(EdlKey);
        workspace.SetupRegisteredRenderPublish();
        configureWorkspace?.Invoke(workspace);

        List<List<string>> invocations = new();
        string? graph = null;

        // The drawtext/amix/perspective/color-grade availability probes are process-lifetime static
        // caches inside the executor; reset them so each test's own mocked runner is consulted.
        RunTimelinePlanner.ResetDrawtextAvailabilityCacheForTests();
        RunTimelinePlanner.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        RunTimelinePlanner.ResetColorGradeFiltersCacheForTests();

        var toolRunner = new Mock<IVideoToolRunner>();
        toolRunner
            .Setup(t => t.RunFfmpegAsync(
                It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, FilterListing.WithoutLibass, string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfprobeAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, ProbeJson, string.Empty, false));
        // Catch-alls, set up BEFORE the narrower "filter=amix" setup below (Moq resolves
        // overlapping setups to the most recently configured one).
        toolRunner
            .Setup(t => t.RunFfmpegAsync(
                It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, TimeSpan, CancellationToken>((args, _, _) => Capture(args, invocations))
            .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(
                It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>>()))
            .Callback<IReadOnlyList<string>, TimeSpan, CancellationToken, Action<string>>(
                (args, _, _, _) => Capture(args, invocations))
            .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(
                It.Is<IReadOnlyList<string>>(a => a.Contains("filter=amix")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... normalize ...", string.Empty, false));

        var mediaProbe = new Mock<IMediaProbe>();
        mediaProbe
            .Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000));

        // The filtergraph lives in the step's scratch space, which is disposed before ExecuteAsync
        // returns — so it has to be read back off disk HERE, while ffmpeg is being invoked.
        void Capture(IReadOnlyList<string> args, List<List<string>> sink)
        {
            List<string> list = args.ToList();
            sink.Add(list);

            int scriptIndex = list.IndexOf("-filter_complex_script");
            if (graph is null && scriptIndex >= 0)
            {
                graph = File.ReadAllText(list[scriptIndex + 1]);
            }
        }

        string scratchRoot = Path.Combine(Path.GetTempPath(), ProjectFileStorageRoot, Guid.NewGuid().ToString("N"));

        var executor = new RunTimelinePlanner(
            toolRunner.Object,
            mediaProbe.Object,
            workspace.Object,
            RunTimelinePlannerTests.ScopeFactoryFor(RunTimelinePlannerTests.NewProvenanceDbContext(), null),
            Options.Create(new VideoEditingOptions
            {
                ScratchPath = scratchRoot,
                MaxConcurrentJobs = 1,
                AnalyzeTimeoutSeconds = 30,
                CompileTimeoutSeconds = 30
            }),
            NullLogger<RunTimelinePlanner>.Instance);

        capture.Result = await executor.PlanAsync(context);
        capture.FfmpegInvocations.AddRange(invocations);
        capture.FilterGraph = graph;
        capture.ScratchRoot = scratchRoot;
    }

    private const string ProbeJson = """
        { "streams": [ { "codec_type": "video", "codec_name": "h264", "width": 1920, "height": 1080,
          "r_frame_rate": "30/1", "duration": "10" } ], "format": { "duration": "10" } }
        """;

    /// <summary>
    /// Builds the full step context: the analysis artifact, the editorial decision, the step's own
    /// config, and a <see cref="IProjectFileWorkspace"/> that serves every storage key this compile
    /// touches from in-test strings.
    /// </summary>
    private static StepExecutionContext CreateContext(
        VideoAnalysisArtifact artifact,
        string decisionJson,
        string manifestJson,
        out Mock<IProjectFileWorkspace> workspace,
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configOverride,
        bool manifestAvailable = true,
        string? takeSelectionJson = null)
    {
        workspace = new Mock<IProjectFileWorkspace>();

        string artifactJson = JsonSerializer.Serialize(artifact, ArtifactOptions());

        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(
                It.IsAny<Guid>(), AnalysisKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                File.WriteAllText(destPath, artifactJson);
                return Task.CompletedTask;
            });

        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(
                It.IsAny<Guid>(), SourceVideoKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                File.WriteAllBytes(destPath, [0x00, 0x01, 0x02]);
                return Task.CompletedTask;
            });

        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(
                It.IsAny<Guid>(), ManifestKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                File.WriteAllText(destPath, manifestJson);
                return Task.CompletedTask;
            });

        // Every generated clip's own storage key: the content is irrelevant, only the two-stage
        // download -> normalize -> probe path matters.
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(
                It.IsAny<Guid>(), It.Is<string>(k => k.StartsWith("projects/p/agentFiles/generated/", StringComparison.Ordinal)),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                File.WriteAllBytes(destPath, [0x0A, 0x0B, 0x0C]);
                return Task.CompletedTask;
            });

        workspace
            .Setup(w => w.UploadArtifactAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(EdlKey);
        workspace.SetupRegisteredRenderPublish();

        workspace
            .Setup(w => w.UploadBinaryFileAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid projectId, string _, string fileName, string mime, SummaryStatus _, FileIndexingStatus _,
                CancellationToken _, string category, string? _) =>
                // Deterministic storage key AND id: two runs of the same compile must be
                // comparable string-for-string, and a random Guid here would make them differ.
                new ProjectWorkspaceFile(
                    Guid.Parse("00000000-0000-0000-0000-0000000000aa"), projectId, fileName, null, category,
                    $"projects/{projectId}/{category}/{fileName}", mime, 1024, DateTime.UnixEpoch, null));
        workspace.SetupRegisteredRenderPublish();

        RunTimelineStepConfig config = new(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1);
        config = configOverride(config);

        string configJson = JsonSerializer.Serialize(config, ConfigOptions());

        var step = new WorkflowStep
        {
            Id = CompileStepId,
            StepOrder = CompileStepOrder,
            StepType = StepType.VideoCompile,
            PlanConfigJson = configJson
        };

        // RunTimelinePlanner resolves the source video by reading the referenced VideoAnalyze
        // step's OWN VideoAnalyzeConfigJson.Source (never a StepOutputHistory heuristic), so a real
        // analyze step matching AnalysisStepOrder must be present in AllSteps.
        VideoAnalyzeStepConfig analyzeConfig = new(
            Version: 1,
            Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput));
        var analyzeStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(analyzeConfig, ConfigOptions())
        };

        List<StepOutputHistoryEntry> history =
        [
            new(0, "Render", "{}", OutputStorageKey: SourceVideoKey, ArtifactStorageKey: null),
            new(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
            new(2, "StoryEditor", decisionJson, OutputStorageKey: null, ArtifactStorageKey: null),
            new(ManifestStepOrder, "VideoGenerate", "{}", OutputStorageKey: null,
                ArtifactStorageKey: manifestAvailable ? ManifestKey : null)
        ];
        if (takeSelectionJson is not null)
        {
            history.Add(new StepOutputHistoryEntry(TakeSelectionStepOrder, "DailiesRoom", takeSelectionJson, OutputStorageKey: null, ArtifactStorageKey: null));
        }

        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = ExecutionId, ProjectId = ProjectId },
            Step = step,
            AllSteps = [analyzeStep, step],
            AccumulatedOutput = decisionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }
}
