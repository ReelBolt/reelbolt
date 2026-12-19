using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class OnScreenTextSegmentationTests : IDisposable
{
    private readonly string _directory = TextClips.NewScratch();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private async Task<OnScreenTextProducer.TextMeasure> MeasureAsync(string path)
    {
        MediaProbeResult probe = await TextClips.ProbeAsync(path);
        string scratch = Path.Combine(_directory, "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        return await TextClips.Producer().MeasureAsync(path, probe, scratch, CancellationToken.None);
    }

    private static string Centre => "(w-text_w)/2";

    private static string Band => "h-140";

    [TextClipFact]
    public async Task Captions_replaced_in_the_same_place_are_one_segment_each_with_exact_frames_over_moving_video()
    {
        string path = TextClips.Make(_directory, "captions", TextClips.Moving, 150,
            new TextOverlay("so we begin here", 10, 29, Centre, Band),
            new TextOverlay("and then it moves on", 30, 49, Centre, Band),
            new TextOverlay("until the next one", 50, 69, Centre, Band),
            new TextOverlay("this is another line", 70, 89, Centre, Band),
            new TextOverlay("and the last caption", 90, 109, Centre, Band));

        OnScreenTextProducer.TextMeasure measure = await MeasureAsync(path);

        measure.Segments.Select(s => (s.StartFrame, s.EndFrame)).Should().Equal((10, 29), (30, 49), (50, 69), (70, 89), (90, 109));
        measure.Segments.Should().OnlyContain(s => s.PrecisionFrames == 1);
        measure.Segments.Should().OnlyContain(s => s.Box.Y > 0.7 && s.Box.Y + s.Box.H < 0.95);
    }

    [TextClipFact]
    public async Task A_title_held_for_seconds_and_a_lower_third_at_once_are_two_segments_in_two_regions()
    {
        string path = TextClips.Make(_directory, "title", TextClips.Moving, 150,
            new TextOverlay("The Title Of It All", 25, 124, Centre, "(h-text_h)/2", 64),
            new TextOverlay("Jane Doe, narrator", 50, 99, "60", "h-90", 40));

        OnScreenTextProducer.TextMeasure measure = await MeasureAsync(path);

        measure.Segments.Should().HaveCount(2);
        TextSegment title = measure.Segments.Single(s => s.Box.Y < 0.6);
        TextSegment lowerThird = measure.Segments.Single(s => s.Box.Y >= 0.6);
        (title.StartFrame, title.EndFrame).Should().Be((25, 124));
        (lowerThird.StartFrame, lowerThird.EndFrame).Should().Be((50, 99));
        title.PrecisionFrames.Should().Be(1);
    }

    [TextClipFact]
    public async Task A_clip_with_no_text_gives_zero_segments_and_says_it_looked()
    {
        string path = TextClips.Make(_directory, "none", TextClips.Moving, 150);

        OnScreenTextProducer.TextMeasure measure = await MeasureAsync(path);

        measure.Samples.Should().BeGreaterThan(20);
        measure.Segments.Should().BeEmpty();
    }

    [TextClipFact]
    public async Task Fast_motion_and_flickering_noise_without_text_give_no_segments()
    {
        OnScreenTextProducer.TextMeasure noisy = await MeasureAsync(TextClips.Make(_directory, "noisy", TextClips.Noisy, 150));
        OnScreenTextProducer.TextMeasure moving = await MeasureAsync(TextClips.Make(_directory, "moving", TextClips.Moving, 150));

        noisy.Segments.Should().BeEmpty();
        moving.Segments.Should().BeEmpty();
    }

    [TextClipFact]
    public async Task Text_over_a_plain_picture_is_found_at_the_frame_it_appears_and_disappears()
    {
        string path = TextClips.Make(_directory, "flat", TextClips.Flat, 125, new TextOverlay("Plain background words", 33, 81, Centre, "(h-text_h)/2"));

        OnScreenTextProducer.TextMeasure measure = await MeasureAsync(path);

        measure.Segments.Select(s => (s.StartFrame, s.EndFrame)).Should().Equal((33, 81));
    }

    [TextClipFact]
    public async Task Text_that_runs_to_the_last_frame_ends_on_the_last_frame()
    {
        string path = TextClips.Make(_directory, "tail", TextClips.Moving, 100, new TextOverlay("until the very end", 41, 99, Centre, Band));

        OnScreenTextProducer.TextMeasure measure = await MeasureAsync(path);

        measure.Segments.Select(s => (s.StartFrame, s.EndFrame)).Should().Equal((41, 99));
    }
}
