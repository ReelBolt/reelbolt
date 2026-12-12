#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.MediaOverlayRenderRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

public class FadesOverOverlayRenderRealFfmpegTests
{
    private static OverlaySpec CardOf(Guid id, bool still, string dir)
    {
        string file = System.IO.Path.Combine(dir, still ? "card.png" : "card.mp4");
        if (still) Ff("-f", "lavfi", "-i", "color=c=0x20d020:s=640x360:d=1", "-frames:v", "1", file);
        else Ff("-f", "lavfi", "-i", "color=c=0x20d020:s=640x360:r=30:d=6", "-c:v", "libx264", "-pix_fmt", "yuv420p", file);
        return new OverlaySpec(id, still ? "card.png" : "card.mp4", still ? "image/png" : "video/mp4", file);
    }

    private static VideoMediaOverlay KeptCard(Guid id) =>
        new(new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: id), Form: MediaOverlayForm.Card, StartSec: 3, EndSec: 6, CardAudio: MediaOverlayCardAudio.Keep);

    private static RunTimelineStepConfig WithFades(RunTimelineStepConfig c) => c with
    {
        ProgramFadeInMs = 500,
        ProgramFadeOutMs = 800,
        ProgramAudioFadeInMs = 400,
        ProgramAudioFadeOutMs = 600
    };

    private static double Level((int R, int G, int B) p) => (p.R + p.G + p.B) / 3.0;

    private static async Task<Rendered> RenderWithCardAsync(bool still, Func<RunTimelineStepConfig, RunTimelineStepConfig> also, Func<VideoAnalysisArtifact, VideoAnalysisArtifact>? artifact = null)
    {
        string dir = System.IO.Directory.CreateTempSubdirectory("fades-over-card-").FullName;
        Guid card = Guid.NewGuid();
        return await RenderAsync([CardOf(card, still, dir)], [KeptCard(card)], also, artifact);
    }

    [FfmpegTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_program_fades_play_over_a_picture_shown_over_the_film(bool still)
    {
        // Given a kept card at 3-6 s and program fades
        using Rendered rendered = await RenderWithCardAsync(still, WithFades);
        string film = rendered.Delivered;

        // When the picture is read through the film
        double start = Level(Pixel(film, 0.05, 320, 180));
        double mid = Level(Pixel(film, 1.5, 320, 180));
        double card = Level(Pixel(film, 4.0, 320, 180));
        double end = Level(Pixel(film, 5.95, 320, 180));

        // Then it fades in from black and out over the card
        start.Should().BeLessThan(mid / 3, "the fade-in starts from black");
        Pixel(film, 4.0, 320, 180).G.Should().BeGreaterThan(150, "the green card shows at 4 s");
        end.Should().BeLessThan(card / 3, "the fade-out darkens the card too");

        // And the sound fades in and out around the kept card
        MeanVolumeDb(film, 0.02, 0.08, "volumedetect").Should().BeLessThan(MeanVolumeDb(film, 1.4, 0.2, "volumedetect") - 6);
        MeanVolumeDb(film, 5.8, 0.1, "volumedetect").Should().BeLessThan(MeanVolumeDb(film, 5.1, 0.1, "volumedetect") - 6);
    }

    [FfmpegFact]
    public async Task A_speed_ramp_over_a_still_card_plays_with_the_card_and_the_fades()
    {
        // Given a ramp on an event at 1.5 s under the card
        static VideoAnalysisArtifact Ramped(VideoAnalysisArtifact a) => a with
        {
            Events = [new VideoAnalysisRenderEvent("e0", "event", "event", 45, 1.5, 0, null, "Flash", "local", 0.9, null)],
            OfferedEventIds = ["e0"]
        };

        // When it is planned and rendered
        using Rendered rendered = await RenderWithCardAsync(true, c => WithFades(c) with { SpeedRamps = [new SpeedRampRequest("e0")] }, Ramped);

        // Then the ramp is reported and the card still shows
        rendered.Run.PlanOutput.TryGetProperty("speedRamps", out _).Should().BeTrue();
        Pixel(rendered.Delivered, 4.0, 320, 180).G.Should().BeGreaterThan(150, "the green card shows at 4 s");
        Level(Pixel(rendered.Delivered, 0.05, 320, 180)).Should().BeLessThan(30, "the fade-in still starts from black");
    }
}
