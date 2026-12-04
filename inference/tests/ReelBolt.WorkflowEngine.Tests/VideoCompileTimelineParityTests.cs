using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>one small ramp-and-flash decision rendered through VideoCompile AND through the timeline renderer (real ffmpeg), then compared.</summary>
public partial class VideoCompileNarrationAndFormatTests
{
    private const int ParityW = 128, ParityH = 72;

    [RealFfmpegFact]
    public async Task Real_ffmpeg_a_slow_motion_ramp_and_a_flash_render_alike_through_the_compile_and_the_timeline()
    {
        (string work, FfmpegVideoToolRunner runner, IOptions<VideoEditingOptions> options) = NewWork("tlparity");
        try
        {
            // The decision: a 3 s clip (black, then white from 2.0 s), a flash at 0.5 s (e1) and half-speed slow motion for 1 s from 1.0 s (e0).
            string clip = MakeSyncClip(work);
            VideoAnalysisArtifact artifact = WithEvents(SingleSourceArtifact(3.0, ParityW, ParityH), ("e0", 1.0), ("e1", 0.5));
            var fixture = new CompileFixture(artifact, sourcesHaveAudio: true)
            {
                RealToolRunner = runner,
                RealProbe = new FfprobeMediaProbe(runner, options, NullLogger<FfprobeMediaProbe>.Instance),
                SourceFile = clip,
                OutputCopy = Path.Combine(work, "compile.mp4")
            };
            fixture.Config = c => c with
            {
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                Crf = 0,
                SpeedRamps = [new SpeedRampRequest("e0", SpeedRampKind.SlowMo)],
                FlashCues = [new FlashCueRequest("e1")]
            };
            StepExecutionResult compiled = await fixture.RunAsync(BuildDecisionJson("s0"));
            compiled.Status.Should().Be(StepStatus.Completed, because: compiled.ErrorDetails ?? compiled.Output);

            // The same decision as a document: the clip, the flash generator keyed from the compile's tables, then the compile's ramp windows rippled in.
            string timelineOut = await RenderTimelineFromTheFold(work, runner, clip, artifact);

            FramesOf(work, fixture.OutputCopy!).Should().BeCloseTo(FramesOf(work, timelineOut), 3, "same program length (3 s + the 1 s the ramp adds)");

            // The picture's content pattern pins the ramp's timing: the source goes white at 2.0 s, which half speed from 1.0 s puts at 3.0 s.
            double compileWhite = FirstWhiteSec(work, fixture.OutputCopy!), timelineWhite = FirstWhiteSec(work, timelineOut);
            compileWhite.Should().BeApproximately(3.0, 2.5 / 30);
            timelineWhite.Should().BeApproximately(compileWhite, 2.5 / 30, "the timeline changes picture on the same frame as the compile");

            // The sound: same length, and the same loudness envelope (silence, then the tone from the same instant).
            ProbeDuration(work, timelineOut, "a:0").Should().BeApproximately(ProbeDuration(work, fixture.OutputCopy!, "a:0"), 0.1);
            // The SHAPE of the loudness over time must agree (silence, then the tone from the same quarter second). The absolute level is not
            // compared: the timeline mix puts a mono source through its stereo pan law (about -3 dB), which the compile does not; that is a
            // mix-stage difference, not a ramp one.
            double[] envCompile = Normalised(Envelope(work, fixture.OutputCopy!)), envTimeline = Normalised(Envelope(work, timelineOut));
            int windows = Math.Min(envCompile.Length, envTimeline.Length);
            Enumerable.Range(0, windows).Count(w => Math.Abs(envCompile[w] - envTimeline[w]) > 0.15).Should().BeLessThanOrEqualTo(1,
                $"the loudness envelopes agree in shape (compile [{string.Join(' ', envCompile.Select(v => v.ToString("F2", CultureInfo.InvariantCulture)))}], timeline [{string.Join(' ', envTimeline.Select(v => v.ToString("F2", CultureInfo.InvariantCulture)))}])");

            // The level gap (follow-on S14b): the timeline mix is about 3 dB under the compile for a mono source. This catches it growing;
            // S14b tightens the bound to 0.5 dB once the mix stage keeps a mono source's level.
            double loudCompile = Envelope(work, fixture.OutputCopy!).Max(), loudTimeline = Envelope(work, timelineOut).Max();
            Math.Abs(20 * Math.Log10(loudTimeline / loudCompile)).Should().BeLessThan(4.0, "the mono level gap must not grow");

            // Frame difference at three instants: the flash peak, the middle of the slowed window, and after the picture change.
            foreach (double at in new[] { 0.51, 2.0, 3.5 })
            {
                byte[] a = LumaAt(work, fixture.OutputCopy!, at), b = LumaAt(work, timelineOut, at);
                double meanDiff = a.Zip(b, (x, y) => Math.Abs(x - y)).Average();
                meanDiff.Should().BeLessThan(12, $"the two renders show the same picture at {at.ToString(CultureInfo.InvariantCulture)} s (compile mean luma {a.Average(x => (double)x):F1}, timeline {b.Average(x => (double)x):F1})");
            }
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }
    }

    private static TimelineAction ParityAct(TimelineActionKind kind, string[] ids, params (string K, string V)[] words) =>
        new(kind, TimelineActionKinds.DefaultLane(kind) ?? TimelineLane.Notes, ids, words.ToDictionary(w => w.K, w => w.V), "", "test", "agent", Guid.Parse("11111111-1111-1111-1111-111111111111"));

    /// <summary>The timeline of the same decision, built by the fold (keep s0, a flash on e1, slow motion on e0) and rendered by the timeline renderer.</summary>
    private static async Task<string> RenderTimelineFromTheFold(string work, FfmpegVideoToolRunner runner, string clipPath, VideoAnalysisArtifact artifact)
    {
        // The fold needs the source as a project file (the compile fixture reads its own file), so the artifact names one.
        VideoAnalysisArtifact withSource = artifact with { Sources = [new VideoAnalysisSourceInfo(0, "k", artifact.Media, ProjectFileId: Guid.NewGuid())] };
        FootageAnchors anchors = new(withSource);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0,
        [
            ParityAct(TimelineActionKind.KeepSpans, ["s0", "s0"]),
            ParityAct(TimelineActionKind.AddFlash, ["e1"], ("colour", "white"), ("strength", "normal"), ("length", "short")),
            ParityAct(TimelineActionKind.AddRamp, ["e0"], ("ramp", "slowmo"), ("strength", "normal"), ("span", "medium"))
        ]);
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        EditTimeline doc = folded.Document;

        AssetRef asset = anchors.SourceAsset(0)!.Ref;
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [asset] = new LocalAsset(clipPath, "parity|1", new MediaProbeResult(3, 30, 1, ParityW, ParityH, "h264", "aac", 48000))
        };
        string output = Path.Combine(work, "timeline.mp4");
        string scratch = Path.Combine(work, "tl-scratch");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, Guid.NewGuid()) { Clearance = ReelBolt.WorkflowEngine.Tests.StoredClearance.For(doc with { Name = "parity" }) }; // the fold names its document like a run timeline; this test has no censor windows, so it is cleared as a plain stored one
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    /// <summary>The time of the first frame whose picture is bright (the source goes white).</summary>
    private static double FirstWhiteSec(string work, string video)
    {
        string raw = Path.Combine(work, "all-" + Guid.NewGuid().ToString("N") + ".raw");
        RunArgv(work, "ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-i", video, "-vf", "scale=8:4,format=gray", "-f", "rawvideo", raw);
        byte[] frames = File.ReadAllBytes(raw);
        int frame = 32;
        for (int k = 0; k + frame <= frames.Length; k += frame)
        {
            if (frames.Skip(k).Take(frame).Average(x => (double)x) > 200) return k / frame / 30.0;
        }

        return double.NaN;
    }

    private static double[] Normalised(double[] values)
    {
        double max = values.Length == 0 ? 1 : Math.Max(1, values.Max());
        return [.. values.Select(v => v / max)];
    }

    /// <summary>The RMS of each quarter second of the sound, as 16-bit sample units.</summary>
    private static double[] Envelope(string work, string video)
    {
        string pcm = Path.Combine(work, "env-" + Guid.NewGuid().ToString("N") + ".s16");
        RunArgv(work, "ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-i", video, "-ac", "1", "-ar", "48000", "-f", "s16le", pcm);
        byte[] bytes = File.ReadAllBytes(pcm);
        int window = 12000 * 2;
        List<double> rms = [];
        for (int k = 0; k + window <= bytes.Length; k += window)
        {
            double sum = 0;
            for (int i = k; i < k + window; i += 2)
            {
                short v = (short)(bytes[i] | (bytes[i + 1] << 8));
                sum += (double)v * v;
            }

            rms.Add(Math.Sqrt(sum / (window / 2)));
        }

        return [.. rms];
    }

    private static int FramesOf(string work, string path) =>
        int.Parse(ProbeOut("-v", "error", "-count_frames", "-select_streams", "v:0", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path).Trim(), CultureInfo.InvariantCulture);

    /// <summary>The frame shown at <paramref name="sec"/> as a 32x18 grey grid (compared by mean absolute difference).</summary>
    private static byte[] LumaAt(string work, string video, double sec)
    {
        string raw = Path.Combine(work, "luma-" + Guid.NewGuid().ToString("N") + ".raw");
        RunArgv(work, "ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-ss", sec.ToString(CultureInfo.InvariantCulture), "-i", video,
            "-frames:v", "1", "-vf", "scale=32:18,format=gray", "-f", "rawvideo", raw);
        return File.ReadAllBytes(raw);
    }
}
