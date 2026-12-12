#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly Guid MultiSourceInsetFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");

    [X264Theory]
    [InlineData(false, "mono", 1)]
    [InlineData(true, "stereo", 2)]
    public async Task Plan_to_render_a_video_over_the_film_leaves_the_layout_when_muted_and_makes_it_stereo_when_mixed(bool mixed, string expectedLayout, int expectedChannels)
    {
        // Given a mono film and a sounding clip laid over it
        using MultiSourceFilmMedia.Work work = new();
        string source = MultiSourceFilmMedia.SingleColourFilm(work.File("source.mp4"), "mono", 6);
        string clip = work.File("inset.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "color=c=0x20d020:s=640x360:r=30:d=6", "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=6",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", "-y", clip]);
        InsertContentRef inset = new(InsertContentRef.ProjectFileKind, ProjectFileId: MultiSourceInsetFile);
        VideoMediaOverlay overlay = mixed
            ? new VideoMediaOverlay(inset, Form: MediaOverlayForm.PictureInPicture, StartSec: 1, EndSec: 4, Audio: MediaOverlayAudio.Mixed, Volume: MediaOverlayVolume.Balanced)
            : new VideoMediaOverlay(inset, Form: MediaOverlayForm.PictureInPicture, StartSec: 1, EndSec: 4);
        VideoAnalysisArtifact artifact = MultiSourceArtifact([("s0", 0.0, 6.0)], 6, audioChannels: 1);

        // When the plan is rendered with real ffmpeg
        MultiSourceFilm film = await MultiSourcePlanAndRenderAsync(
            work, artifact, MultiSourceDecision(("s0", "")),
            new Dictionary<Guid, string> { [MultiSourceFilmFile] = source, [MultiSourceInsetFile] = clip },
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0, MediaOverlays = [overlay] });

        // Then the plan keeps the layout and the film plays it
        MultiSourceAssertRendered(film);
        string kept = RunTimelineProgramPlan.Read(film.Run.Plan.Output)?.AudioLayout ?? "stereo";
        (int channels, string layout) = MultiSourceFilmMedia.AudioLayout(film.Path!);
        string numbers = $"mixed {mixed}: kept layout {kept}; film {layout} {channels}";
        kept.Should().Be(expectedLayout, numbers);
        layout.Should().Be(expectedLayout, numbers);
        channels.Should().Be(expectedChannels, numbers);
    }
}
