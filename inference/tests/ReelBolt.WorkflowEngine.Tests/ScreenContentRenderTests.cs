#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class ScreenContentRenderTests
{
    private static readonly string ManifestKey = RunTimelineReelFeatureTests.AnalysisKey.Replace("step-1-analysis", "step-3-generated-clips", StringComparison.Ordinal);
    private const int ManifestStepOrder = 3;

    private const string ProbeJson = """
        { "streams": [ { "codec_type": "video", "codec_name": "h264", "width": 1920, "height": 1080,
          "r_frame_rate": "30/1", "duration": "10" } ], "format": { "duration": "10" } }
        """;

    private static string ClipKey(int ordinal) => $"projects/p/agentFiles/generated/e/step-3-v{ordinal}.mp4";

    private static Func<RunTimelineStepConfig, RunTimelineStepConfig> WithGeneratedClips() =>
        cfg => cfg with
        {
            EnableGeneratedClips = true,
            GeneratedClips = new ExtractInputRef(ExtractInputSource.Step, StepOrder: ManifestStepOrder),
            MaxGeneratedClips = 8,
            PrePaddingMs = 0,
            PostPaddingMs = 0
        };

    private static string ManifestJson(params JsonObject[] clips) => new JsonObject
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
    }.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonObject Clip(string clipId, string purpose, string status, string? storageKey, string anchor = "s0", int durationSeconds = 5) => new()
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

    private static VideoAnalysisArtifact Shots(params (string Id, double Start, double End)[] shots)
    {
        double duration = shots.Max(s => s.End);
        return new VideoAnalysisArtifact(
            Version: 1,
            Media: new VideoAnalysisMedia(duration, 30, 1, 1920, 1080),
            Shots: shots.Select(s => new VideoAnalysisShot(s.Id, s.Start, s.End)).ToList(),
            SilenceSpans: [],
            Segments: [],
            Words: [],
            OfferedIds: shots.Select(s => s.Id).ToList(),
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));
    }

    private static string Keep(params (string From, string To)[] spans) =>
        JsonSerializer.Serialize(new { keep = spans.Select(s => new { fromId = s.From, toId = s.To, reason = "keep" }), editRationale = "test", suggestedTitle = "Test Edit" });

    private static async Task<(PlanToRenderRun Run, FamilyRenderFixture Fixture)> GoRenderedAsync(
        VideoAnalysisArtifact artifact, string decision, string manifest, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null)
    {
        FamilyRenderFixture fixture = new(artifact) { Config = c => (configure ?? WithGeneratedClips())(c), FfprobeJson = ProbeJson };
        fixture.ExtraHistory.Add(new StepOutputHistoryEntry(ManifestStepOrder, "VideoGenerate", "{}", OutputStorageKey: null, ArtifactStorageKey: ManifestKey));
        fixture.DownloadHook = (key, dest) =>
        {
            if (key != ManifestKey) return false;
            File.WriteAllText(dest, manifest);
            return true;
        };
        PlanToRenderRun run = await fixture.RunAsync(decision);
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics + string.Join("\n", fixture.PlannerLog));
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        return (run, fixture);
    }

    private static JsonElement GeneratedClips(PlanToRenderRun run) => run.PlanOutput.GetProperty("generatedClips");

    private static double RenderedSec(PlanToRenderRun run) => JsonDocument.Parse(run.Render!.Output).RootElement.GetProperty("durationSec").GetDouble();

    private static string AllGraphs(PlanToRenderRun run) => string.Join("\n", FamilyRenderFixture.Graphs(run));

    private static string AudioGraph(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Where(g => g.Contains("[aout]", StringComparison.Ordinal)));

    private static string VideoGraphs(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Where(g => g.Contains("[vout]", StringComparison.Ordinal)));
    private static string OwnGeneratedKey(int ordinal) => $"projects/{VideoCompileFamilyProject}/agentFiles/generated/e/step-3-v{ordinal}.mp4";

    private static readonly Guid VideoCompileFamilyProject = RunTimelineReelFeatureTests.ProjectId;

    private static VideoInsertRegionTrack ChromaPlate(string id, string shotId, double startSec, double endSec) => new(
        Id: id, ShotId: shotId, StartSec: startSec, EndSec: endSec,
        Keyframes:
        [
            new VideoInsertQuadKeyframe(startSec, 0.30, 0.20, 0.60, 0.22, 0.31, 0.70, 0.61, 0.72),
            new VideoInsertQuadKeyframe(endSec, 0.35, 0.20, 0.65, 0.22, 0.36, 0.70, 0.66, 0.72)
        ],
        Confidence: 0.9, MeanAreaRatio: 0.12, MeanAspectRatio: 0.6,
        MotionClass: "Slow", ColorName: "green");
    [Fact]
    public async Task ScreenContent_is_composited_into_the_offered_plate_overlapping_its_anchor_through_the_existing_insert_path()
    {
        // Given a ScreenContent clip anchored on a shot with a plate
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0)) with
        {
            InsertRegions = [ChromaPlate("r0", "s1", 12.0, 18.0)],
            OfferedInsertRegionIds = ["r0"]
        };
        string manifest = ManifestJson(Clip("v1", "ScreenContent", "succeeded", OwnGeneratedKey(1), anchor: "s1"));

        // When it is planned and rendered with inserts on
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), manifest,
            cfg => WithGeneratedClips()(cfg) with { EnableInserts = true });
        using FamilyRenderFixture owner = fixture;

        // Then it is routed to the inserts, not placed
        JsonElement generated = GeneratedClips(run);
        generated.GetProperty("screenContentRoutedToInserts").GetInt32().Should().Be(1);
        generated.GetProperty("dropped").GetArrayLength().Should().Be(0);
        generated.GetProperty("appliedCount").GetInt32().Should().Be(0);
        JsonElement inserts = run.PlanOutput.GetProperty("inserts");
        inserts.GetProperty("appliedInsertCount").GetInt32().Should().Be(1);
        JsonElement applied = inserts.GetProperty("appliedInserts")[0];
        applied.GetProperty("regionId").GetString().Should().Be("r0");
        applied.GetProperty("contentOrigin").GetString().Should().Be("generated");
        Guid.TryParse(applied.GetProperty("contentFileId").GetString(), out _).Should().BeTrue("the delivered clip is registered as a project file");

        // And the render composites it through a perspective matte
        VideoGraphs(run).Should().Contain("perspective=").And.Contain("alphamerge");
    }

}
