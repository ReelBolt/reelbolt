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

public class GeneratedClipsRenderTests
{
    private static readonly string ManifestKey = RunTimelineReelFeatureTests.AnalysisKey.Replace("step-1-analysis", "step-3-generated-clips", StringComparison.Ordinal);
    private const int ManifestStepOrder = 3;

    private const string ProbeJson = """
        { "streams": [ { "codec_type": "video", "codec_name": "h264", "width": 1920, "height": 1080,
          "r_frame_rate": "30/1", "duration": "10" } ], "format": { "duration": "10" } }
        """;

    private static string ClipKey(int ordinal) => $"projects/{RunTimelineReelFeatureTests.ProjectId}/agentFiles/generated/e/step-3-v{ordinal}.mp4";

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

    private static string AllGraphs(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Concat(run.FfmpegCalls.SelectMany(a => a.Zip(a.Skip(1)).Where(p => p.First == "-vf").Select(p => p.Second))));

    private static string AudioGraph(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Where(g => g.Contains("[aout]", StringComparison.Ordinal)));

    private static string VideoGraphs(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Where(g => g.Contains("[vout]", StringComparison.Ordinal)));

    private static Func<RunTimelineStepConfig, RunTimelineStepConfig> WithWholeShots(int targetSec) =>
        cfg => WithGeneratedClips()(cfg) with { TargetDurationSec = targetSec, TargetDurationMode = TargetDurationMode.WholeShots };

    [Fact]
    public async Task EnableGeneratedClips_false_is_byte_identical_with_and_without_a_configured_manifest_ref()
    {
        // Given the default off, with and without a manifest ref
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0));
        string manifest = ManifestJson(Clip("v1", "Cutaway", "succeeded", ClipKey(1), anchor: "s1", durationSeconds: 3));
        (PlanToRenderRun plain, FamilyRenderFixture a) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), ManifestJson(), c => c with { PrePaddingMs = 0, PostPaddingMs = 0 });
        (PlanToRenderRun withRef, FamilyRenderFixture b) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), manifest,
            c => c with { PrePaddingMs = 0, PostPaddingMs = 0, GeneratedClips = new ExtractInputRef(ExtractInputSource.Step, StepOrder: ManifestStepOrder) });
        using FamilyRenderFixture ownA = a;
        using FamilyRenderFixture ownB = b;

        // Then the renders are the same and no node appears
        AllGraphs(withRef).Should().Be(AllGraphs(plain));
        VideoGraphs(plain).Should().Be("color=c=black:s=1920x1080:r=30/1:d=20[base];[0:v]trim=duration=20,setpts=PTS-STARTPTS,fps=30/1,scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p[l0];[base][l0]overlay=eof_action=pass[v0];[v0]format=yuv420p[vout]");
        withRef.PlanOutput.TryGetProperty("generatedClips", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Unsupported_purposes_degrade_with_their_own_reason_and_change_neither_the_graphs_nor_the_output()
    {
        // Given clips of every purpose the film cannot place
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0));
        string manifest = ManifestJson(
            Clip("v1", "SeamBridge", "succeeded", ClipKey(1), anchor: ""),
            Clip("v2", "Extend", "succeeded", ClipKey(2)),
            Clip("v3", "ScreenContent", "succeeded", ClipKey(3)),
            Clip("v4", "Fancy", "succeeded", ClipKey(4)),
            Clip("v5", "Cutaway", "succeeded", null, anchor: "s0"),
            Clip("v6", "Cutaway", "failed", ClipKey(6), anchor: "s0"));
        (PlanToRenderRun baseline, FamilyRenderFixture a) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), ManifestJson());
        (PlanToRenderRun run, FamilyRenderFixture b) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), manifest);
        using FamilyRenderFixture ownA = a;
        using FamilyRenderFixture ownB = b;

        // Then each is dropped with a reason, the film unchanged
        GeneratedClips(run).GetProperty("dropped").EnumerateArray().Select(d => (d.GetProperty("clipId").GetString(), d.GetProperty("reason").GetString()))
            .Should().Equal(("v1", "anchor_not_in_output"), ("v2", "not_supported_in_this_wave"), ("v3", "inserts_disabled"), ("v4", "unknown_purpose"), ("v5", "clip_not_available"), ("v6", "clip_not_available"));
        GeneratedClips(run).GetProperty("appliedCount").GetInt32().Should().Be(0);
        GeneratedClips(run).GetProperty("enabled").GetBoolean().Should().BeTrue();
        AllGraphs(run).Should().Be(AllGraphs(baseline));
        GeneratedClips(baseline).GetProperty("dropped").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Cutaway_replaces_picture_only_over_the_anchors_output_window_and_adds_no_audio_for_itself()
    {
        // Given a three second cutaway anchored on the second shot
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0));
        string manifest = ManifestJson(Clip("v1", "Cutaway", "succeeded", ClipKey(1), anchor: "s1", durationSeconds: 3));

        // When it is planned and rendered
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), manifest);
        using FamilyRenderFixture owner = fixture;

        // Then the clip covers 10 to 13 seconds, picture only
        GeneratedClips(run).GetProperty("cutawaysApplied").GetInt32().Should().Be(1);
        GeneratedClips(run).GetProperty("appliedCount").GetInt32().Should().Be(1);
        IReadOnlyList<string> region = run.FfmpegCalls.Single(a => a[^1].Contains("/region-", StringComparison.Ordinal) && a.Count(x => x == "-i") == 2);
        GraphOf(region).Should().Contain("[1:v]").And.Contain("scale=1920:1080:force_original_aspect_ratio=decrease");
        region.Should().ContainInOrder("-frames:v", "90");
        AudioGraph(run).Should().NotContain("[1:a]");
        RenderedSec(run).Should().Be(20.0);
    }

    [Fact]
    public async Task Cutaway_whose_anchor_was_cut_away_degrades_with_anchor_not_in_output()
    {
        // Given a cutaway anchored on a shot the edit cut away
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0));
        string manifest = ManifestJson(Clip("v1", "Cutaway", "succeeded", ClipKey(1), anchor: "s1", durationSeconds: 3));
        (PlanToRenderRun baseline, FamilyRenderFixture a) = await GoRenderedAsync(artifact, Keep(("s0", "s0")), ManifestJson());
        (PlanToRenderRun run, FamilyRenderFixture b) = await GoRenderedAsync(artifact, Keep(("s0", "s0")), manifest);
        using FamilyRenderFixture ownA = a;
        using FamilyRenderFixture ownB = b;

        // Then it is reported and the film is the baseline
        JsonElement dropped = GeneratedClips(run).GetProperty("dropped");
        dropped.EnumerateArray().Select(d => d.GetProperty("reason").GetString()).Should().Equal("anchor_not_in_output");
        dropped[0].GetProperty("clipId").GetString().Should().Be("v1");
        dropped[0].GetProperty("purpose").GetString().Should().Be("cutaway");
        GeneratedClips(run).GetProperty("appliedCount").GetInt32().Should().Be(0);
        AllGraphs(run).Should().Be(AllGraphs(baseline));
    }

    [Fact]
    public async Task SeamBridge_is_spliced_between_beats_as_a_muted_cover_fit_segment_and_lengthens_the_piece()
    {
        // Given a seam bridge anchored on the second shot
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0));
        string manifest = ManifestJson(Clip("v1", "SeamBridge", "succeeded", ClipKey(1), anchor: "s1"));

        // When it is planned and rendered
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), manifest);
        using FamilyRenderFixture owner = fixture;

        // Then it sits between the beats, cover-fitted, silent
        GeneratedClips(run).GetProperty("seamBridgesApplied").GetInt32().Should().Be(1);
        GeneratedClips(run).GetProperty("appliedCount").GetInt32().Should().Be(1);
        GeneratedClips(run).GetProperty("dropped").GetArrayLength().Should().Be(0);
        VideoGraphs(run).Should().Contain("force_original_aspect_ratio=increase,crop=1920:1080");
        AudioGraph(run).Should().Contain("amix=inputs=2:").And.Contain("adelay=13000|13000").And.NotContain("[2:a]", "only the two body pieces sound; the bridge's slot carries none of its own");
        RenderedSec(run).Should().BeGreaterThan(20.0);
        run.PlanOutput.GetProperty("retainedRatio").GetDouble().Should().Be(1.0, "a bridge is not retained source");
    }

    [Fact]
    public async Task WholeShots_chooses_the_editors_spans_before_the_bridge_is_spliced_so_a_kept_anchor_keeps_its_bridge()
    {
        // Given three shots fitted to 8 seconds, bridge on s1
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 3.0), ("s1", 4.0, 8.0), ("s2", 9.0, 19.0));
        string manifest = ManifestJson(Clip("v1", "SeamBridge", "succeeded", ClipKey(1), anchor: "s1"));

        // When it is planned and rendered
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s0"), ("s1", "s1"), ("s2", "s2")), manifest, WithWholeShots(8));
        using FamilyRenderFixture owner = fixture;

        // Then the long span is dropped and the bridge kept
        JsonElement fitted = run.PlanOutput.GetProperty("length").GetProperty("fitted");
        fitted.GetProperty("mode").GetString().Should().Be("WholeShots");
        fitted.GetProperty("achievedSec").GetDouble().Should().Be(7);
        fitted.GetProperty("droppedSpans").EnumerateArray().Select(s => s.GetProperty("index").GetInt32()).Should().Equal(2);
        GeneratedClips(run).GetProperty("seamBridgesApplied").GetInt32().Should().Be(1);
        GeneratedClips(run).GetProperty("dropped").GetArrayLength().Should().Be(0);
        RenderedSec(run).Should().BeApproximately(10.0, 0.1);
    }

    [Fact]
    public async Task A_bridge_whose_anchor_the_whole_shot_fit_dropped_is_reported_unplaced_not_silently_cut()
    {
        // Given the same shots fitted to 5 seconds
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 3.0), ("s1", 4.0, 8.0), ("s2", 9.0, 19.0));
        string manifest = ManifestJson(Clip("v1", "SeamBridge", "succeeded", ClipKey(1), anchor: "s1"));

        // When it is planned and rendered
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s0"), ("s1", "s1"), ("s2", "s2")), manifest, WithWholeShots(5));
        using FamilyRenderFixture owner = fixture;

        // Then the bridge is reported unplaced, the film is 3 s
        JsonElement fitted = run.PlanOutput.GetProperty("length").GetProperty("fitted");
        fitted.GetProperty("achievedSec").GetDouble().Should().Be(3);
        fitted.GetProperty("droppedSpans").EnumerateArray().Select(s => s.GetProperty("index").GetInt32()).Should().Equal(1, 2);
        GeneratedClips(run).GetProperty("seamBridgesApplied").GetInt32().Should().Be(0);
        JsonElement dropped = GeneratedClips(run).GetProperty("dropped");
        dropped.EnumerateArray().Select(d => d.GetProperty("reason").GetString()).Should().Equal("anchor_not_in_output");
        dropped[0].GetProperty("clipId").GetString().Should().Be("v1");
        dropped[0].GetProperty("purpose").GetString().Should().Be("seambridge");
        VideoGraphs(run).Should().NotContain("[1:v]");
        RenderedSec(run).Should().BeApproximately(3.0, 0.1);
    }

    [Fact]
    public async Task ColdOpen_and_EndCard_are_concat_segments_and_the_program_envelope_is_computed_against_the_total()
    {
        // Given a cold open and end card of 10 s around 20 s
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0));
        string manifest = ManifestJson(
            Clip("v1", "ColdOpen", "succeeded", ClipKey(1), durationSeconds: 10),
            Clip("v2", "EndCard", "succeeded", ClipKey(2), durationSeconds: 10));

        // When it is planned and rendered with long fades
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), manifest,
            cfg => WithGeneratedClips()(cfg) with { ProgramFadeInMs = 5000, ProgramFadeOutMs = 20000 });
        using FamilyRenderFixture owner = fixture;

        // Then the piece is 40 s and the fade is against it
        GeneratedClips(run).GetProperty("coldOpensApplied").GetInt32().Should().Be(1);
        GeneratedClips(run).GetProperty("endCardsApplied").GetInt32().Should().Be(1);
        GeneratedClips(run).GetProperty("appliedCount").GetInt32().Should().Be(2);
        RenderedSec(run).Should().Be(40.0);
        run.PlanOutput.GetProperty("programFade").GetProperty("videoOutSec").GetDouble().Should().Be(20.0, "the envelope is resolved against the FINAL total");
        AllGraphs(run).Should().Contain("fade=t=out").And.Contain("fade=t=in");
    }

    [Fact]
    public async Task At_most_MaxGeneratedClips_are_applied_and_the_excess_degrades_with_max_generated_clips_exceeded()
    {
        // Given three cold opens and a cap of two
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0), ("s1", 10.0, 20.0));
        string manifest = ManifestJson(
            Clip("v1", "ColdOpen", "succeeded", ClipKey(1), durationSeconds: 5),
            Clip("v2", "ColdOpen", "succeeded", ClipKey(2), durationSeconds: 5),
            Clip("v3", "ColdOpen", "succeeded", ClipKey(3), durationSeconds: 5));

        // When it is planned and rendered
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s1")), manifest, cfg => WithGeneratedClips()(cfg) with { MaxGeneratedClips = 2 });
        using FamilyRenderFixture owner = fixture;

        // Then two apply and the third is dropped, never fetched
        JsonElement generated = GeneratedClips(run);
        generated.GetProperty("maxGeneratedClips").GetInt32().Should().Be(2);
        generated.GetProperty("coldOpensApplied").GetInt32().Should().Be(2);
        generated.GetProperty("appliedCount").GetInt32().Should().Be(2);
        generated.GetProperty("dropped").EnumerateArray().Select(d => (d.GetProperty("clipId").GetString(), d.GetProperty("reason").GetString()))
            .Should().Equal(("v3", "max_generated_clips_exceeded"));
        run.FfmpegCalls.SelectMany(a => a).Should().NotContain(x => x.Contains("step-3-v3", StringComparison.Ordinal));
        RenderedSec(run).Should().Be(40.0);
    }

    [Fact]
    public async Task GeneratedClipAudio_Mute_replaces_a_cold_opens_sound_with_silence_and_reports_each_clip()
    {
        // Given a cold open whose audio is muted
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0));
        string manifest = ManifestJson(Clip("v1", "ColdOpen", "succeeded", ClipKey(1), durationSeconds: 10));

        // When it is planned and rendered
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s0")), manifest,
            cfg => WithGeneratedClips()(cfg) with { GeneratedClipAudio = GeneratedAudioMode.Mute });
        using FamilyRenderFixture owner = fixture;

        // Then its sound is not read and the plan says muted
        AudioGraph(run).Should().NotContain("[1:a]");
        JsonElement clip = GeneratedClips(run).GetProperty("clips")[0];
        clip.GetProperty("clipId").GetString().Should().Be("v1");
        clip.GetProperty("audio").GetString().Should().Be("muted");
    }

    [Fact]
    public async Task GeneratedClipAudio_Auto_keeps_a_cold_opens_sound_and_reports_it_as_dialogue()
    {
        // Given a cold open whose audio is kept
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 10.0));
        string manifest = ManifestJson(Clip("v1", "ColdOpen", "succeeded", ClipKey(1), durationSeconds: 10));

        // When it is planned and rendered
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await GoRenderedAsync(artifact, Keep(("s0", "s0")), manifest);
        using FamilyRenderFixture owner = fixture;

        // Then its sound is in the mix, reported as dialogue
        AudioGraph(run).Should().Contain("[1:a]");
        GeneratedClips(run).GetProperty("clips")[0].GetProperty("audio").GetString().Should().Be("dialogue");
    }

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

    [Fact]
    public Task The_music_bed_spans_the_cold_open_the_body_and_the_end_card_when_the_source_is_muted() =>
        MusicBedSpansProgramAsync(mute: true);

    [Fact]
    public Task Lift_windows_planned_for_the_body_do_not_run_past_the_program_end() =>
        MusicBedSpansProgramAsync(mute: false);

    private static async Task MusicBedSpansProgramAsync(bool mute)
    {
        // Given a 6.9 s body between a cold open and an end card
        VideoAnalysisArtifact artifact = Shots(("s0", 0.0, 6.9));
        string manifest = ManifestJson(
            Clip("v1", "ColdOpen", "succeeded", ClipKey(1), durationSeconds: 9),
            Clip("v2", "EndCard", "succeeded", ClipKey(2), durationSeconds: 4));
        Guid musicId = Guid.NewGuid();
        string musicKey = ManifestKey.Replace("step-3-generated-clips", "music", StringComparison.Ordinal) + ".mp3";

        // When configured music is planned and rendered
        FamilyRenderFixture fixture = new(artifact)
        {
            Config = c => WithGeneratedClips()(c) with { EnableMusic = true, MusicTrackProjectFileId = musicId, MuteSourceAudio = mute },
            FfprobeJson = ProbeJson
        };
        using FamilyRenderFixture owner = fixture;
        fixture.ProjectFiles.Add(new ReelBolt.WorkflowEngine.Services.Storage.ProjectWorkspaceFile(musicId, fixture.ProjectId, "music.mp3", null, "userFiles", musicKey, "audio/mpeg", 4096, DateTime.UtcNow, null));
        fixture.ExtraHistory.Add(new StepOutputHistoryEntry(ManifestStepOrder, "VideoGenerate", "{}", OutputStorageKey: null, ArtifactStorageKey: ManifestKey));
        fixture.DownloadHook = (key, dest) =>
        {
            if (key != ManifestKey) return false;
            File.WriteAllText(dest, manifest);
            return true;
        };
        PlanToRenderRun run = await fixture.RunAsync(Keep(("s0", "s0")));
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);

        // Then the bed is planned against the whole 26.9 s piece
        JsonElement music = run.PlanOutput.GetProperty("music");
        music.GetProperty("applied").GetBoolean().Should().BeTrue();
        music.GetProperty("outputDurationSec").GetDouble().Should().BeApproximately(26.9, 0.05);
        music.GetProperty("playEndSec").GetDouble().Should().BeApproximately(26.9, 0.05);
        if (!mute) music.GetProperty("liftWindows").GetInt32().Should().BeGreaterThan(0);

        // And the render is 26.9 s with the music mixed in
        RenderedSec(run).Should().BeApproximately(26.9, 0.05);
        AudioGraph(run).Should().MatchRegex(@"\[[1-9][0-9]*:a\]", "the music track is an input of the mix");
        if (!mute) AudioGraph(run).Should().NotContain("(26.9-t)").And.NotContain("(36.9-t)", "a lift never runs past the body");
    }

    private static string GraphOf(IReadOnlyList<string> argv)
    {
        List<string> list = [.. argv];
        int at = list.IndexOf("-filter_complex");
        return at >= 0 ? list[at + 1] : string.Empty;
    }
}
