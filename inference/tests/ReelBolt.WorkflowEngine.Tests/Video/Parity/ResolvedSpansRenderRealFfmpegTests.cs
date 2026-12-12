#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.SeamParityRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The compile's resolved spans against the compile, with real ffmpeg. One source holds four stretches of one second (red, green, blue, yellow, each with
/// its own tone). The compile path is <see cref="TransitionFilterBuilder"/> over the resolved spans; the timeline path is the compile's own kept spans
/// (<see cref="RunTimelinePlanner.BuildResolvedSpans"/>) and kept plan through the cut translator, the fold and the full render. A span the decision
/// has no keep behind (a coalesced pair, the pieces of one keep) lays one clip and holds its seam on its real edge; the picture (mean colour of the left
/// and right half of a frame, which are two crops of it) and the sound (mean level of a window) are compared before, inside and after each seam, and a
/// timeline with another word, another length, no seam or the decision's own keeps must be seen as different.
/// </summary>
public class ResolvedSpansRenderRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private readonly string _work = Path.Combine(Path.GetTempPath(), "spans-parity-" + Guid.NewGuid().ToString("N"));

    public ResolvedSpansRenderRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Source()
    {
        string source = Path.Combine(_work, "source.mp4");
        if (File.Exists(source)) return source;
        string[] colours = ["0xd02020", "0x20d020", "0x2030d0", "0xd0d020"];
        List<string> args = [];
        foreach (string c in colours) args.AddRange(["-f", "lavfi", "-i", $"color=c={c}:s=320x180:r=30:d=1"]);
        foreach (int hz in new[] { 330, 660, 990, 1320 }) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={hz}:sample_rate=48000:duration=1"]);
        args.AddRange(["-filter_complex", "[0:v][1:v][2:v][3:v]concat=n=4:v=1:a=0[v];[4:a][5:a][6:a][7:a]concat=n=4:v=0:a=1,aformat=channel_layouts=stereo[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-y", source]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(args.ToArray());
        return source;
    }

    private static ResolvedSpan Span(double start, double end, params string[] origins) =>
        new(start, end, start, end, (long)(start * 30), (long)(end * 30), 0, origins);

    private const double ResolvedPictureLimit = 2, ResolvedSoundLimit = 0.5;

    private static SeamPlan Blend(int index, double seconds, string word) => new(index, SeamTreatment.Dissolve, seconds, seconds, word, 0, "test");

    public sealed record Case(string Name, IReadOnlyList<ResolvedSpan> Spans, IReadOnlyList<SeamPlan> Seams, string[] Keeps);

    private static readonly Case Split = new("split", [Span(0, 1, "k1"), Span(1, 2, "k1"), Span(2, 3, "k1")], [Blend(0, 0.3, "fade"), Blend(1, 0.4, "wipeleft")], ["k1"]);
    private static readonly Case Coalesced = new("coalesced", [Span(0, 2, "k1", "k2"), Span(3, 4, "k3")], [Blend(0, 0.5, "fadeblack")], ["k1", "k2", "k3"]);

    private static IReadOnlyList<AnchorResolvedSpan> Kept(Case c) =>
        RunTimelinePlanner.BuildResolvedSpans(c.Spans, OutputTimeline.Build(c.Spans, c.Seams));

    private string CompileFile(Case c)
    {
        string output = Path.Combine(_work, "compile-" + Guid.NewGuid().ToString("N") + ".mp4");
        OutputTimeline timeline = OutputTimeline.Build(c.Spans, c.Seams);
        string prep = string.Concat(c.Spans.Select((s, i) =>
            $"[0:v]trim={s.SnappedStart:0.###}:{s.SnappedEnd:0.###},setpts=PTS-STARTPTS[v{i}];[0:a]atrim={s.SnappedStart:0.###}:{s.SnappedEnd:0.###},asetpts=PTS-STARTPTS[a{i}];"));
        string chain = string.Join(';', TransitionFilterBuilder.BuildSegmentedTransitions(
            c.Seams, timeline, c.Spans.Count, true, i => $"[v{i}]", i => $"[a{i}]", "[vo]", "[ao]").FilterParts);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", Source(), "-filter_complex", prep + chain, "-map", "[vo]", "-map", "[ao]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-y", output]);
        return output;
    }

    private static VideoAnalysisArtifact Artifact(string[] keeps)
    {
        VideoAnalysisMedia media = new(4, 30, 1, 320, 180, "h264", "aac");
        return new VideoAnalysisArtifact(
            2, media, [.. keeps.Select((k, i) => new VideoAnalysisShot(k, i, i + 1))], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
    }

    private static VideoEditDecisionOutput Decision(string[] keeps) =>
        new() { Keep = [.. keeps.Select(k => new VideoEditKeepSpan { FromId = k, ToId = k })] };

    private static (EditTimeline Document, TimelineFoldResult Fold) Fold(Case c, bool withSpans, bool withSeams, Func<SeamPlan, SeamPlan>? change = null)
    {
        FootageAnchors anchors = new(Artifact(c.Keeps));
        IReadOnlyList<AnchorResolvedSpan> kept = Kept(c);
        IReadOnlyList<SeamPlan> seams = [.. c.Seams.Select(s => change?.Invoke(s) ?? s)];
        if (withSpans) anchors.SetResolvedSpans(kept);
        if (withSeams && RunTimelinePlanner.BuildProgramPlan(new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1), null, null, seams, c.Spans) is { } plan) anchors.SetProgramPlan(plan);
        TranslatorAuthor author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, author.Step, Guid.NewGuid());
        TranslationResult cut = CutTranslator.Translate(author, Decision(c.Keeps), null, withSpans ? kept : null);
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, cut.Actions);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        return (fold.Document with { Name = "spans" }, fold);
    }

    private async Task<string> TimelineFile(Case c, bool withSpans = true, bool withSeams = true, Func<SeamPlan, SeamPlan>? change = null)
    {
        (EditTimeline document, TimelineFoldResult fold) = Fold(c, withSpans, withSeams, change);
        fold.Dropped.Should().BeEmpty();
        Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(Source(), "film|1", new MediaProbeResult(4, 30, 1, 320, 180, "h264", "aac", 48000)) };
        FfmpegVideoToolRunner runner = new(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 },
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    /// <summary>Renders a document whose footage is the 320x180 film file with the timeline renderer, into <paramref name="directory"/>.</summary>
    internal static async Task<string> RenderDocumentAsync(EditTimeline document, string source, string directory)
    {
        AssetRef film = new(AssetRefKind.ProjectFile, document.Tracks.SelectMany(t => t.Items.OfType<MediaClip>()).First().AssetRef.ProjectFileId, null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [film] = new LocalAsset(source, "film|1", new MediaProbeResult(4, 30, 1, 320, 180, "h264", "aac", 48000)) };
        FfmpegVideoToolRunner runner = new(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 },
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(directory, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(directory, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    private static double[] Times(Case c)
    {
        OutputTimeline timeline = OutputTimeline.Build(c.Spans, c.Seams);
        List<double> times = [0.2];
        foreach (SeamPlan seam in c.Seams)
        {
            double at = timeline.Placements[seam.SeamIndex + 1].OutputStartSec;
            times.AddRange([at - 0.3, at + seam.OverlapSec / 2, at + seam.OverlapSec + 0.3]);
        }

        times.Add(timeline.Placements[^1].OutputEndSec - 0.2);
        return [.. times.Where(t => t > 0)];
    }

    private async Task<(Seen Compile, Seen Timeline)> BothAsync(Case c, Func<Task<string>> timeline)
    {
        double[] times = Times(c);
        return (Look(CompileFile(c), times), Look(await timeline(), times));
    }

    public static IEnumerable<object[]> Cases() => [[Split], [Coalesced]];

    [X264Theory]
    [MemberData(nameof(Cases))]
    public async Task Every_seam_of_a_resolved_span_the_decision_has_no_keep_behind_is_laid_as_the_compile_does(Case c)
    {
        (Seen compile, Seen timeline) = await BothAsync(c, () => TimelineFile(c));
        (double picture, double sound, double length) = Gap(compile, timeline);
        Note("resolved " + c.Name, (picture, sound, length));
        picture.Should().BeLessThan(ResolvedPictureLimit, $"{c.Name}: the picture, measured gap {picture:0.0}");
        sound.Should().BeLessThan(ResolvedSoundLimit, $"{c.Name}: the sound, measured gap {sound:0.0}");
        length.Should().BeLessThan(LengthLimit, $"{c.Name}: the program is as long as the compile's");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void One_clip_is_laid_for_each_resolved_span_and_each_seam_sits_on_the_edge_of_two_adjacent_clips(Case c)
    {
        (EditTimeline document, TimelineFoldResult fold) = Fold(c, withSpans: true, withSeams: true);
        fold.Dropped.Should().BeEmpty();
        Track video = document.Tracks.Single(t => t.Kind == TrackKind.Video);
        MediaClip[] clips = [.. video.Items.OfType<MediaClip>().OrderBy(x => x.RecordIn)];
        clips.Should().HaveCount(c.Spans.Count, "one clip per resolved span, whatever the decision's keeps were");
        clips.Select(x => x.SourceIn).Should().Equal(c.Spans.Select((s, i) => s.StartFrame + (i > 0 ? (long)Math.Round(c.Seams[i - 1].OverlapSec * 30) : 0)),
            "a blend pulls the incoming clip back by its overlap, and nothing else moves a clip's source");
        video.Items.OfType<Transition>().Should().HaveCount(c.Seams.Count(s => s.Treatment != SeamTreatment.HardCut));
    }

    [Fact]
    public void Without_the_kept_spans_the_decisions_own_keeps_lay_a_different_number_of_clips_and_the_seams_are_not_placed()
    {
        (EditTimeline split, _) = Fold(Split, withSpans: false, withSeams: true);
        split.Tracks.Single(t => t.Kind == TrackKind.Video).Items.OfType<MediaClip>().Should().HaveCount(1, "the decision has one keep behind the three resolved spans");
        (EditTimeline coalesced, _) = Fold(Coalesced, withSpans: false, withSeams: true);
        coalesced.Tracks.Single(t => t.Kind == TrackKind.Video).Items.OfType<MediaClip>().Should().HaveCount(3, "the decision's keeps are not the compile's spans");
    }

    [X264Fact]
    public async Task A_timeline_with_another_word_length_or_no_seam_or_the_decisions_own_keeps_is_seen_as_different()
    {
        Case c = Split;
        foreach ((string what, Func<Task<string>> timeline, bool soundDiffers) in new (string, Func<Task<string>>, bool)[]
        {
            ("another word", () => TimelineFile(c, change: s => s with { XfadeTransition = "slidedown" }), false),
            ("0.2 s longer", () => TimelineFile(c, change: s => s.SeamIndex == 1 ? s with { DurationSec = s.DurationSec + 0.2, OverlapSec = s.OverlapSec + 0.2 } : s), true),
            ("no seam", () => TimelineFile(c, withSeams: false), true),
        })
        {
            (Seen compile, Seen seen) = await BothAsync(c, timeline);
            (double picture, double sound, double length) = Gap(compile, seen);
            Note("resolved mutation " + what, (picture, sound, length));
            (picture > ResolvedPictureLimit * 1.5 || length > LengthLimit * 2).Should().BeTrue($"{what}: picture gap {picture:0.0}, length gap {length:0.000}");
            if (soundDiffers) sound.Should().BeGreaterThan(ResolvedSoundLimit * 2, $"{what}: the sound gap {sound:0.0}");
        }
    }
}
