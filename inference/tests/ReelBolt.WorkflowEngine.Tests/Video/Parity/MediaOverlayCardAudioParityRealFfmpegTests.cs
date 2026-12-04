#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The card's audio default against the compile, with real ffmpeg on a tone. The compile path is its own last mix stage: the program mix
/// through <see cref="VideoCompileStepExecutor.BuildMediaOverlayCardMuteExpression"/>, then (for an overlay that mixes its own sound) the
/// overlay's branch and mix stage. The timeline path is the compile's kept record through the fold (the program's audio tracks go to the mute
/// floor over the card's window) and the timeline's own mix. The level (mean volume, dB) is compared before, inside and after the window.
/// </summary>
public class MediaOverlayCardAudioParityRealFfmpegTests
{
    private const int W = 320, H = 180;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid ContentFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile, null);
    private static readonly AssetRef Content = new(AssetRefKind.ProjectFile, ContentFile, null);
    private static readonly (double From, double To)[] Spans = [(0.1, 0.4), (0.7, 1.3), (1.6, 1.9)];

    /// <summary>The mean volume (dB) of the audio of <paramref name="file"/> between two times; -91 when it is digital silence.</summary>
    private static double MeanDb(string file, double from, double to)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        m.Success.Should().BeTrue(err);
        return m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private sealed record Rendered(string Compile, string Timeline);

    private static async Task<Rendered> RenderBothAsync(string dir, bool mixed, MediaOverlayVolume volume, Func<AnchorMediaOverlay, AnchorMediaOverlay>? mutate = null, Func<EditTimeline, EditTimeline>? alter = null)
    {
        string source = Path.Combine(dir, "base.mp4"), content = Path.Combine(dir, "content.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-shortest", "-y", source]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x2060e0:s={W}x{H}:r=30:d=2", "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-shortest", "-y", content]);

        ResolvedMediaOverlay resolved = new("mo0", MediaOverlayForm.Card, 0, 0, 0, W, H, 1, MediaOverlayBorder.None, 0.5, 1.5, false, "content");
        AnchorMediaOverlay record = MediaOverlayTranslator.Describe(
            resolved, ContentFile, true, 2, MediaOverlayAnchor.Center, MediaOverlaySize.Medium, MediaOverlayBorder.None, 0.04, mixed, volume, true, false, W, H);

        // Compile: the program mix through the card mute, then the overlay's own sound when it mixes it.
        string compile = Path.Combine(dir, "compile.wav");
        string chain = $"[0:a]volume=eval=frame:volume='{VideoCompileStepExecutor.BuildMediaOverlayCardMuteExpression([(0.5, 1.5)])}'[amut]";
        if (mixed)
            chain += ";" + MediaOverlayFilterBuilder.BuildAudioBranch(resolved, 1, volume, "[moa0]") + ";" + MediaOverlayFilterBuilder.BuildAudioMixStage("[amut]", ["[moa0]"], "[aovl]");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-i", content, "-filter_complex", chain, "-map", mixed ? "[aovl]" : "[amut]", "-ar", "48000", "-ac", "2", "-y", compile]);

        // Timeline: the fold over a document with the film's audio on its own track.
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddMediaOverlay(mutate?.Invoke(record) ?? record);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. MediaOverlayTranslator.Translate(Author, [record]).Actions]);
        EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
        Track film = new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "base", 0, 60, Source)]);
        Track sound = new(Guid.Parse("20000000-0000-4000-8000-000000000002"), TrackKind.Audio, "A1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000002"), "tone", 0, 60, Source)]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed with { Tracks = [.. seed.Tracks, sound] }, [batch]);
        fold.Dropped.Should().BeEmpty();
        EditTimeline doc = fold.Document with { Tracks = [film, .. fold.Document.Tracks] };
        if (alter is not null) doc = alter(doc);
        MediaProbeResult probe = new(2, 30, 1, W, H, "h264", "aac", null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Source] = new LocalAsset(source, "base|1", probe),
            [Content] = new LocalAsset(content, "content|1", probe),
        };
        ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), doc.Settings);
        string timeline = Path.Combine(dir, "timeline.wav");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(doc, null), render, assets, timeline, 2, doc.Tracks, doc.Buses));
        return await Task.FromResult(new Rendered(compile, timeline));
    }

    private static async Task<(double Before, double Inside, double After, double CBefore, double CInside, double CAfter)> LevelsAsync(bool mixed, MediaOverlayVolume volume, Func<AnchorMediaOverlay, AnchorMediaOverlay>? mutate = null, Func<EditTimeline, EditTimeline>? alter = null)
    {
        string dir = Directory.CreateTempSubdirectory("media-overlay-audio-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, mixed, volume, mutate, alter);
            double[] t = [.. Spans.Select(s => MeanDb(r.Timeline, s.From, s.To))];
            double[] c = [.. Spans.Select(s => MeanDb(r.Compile, s.From, s.To))];
            return (t[0], t[1], t[2], c[0], c[1], c[2]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(false, MediaOverlayVolume.Balanced)]
    [InlineData(true, MediaOverlayVolume.Quiet)]
    [InlineData(true, MediaOverlayVolume.Balanced)]
    [InlineData(true, MediaOverlayVolume.Prominent)]
    public async Task A_card_that_mutes_the_film_sounds_as_the_compile_sounds(bool mixed, MediaOverlayVolume volume)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        var l = await LevelsAsync(mixed, volume);
        l.Before.Should().BeApproximately(l.CBefore, 0.3, "the film's own sound before the card");
        l.After.Should().BeApproximately(l.CAfter, 0.3, "the film's own sound after the card");
        l.CBefore.Should().BeGreaterThan(-40, "the base is audible");
        if (mixed) l.Inside.Should().BeApproximately(l.CInside, 0.5, "only the overlay's own sound, at the compile's level, is heard in the card");
        else
        {
            l.CInside.Should().BeLessThan(-80, "the compile silences the card");
            // Relative to the measured level of the same tone outside the card: the timeline's floor is 60 dB under it (a gain of 0.001), so
            // it passes a bound 55 dB under the baseline and a floor of 40 dB under it would not.
            l.Inside.Should().BeLessThan(l.Before - 55, "the timeline's mute floor is 60 dB under the film's own level");
            l.Inside.Should().BeGreaterThan(l.Before - 65, "and it is the 60 dB floor, not a deeper one");
        }
    }

    /// <summary>The comparison must be able to fail: no card mute, or another level for the overlay's own sound, is seen as different.</summary>
    [Fact]
    public async Task A_timeline_that_does_not_mute_or_mixes_at_another_level_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        var unmuted = await LevelsAsync(false, MediaOverlayVolume.Balanced, o => o with { CardMute = false });
        Math.Abs(unmuted.Inside - unmuted.CInside).Should().BeGreaterThan(20, "a timeline that leaves the film's sound under the card is not the compile's");
        var louder = await LevelsAsync(true, MediaOverlayVolume.Balanced, o => o with { GainDb = 0 });
        Math.Abs(louder.Inside - louder.CInside).Should().BeGreaterThan(3, "a different level for the overlay's own sound is heard");
        EditTimeline Floor40(EditTimeline d) => d with
        {
            Tracks = [.. d.Tracks.Select(t => t.GainDb?.Keys is { } keys
                ? t with { GainDb = new Keyframed<double>(t.GainDb.Value, [.. keys.Select(k => k.Value == -60 ? new Keyframe<double>(k.Frame, -40, k.Interp) : k)]) }
                : t)]
        };
        var shallow = await LevelsAsync(false, MediaOverlayVolume.Balanced, null, Floor40);
        (shallow.Inside < shallow.Before - 55).Should().BeFalse("a mute floor of 40 dB under the film's level fails the bound the 60 dB floor passes");
        var silent = await LevelsAsync(true, MediaOverlayVolume.Balanced, o => o with { Audio = "mute" });
        Math.Abs(silent.Inside - silent.CInside).Should().BeGreaterThan(10, "an overlay left silent does not match one that mixes its sound");
    }
}
