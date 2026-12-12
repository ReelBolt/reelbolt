#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// T-006: video-overlay specifics — loop/end pacing, the program frame rate, and Muted vs Mixed
/// audio (docs/design/picture-overlay.md §5.5). Each encode is an exact first-party argv/filtergraph
/// assertion through <see cref="RunTimelinePlanFixture"/>; no real ffmpeg runs.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class MediaOverlayVideoLoopTests
{
    private static readonly Guid ProjectId = RunTimelineReelFeatureTests.ProjectId;

    // ==========================================================================================
    // Loop and end
    // ==========================================================================================

    // ==========================================================================================
    // Frame rate
    // ==========================================================================================

    // ==========================================================================================
    // Muted / Mixed audio
    // ==========================================================================================

    [Fact]
    public async Task A_silent_mixed_source_degrades_to_muted_and_is_reported_not_failed()
    {
        var fixture = SingleSourceVideoOverlay(
            durationSec: 2, loop: MediaOverlayLoop.Loop, start: 2, end: 6,
            audio: MediaOverlayAudio.Mixed, volume: MediaOverlayVolume.Quiet, audioCodec: null);

        StepExecutionResult result = await fixture.RunAsync(RunTimelinePlanFixture.DecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        JsonObject node = fixture.Output!["mediaOverlays"]!.AsObject();
        node["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).Should().Contain("audio_missing");
        Item(fixture)["audio"]!.GetValue<string>().Should().Be("Muted");
    }

    [Fact]
    public void Mixed_levels_map_to_their_bounded_dB_and_clamp()
    {
        MediaOverlayFilterBuilder.VolumeDb(MediaOverlayVolume.Quiet).Should().Be(-12);
        MediaOverlayFilterBuilder.VolumeDb(MediaOverlayVolume.Balanced).Should().Be(-6);
        MediaOverlayFilterBuilder.VolumeDb(MediaOverlayVolume.Prominent).Should().Be(0);

        MediaOverlayFilterBuilder.ClampVolumeDb(-40).Should().Be(-18);
        MediaOverlayFilterBuilder.ClampVolumeDb(6).Should().Be(0);
        MediaOverlayFilterBuilder.ClampVolumeDb(-9).Should().Be(-9);
    }

    // ==========================================================================================
    // Helpers
    // ==========================================================================================

    private static RunTimelinePlanFixture SingleSourceVideoOverlay(
        double durationSec,
        MediaOverlayLoop loop,
        double start,
        double end,
        MediaOverlayAudio audio = MediaOverlayAudio.Muted,
        MediaOverlayVolume volume = MediaOverlayVolume.Balanced,
        string? audioCodec = "aac",
        int contentFps = 30)
    {
        Guid fileId = Guid.NewGuid();
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.SingleSourceArtifact(10.0));
        fixture.ProjectFiles.Add(ProjectFile(fileId, "clip.mp4", "video/mp4"));
        fixture.ProbeHook = VideoProbe(durationSec, contentFps, audioCodec);
        fixture.Config = c => c with
        {
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            MediaOverlays =
            [
                ConfiguredOverlay(
                    fileId, MediaOverlayForm.PictureInPicture, start: start, end: end,
                    audio: audio, volume: volume, loop: loop)
            ]
        };
        return fixture;
    }

    private static ProjectWorkspaceFile ProjectFile(Guid id, string name, string mime) => new(
        id, ProjectId, name, null, "userFiles",
        $"projects/{ProjectId}/userFiles/{id:D}{Path.GetExtension(name)}", mime, 1024, DateTime.UnixEpoch, null);

    private static VideoMediaOverlay ConfiguredOverlay(
        Guid fileId,
        MediaOverlayForm form,
        double start,
        double end,
        MediaOverlayAudio audio = MediaOverlayAudio.Muted,
        MediaOverlayVolume volume = MediaOverlayVolume.Balanced,
        MediaOverlayCardAudio cardAudio = MediaOverlayCardAudio.Keep,
        MediaOverlayLoop loop = MediaOverlayLoop.Loop) => new(
        new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: fileId),
        Form: form,
        Anchor: MediaOverlayAnchor.BottomRight,
        Size: MediaOverlaySize.Medium,
        OpacityPercent: 100,
        StartSec: start,
        EndSec: end,
        Loop: loop,
        Audio: audio,
        Volume: volume,
        CardAudio: cardAudio);

    private static Func<string, MediaProbeResult?> VideoProbe(
        double durationSec, int fpsNum = 30, string? audioCodec = "aac") =>
        path => Path.GetFileName(path).StartsWith("media-overlay-", StringComparison.Ordinal)
            ? new MediaProbeResult(
                durationSec, fpsNum, 1, 320, 240, "h264", audioCodec,
                audioCodec is null ? null : 48000)
            : null;

    private static JsonObject Item(RunTimelinePlanFixture fixture) =>
        fixture.Output!["mediaOverlays"]!["items"]!.AsArray()[0]!.AsObject();

    private static IEnumerable<string> FlagsBeforeInput(IReadOnlyList<string> args, int inputOrdinal)
    {
        int seen = -1;
        int previousInputEnd = 0;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] != "-i")
                continue;
            seen++;
            if (seen == inputOrdinal)
                return args.Skip(previousInputEnd).Take(i - previousInputEnd);
            previousInputEnd = i + 2; // "-i" plus its path
        }

        return [];
    }
}
