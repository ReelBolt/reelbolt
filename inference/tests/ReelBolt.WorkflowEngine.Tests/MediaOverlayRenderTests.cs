#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class MediaOverlayRenderTests
{
    private static readonly Guid ProjectId = RunTimelineReelFeatureTests.ProjectId;

    internal static ProjectWorkspaceFile ProjectFile(Guid id, string name, string mime) => new(
        id, ProjectId, name, null, "userFiles",
        $"projects/{ProjectId}/userFiles/{id:D}{Path.GetExtension(name)}", mime, 1024, DateTime.UnixEpoch, null);

    internal static VideoMediaOverlay ConfiguredOverlay(
        Guid fileId,
        MediaOverlayForm form = MediaOverlayForm.Card,
        double? start = null,
        double? end = null,
        int opacity = 100,
        MediaOverlayAnchor anchor = MediaOverlayAnchor.BottomRight,
        MediaOverlaySize size = MediaOverlaySize.Medium,
        MediaOverlayAudio audio = MediaOverlayAudio.Muted,
        MediaOverlayVolume volume = MediaOverlayVolume.Balanced,
        MediaOverlayCardAudio cardAudio = MediaOverlayCardAudio.Keep) => new(
        new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: fileId),
        Form: form,
        Anchor: anchor,
        Size: size,
        OpacityPercent: opacity,
        StartSec: start,
        EndSec: end,
        Audio: audio,
        Volume: volume,
        CardAudio: cardAudio);

    internal static Func<string, MediaProbeResult?> OverlayProbe(int width, int height, bool video = false, double duration = 2) =>
        path => Path.GetFileName(path).StartsWith("media-overlay-", StringComparison.Ordinal)
            ? video
                ? new MediaProbeResult(duration, 30, 1, width, height, "h264", "aac", 48000)
                : new MediaProbeResult(0, 0, 0, width, height, "png", null, null)
            : null;

    internal static IReadOnlyList<IReadOnlyList<string>> RegionCalls(PlanToRenderRun run) =>
        [.. run.FfmpegCalls.Where(a => a.Count > 0 && a[^1].Contains("/region-", StringComparison.Ordinal))];

    internal static string GraphOf(IReadOnlyList<string> argv)
    {
        List<string> list = [.. argv];
        int at = list.IndexOf("-filter_complex");
        return at >= 0 ? list[at + 1] : string.Empty;
    }

    internal static List<string> InputNames(IReadOnlyList<string> args)
    {
        List<string> names = [];
        for (int i = 0; i < args.Count; i++)
            if (args[i] == "-i") names.Add(Path.GetFileName(args[i + 1]));
        return names;
    }

    internal static IEnumerable<string> FlagsBeforeInput(IReadOnlyList<string> args, int inputOrdinal)
    {
        int seen = -1;
        int previousInputEnd = 0;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] != "-i") continue;
            seen++;
            if (seen == inputOrdinal) return args.Skip(previousInputEnd).Take(i - previousInputEnd);
            previousInputEnd = i + 2;
        }

        return [];
    }

    internal static IReadOnlyList<string> OverlayRegion(PlanToRenderRun run) =>
        RegionCalls(run).Single(a => a.Contains("-loop") || a.Contains("-stream_loop"));

    internal static string AudioGraph(PlanToRenderRun run) =>
        FamilyRenderFixture.Graphs(run).Single(g => g.Contains("[aout]", StringComparison.Ordinal));

    private static async Task<(PlanToRenderRun Run, FamilyRenderFixture Fixture)> RenderAsync(
        VideoAnalysisArtifact artifact, string decision, Func<RunTimelineStepConfig, RunTimelineStepConfig> config,
        Func<string, MediaProbeResult?>? probe, params ProjectWorkspaceFile[] files)
    {
        FamilyRenderFixture fixture = new(artifact) { Config = c => config(c with { PrePaddingMs = 0, PostPaddingMs = 0 }), ProbeHook = probe, RenderProbeHook = RenderProbeOf(probe) };
        fixture.ProjectFiles.AddRange(files);
        PlanToRenderRun run = await fixture.RunAsync(decision);
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics + string.Join("\n", fixture.PlannerLog));
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        return (run, fixture);
    }

    private static Func<string, MediaProbeResult?>? RenderProbeOf(Func<string, MediaProbeResult?>? planned)
    {
        if (planned is null) return null;
        bool videoOverlay = planned("media-overlay-x.mp4") is { DurationSec: > 0 };
        return path =>
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".png", StringComparison.Ordinal)) return planned("media-overlay-" + name);
            return videoOverlay && name.StartsWith("asset-001", StringComparison.Ordinal) ? planned("media-overlay-" + name) : null;
        };
    }

    [Fact]
    public async Task Off_changes_nothing_on_the_single_source_path()
    {
        // Given one source and no overlay
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"), c => c, null);
        using FamilyRenderFixture owner = fixture;

        // Then the render has one region of one input, no overlay input and the plan carries no overlay key
        RegionCalls(run).Should().ContainSingle();
        RegionCalls(run)[0].Count(a => a == "-i").Should().Be(1);
        run.FfmpegCalls.Should().NotContain(a => a.Contains("-loop") || a.Contains("-stream_loop"));
        run.PlanOutput.TryGetProperty("mediaOverlays", out _).Should().BeFalse();
        AudioGraph(run).Should().NotContain("volume=");
    }

    [Fact]
    public async Task Off_changes_nothing_on_the_segmented_path()
    {
        // Given two sources and no overlay
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.TwoSourceArtifact(), ReelCompileFixture.DecisionJson("s0", "s1"), c => c, null);
        using FamilyRenderFixture owner = fixture;

        // Then the render draws both sources, no overlay input and the plan carries no overlay key
        run.FfmpegCalls.Should().NotContain(a => a.Contains("-loop") || a.Contains("-stream_loop"));
        RegionCalls(run).SelectMany(a => InputNames(a)).Distinct().Should().HaveCount(2);
        run.PlanOutput.TryGetProperty("mediaOverlays", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_card_on_the_single_source_path_is_one_extra_input_and_the_exact_graph()
    {
        // Given a card over 2 to 6 seconds of one source
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"),
            c => c with { MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.Card, start: 2, end: 6)] },
            OverlayProbe(800, 450), ProjectFile(fileId, "testimonial.png", "image/png"));
        using FamilyRenderFixture owner = fixture;

        // Then only the 2 to 6 second region carries the picture, held on a looped input, fitted to the canvas and laid at the origin
        IReadOnlyList<string> region = OverlayRegion(run);
        InputNames(region).Should().HaveCount(2);
        InputNames(region)[1].Should().EndWith(".png");
        string.Join(" ", FlagsBeforeInput(region, 1)).Should().Contain("-loop 1 -framerate 30");
        string graph = GraphOf(region);
        graph.Should().Contain("[1:v]").And.Contain("scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2");
        graph.Should().Contain("overlay=x=0:y=0:eof_action=pass");
        region.Should().ContainInOrder("-frames:v", "120");
        RegionCalls(run).Should().HaveCount(3);
        RegionCalls(run).Count(a => a.Contains("-loop")).Should().Be(1);
    }

    [Fact]
    public async Task An_inset_on_the_single_source_path_is_the_exact_graph()
    {
        // Given a medium bottom-right inset of an 800x600 picture over 2 to 6 seconds
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"),
            c => c with { MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.PictureInPicture, start: 2, end: 6, anchor: MediaOverlayAnchor.BottomRight, size: MediaOverlaySize.Medium)] },
            OverlayProbe(800, 600), ProjectFile(fileId, "logo.png", "image/png"));
        using FamilyRenderFixture owner = fixture;

        // Then the inset is scaled to the medium box and laid at the bottom right
        string graph = GraphOf(OverlayRegion(run));
        graph.Should().Contain("scale=636:477,pad=636:478:0:0:black");
        graph.Should().Contain("overlay=x=1206:y=558:eof_action=pass");
    }

    [Fact]
    public async Task A_card_on_the_segmented_path_is_one_extra_input_and_the_exact_graph()
    {
        // Given a card over 1 to 3 seconds of two joined sources
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.TwoSourceArtifact(), ReelCompileFixture.DecisionJson("s0", "s1"),
            c => c with { MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.Card, start: 1, end: 3)] },
            OverlayProbe(800, 450), ProjectFile(fileId, "testimonial.png", "image/png"));
        using FamilyRenderFixture owner = fixture;

        // Then the 1 to 3 second region carries the picture at 60 frames, fitted to the canvas, and no other region does
        IReadOnlyList<string> region = OverlayRegion(run);
        InputNames(region)[^1].Should().EndWith(".png");
        string.Join(" ", FlagsBeforeInput(region, InputNames(region).Count - 1)).Should().Contain("-loop 1 -framerate 30");
        GraphOf(region).Should().Contain("scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2").And.Contain("overlay=x=0:y=0:eof_action=pass");
        region.Should().ContainInOrder("-frames:v", "60");
        RegionCalls(run).Count(a => a.Contains("-loop")).Should().Be(1);
    }

    [Fact]
    public async Task An_inset_on_the_segmented_path_is_the_exact_graph()
    {
        // Given a default inset of an 800x600 picture over 1 to 3 seconds of two joined sources
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.TwoSourceArtifact(), ReelCompileFixture.DecisionJson("s0", "s1"),
            c => c with { MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.PictureInPicture, start: 1, end: 3)] },
            OverlayProbe(800, 600), ProjectFile(fileId, "logo.png", "image/png"));
        using FamilyRenderFixture owner = fixture;

        // Then the inset is scaled to the medium box and laid at the bottom right
        string graph = GraphOf(OverlayRegion(run));
        graph.Should().Contain("scale=636:477,pad=636:478:0:0:black");
        graph.Should().Contain("overlay=x=1206:y=558:eof_action=pass");
    }

    [Fact]
    public async Task Card_audio_keep_leaves_the_program_audio_untouched()
    {
        // Given a card that keeps the program audio
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"),
            c => c with { MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.Card, start: 2, end: 6, cardAudio: MediaOverlayCardAudio.Keep)] },
            OverlayProbe(800, 450), ProjectFile(fileId, "card.png", "image/png"));
        using FamilyRenderFixture owner = fixture;

        // Then the program audio carries no volume gate
        AudioGraph(run).Should().NotContain("volume=");
    }

    [Fact]
    public async Task Card_audio_mute_ramps_to_silence_and_restores_after_the_card()
    {
        // Given a card that mutes the program audio under it
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"),
            c => c with { MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.Card, start: 2, end: 6, cardAudio: MediaOverlayCardAudio.Mute)] },
            OverlayProbe(800, 450), ProjectFile(fileId, "card.png", "image/png"));
        using FamilyRenderFixture owner = fixture;

        // Then the program audio ramps to silence from 2 seconds and back to full by 6 seconds, frame by frame
        string graph = AudioGraph(run);
        graph.Should().Contain("volume='").And.Contain(":eval=frame");
        graph.Should().Contain("lt(t,2)").And.Contain("lt(t,6)").And.Contain("-60");
    }

    [Fact]
    public async Task The_brief_card_audio_choice_overrides_the_card()
    {
        // Given a brief default of Keep over a card set to Mute
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"),
            c => c with
            {
                MediaOverlayCardAudioDefault = MediaOverlayCardAudio.Keep,
                MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.Card, start: 2, end: 6, cardAudio: MediaOverlayCardAudio.Mute)]
            },
            OverlayProbe(800, 450), ProjectFile(fileId, "card.png", "image/png"));
        using FamilyRenderFixture owner = fixture;

        // Then the brief wins in the plan and the program audio is not gated
        AudioGraph(run).Should().NotContain("volume=");
        run.PlanOutput.GetProperty("mediaOverlays").GetProperty("items")[0].GetProperty("cardAudio").GetString().Should().Be("Keep");
    }

    [Fact]
    public async Task A_mixed_video_overlay_now_mixes_its_audio_at_the_bounded_level()
    {
        // Given a quiet mixed-audio video inset over 2 to 6 seconds
        Guid fileId = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"),
            c => c with { MediaOverlays = [ConfiguredOverlay(fileId, MediaOverlayForm.PictureInPicture, start: 2, end: 6, audio: MediaOverlayAudio.Mixed, volume: MediaOverlayVolume.Quiet)] },
            OverlayProbe(320, 240, video: true), ProjectFile(fileId, "clip.mp4", "video/mp4"));
        using FamilyRenderFixture owner = fixture;

        // Then the video loops under the inset, the plan reports Mixed at Quiet over the 2 second content and the overlay's audio is mixed in at its delay
        string.Join(" ", FlagsBeforeInput(OverlayRegion(run), 1)).Should().Contain("-stream_loop -1");
        JsonElement mediaOverlays = run.PlanOutput.GetProperty("mediaOverlays");
        mediaOverlays.TryGetProperty("warnings", out _).Should().BeFalse("audio_mixed_pending is gone once Mixed is implemented");
        JsonElement item = mediaOverlays.GetProperty("items")[0];
        item.GetProperty("audio").GetString().Should().Be("Mixed");
        item.GetProperty("audioLevel").GetString().Should().Be("Quiet");
        item.GetProperty("contentDurationSec").GetDouble().Should().Be(2);
        string audio = AudioGraph(run);
        audio.Should().Contain("adelay=2000|2000").And.Contain("amix=");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_engine_run_with_a_card_and_an_inset_puts_both_on_the_run_timeline_and_a_refold_matches(bool still)
    {
        // Given a card over 1 to 3 seconds and a bordered top-left inset over 4 to 8 seconds, as pictures or as videos
        Guid cardFile = Guid.NewGuid(), insetFile = Guid.NewGuid();
        (PlanToRenderRun run, FamilyRenderFixture fixture) = await RenderAsync(
            ReelCompileFixture.SingleSourceArtifact(10.0), ReelCompileFixture.DecisionJson("s0"),
            c => c with
            {
                MediaOverlays =
                [
                    ConfiguredOverlay(cardFile, MediaOverlayForm.Card, 1, 3, cardAudio: MediaOverlayCardAudio.Mute),
                    new VideoMediaOverlay(new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: insetFile), Form: MediaOverlayForm.PictureInPicture,
                        Anchor: MediaOverlayAnchor.TopLeft, Size: MediaOverlaySize.Medium, Border: MediaOverlayBorder.Light, StartSec: 4, EndSec: 8)
                ]
            },
            path => Path.GetFileName(path).StartsWith("media-overlay-", StringComparison.Ordinal)
                ? still ? new MediaProbeResult(0, 0, 0, 800, 450, "png", null, null) : new MediaProbeResult(10, 30, 1, 800, 450, "h264", null, null)
                : null,
            ProjectFile(cardFile, still ? "picture.png" : "clip.mp4", still ? "image/png" : "video/mp4"),
            ProjectFile(insetFile, still ? "picture.png" : "clip.mp4", still ? "image/png" : "video/mp4"));
        using FamilyRenderFixture owner = fixture;

        // Then the committed timeline holds a clip for each overlay and the anchors the run rebuilds are the ones it committed with
        ReelBolt.Shared.Editing.MediaClip[] clips = [.. run.Document!.Tracks.SelectMany(t => t.Items).OfType<ReelBolt.Shared.Editing.MediaClip>().Where(c => c.Overlay is not null).OrderBy(c => c.RecordIn)];
        clips.Select(c => c.Overlay!.Form).Should().Equal("card", "pictureInPicture");
        clips[0].AssetRef.ProjectFileId.Should().Be(cardFile);
        clips[1].AssetRef.ProjectFileId.Should().Be(insetFile);
        (clips[0].RecordIn, clips[0].RecordOut).Should().Be((30L, 90L));
        (clips[1].RecordIn, clips[1].RecordOut).Should().Be((120L, 240L));
        clips[1].Border.Should().NotBeNull("the inset's border is carried");
        clips[1].Overlay!.SafeMargin.Should().Be(0.04);
        clips.Select(c => c.Hold).Should().AllBeEquivalentTo(still);
        ReelBolt.Shared.Workflows.RunTimeline.RunTimelineMediaOverlays.Read(run.Plan.Output).Should().HaveCount(2, "the plan output keeps both placements");
        foreach (string id in new[] { "mo0", "mo1" })
            System.Text.Json.JsonSerializer.Serialize(run.StoredAnchors!.MediaOverlay(id)).Should().Be(System.Text.Json.JsonSerializer.Serialize(run.PlannedAnchors!.MediaOverlay(id)));
    }
}
