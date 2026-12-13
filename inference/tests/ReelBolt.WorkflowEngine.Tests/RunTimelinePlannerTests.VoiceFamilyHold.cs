#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private sealed record HoldShot(double Length, byte[] Held, byte[] Last);

    private static async Task<HoldShot> RenderHoldAsync(double lineEndSec)
    {
        using TempDir dir = new("hold-");
        string film = Path.Combine(dir.Path, "film.mp4");
        VoiceFamilyRealMedia.Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", film);
        string voice = VoiceFamilyRealMedia.Sine(Path.Combine(dir.Path, "voice.wav"), 880, lineEndSec - 1.0);
        VideoAnalysisMedia media = new(2, 30, 1, 320, 180, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], ["s1"], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: Guid.NewGuid())]);
        string voiceover = VoiceFamilyOutputJson(VoiceLine("L1", 1.0, lineEndSec - 1.0, VoiceFamilyLineKeyA));
        HoldShot? shot = null;
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            artifact, BuildDecisionJson(("s1", "s1", "keep")), voiceover,
            realSource: key => key.Contains(VoiceFamilyDigest(VoiceFamilyLineKeyA), StringComparison.Ordinal) ? voice : film,
            inspect: r =>
            {
                if (r.Delivered is null) return;
                double length = VoiceFamilyRealMedia.Seconds(r.Delivered);
                double heldAt = Math.Min(2.0 + ((length - 2.0) * 0.6), length - 0.05);
                shot = new HoldShot(length, MediaOverlayParityRealFfmpegTests.Frame(r.Delivered, heldAt), MediaOverlayParityRealFfmpegTests.Frame(r.Delivered, 1.95));
            });
        VoiceFamilyRenderCompleted(run);
        shot.Should().NotBeNull(run.Diagnostics);
        return shot!;
    }

    [X264Theory]
    [InlineData(0.5)]
    [InlineData(1.2)]
    public async Task Voice_hold_the_last_picture_is_held_until_a_line_that_runs_past_the_cut_is_done(double holdSec)
    {
        // Given a 2s moving picture and a line that ends holdSec past it, less the 0.25s tail
        double lineEndSec = 2.0 + holdSec - 0.25;

        // When the plan is rendered from its run timeline by real ffmpeg
        HoldShot shot = await RenderHoldAsync(lineEndSec);

        // Then the delivered film is the picture plus the hold, and the held frames are the last picture
        shot.Length.Should().BeApproximately(2.0 + holdSec, (1 / 30.0) + 1e-6, "the delivered length");
        MediaOverlayParityRealFfmpegTests.MaxDiff(shot.Held, shot.Last).Should().BeLessThan(40, "the held frame is the last picture");
    }

    [X264Fact]
    public async Task Voice_hold_a_line_that_fits_the_picture_adds_no_hold()
    {
        // Given a line that ends, with its tail, inside the 2s picture
        // When the plan is rendered from its run timeline by real ffmpeg
        HoldShot shot = await RenderHoldAsync(1.6);

        // Then the delivered film is the picture's own length
        shot.Length.Should().BeApproximately(2.0, (1 / 30.0) + 1e-6);
    }
}
