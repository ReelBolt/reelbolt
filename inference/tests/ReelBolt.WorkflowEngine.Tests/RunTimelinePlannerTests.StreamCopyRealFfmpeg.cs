#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Skips visibly at discovery time unless ffmpeg with libx265 and ffprobe are available.</summary>
public sealed class X265TheoryAttribute : TheoryAttribute
{
    private static readonly Lazy<bool> HasX265 = new(() =>
    {
        if (X264Host.Missing is not null) return false;
        ProcessStartInfo info = new("ffmpeg") { RedirectStandardOutput = true };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-encoders");
        using Process p = Process.Start(info)!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output.Contains("libx265", StringComparison.Ordinal);
    });

    public X265TheoryAttribute()
    {
        if (X264Host.Missing is { } missing) Skip = missing;
        else if (!HasX265.Value) Skip = "Requires an ffmpeg build with libx265.";
    }
}

public partial class RunTimelinePlannerTests
{
    private const int StreamCopyShotCount = 6;
    private const double StreamCopyShotSec = 2.0;

    private static (int Code, string Output) StreamCopyRun(string tool, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) info.ArgumentList.Add(a);
        using Process p = Process.Start(info)!;
        Task<string> error = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output + error.Result);
    }

    private static void StreamCopyRunOk(string tool, IEnumerable<string> args)
    {
        (int code, string output) = StreamCopyRun(tool, args);
        if (code != 0) throw new InvalidOperationException($"{tool} exited {code}: {output}");
    }

    private static int StreamCopyDuplicateVideoTimes(string path)
    {
        (_, string output) = StreamCopyRun("ffprobe", ["-v", "error", "-select_streams", "v", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path]);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).GroupBy(l => l.Trim()).Count(g => g.Count() > 1);
    }

    private static string StreamCopyProbe(string path, string stream, string entries)
    {
        (_, string output) = StreamCopyRun("ffprobe", ["-v", "error", "-select_streams", stream, "-show_entries", entries, "-of", "csv=p=0", path]);
        return output.Trim();
    }

    private static string StreamCopyPacketHash(string path, string stream)
    {
        (_, string output) = StreamCopyRun("ffprobe", ["-v", "error", "-select_streams", stream, "-show_entries", "packet=size,flags", "-of", "csv=p=0", path]);
        (_, string data) = StreamCopyRun("ffmpeg", ["-v", "error", "-i", path, "-map", $"0:{stream}", "-c", "copy", "-f", "md5", "-"]);
        return output.Trim() + "|" + data.Trim();
    }

    private static string StreamCopySha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string StreamCopyMakeSource(string dir, string codec, bool openGop, bool withMovText)
    {
        string path = Path.Combine(dir, $"source-{codec}-{openGop}-{withMovText}.mp4");
        List<string> args = ["-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=12",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=12"];
        if (withMovText)
        {
            string srt = Path.Combine(dir, "subs.srt");
            File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nhello\n\n2\n00:00:05,000 --> 00:00:07,000\nthere\n");
            args.AddRange(["-i", srt]);
        }

        args.AddRange(codec == "libx265"
            ? ["-c:v", "libx265", "-x265-params", $"keyint=45:min-keyint=45:bframes=3:open-gop={(openGop ? 1 : 0)}:log-level=error"]
            : ["-c:v", "libx264", "-g", "45", "-bf", "3"]);
        args.AddRange(["-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest"]);
        if (withMovText) args.AddRange(["-c:s", "mov_text"]);
        args.Add(path);
        StreamCopyRunOk("ffmpeg", args);
        return path;
    }

    private sealed record StreamCopyCompiled(PlanToRenderRun Run, string Produced);

    private static async Task<StreamCopyCompiled> StreamCopyCompileAsync(
        MultiSourceFilmMedia.Work work, string source, int[] keepShots, Func<RunTimelineStepConfig, RunTimelineStepConfig>? more = null,
        ReelBolt.Shared.Tenancy.OrganizationEntitlementSet? entitlements = null, string watermarkAssetPath = "", bool allowRefusal = false,
        Func<VideoAnalysisArtifact, VideoAnalysisArtifact>? artifactOf = null)
    {
        VideoAnalysisArtifact artifact = MultiSourceArtifact(
            [.. Enumerable.Range(0, StreamCopyShotCount).Select(i => ($"s{i}", i * StreamCopyShotSec, (i + 1) * StreamCopyShotSec))],
            StreamCopyShotCount * StreamCopyShotSec, audioChannels: 1, width: 320, height: 240);
        artifact = artifactOf?.Invoke(artifact) ?? artifact;
        string decision = System.Text.Json.JsonSerializer.Serialize(
            new { keep = keepShots.Select(i => new { fromId = $"s{i}", toId = $"s{i}", reason = "keep" }).ToArray(), editRationale = "t", suggestedTitle = "T" },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        MultiSourceFilm film = await MultiSourcePlanAndRenderAsync(
            work, artifact, decision, new Dictionary<Guid, string> { [MultiSourceFilmFile] = source },
            c => (more ?? (x => x))(c with { Mode = RunTimelineMode.StreamCopy, AllowKeyframeSnapping = true, LoudnessTarget = ProgramLoudness.Off }),
            entitlements: entitlements, watermarkAssetPath: watermarkAssetPath, organizationId: entitlements is null ? default : Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000a1"));
        if (allowRefusal) return new StreamCopyCompiled(film.Run, film.Path ?? string.Empty);
        MultiSourceAssertRendered(film);
        return new StreamCopyCompiled(film.Run, film.Path!);
    }

    private static ContentModerationOptions StreamCopyModerationOptions() => new()
    {
        SampleImageMaxLongSide = 512,
        VideoFrameIntervalSeconds = 2,
        VideoMaxFrames = 20
    };

    [X264Theory]
    [InlineData("libx264", false, new[] { 0, 2 })]
    [InlineData("libx264", false, new[] { 0, 2, 4 })]
    public async Task Plan_to_render_streamcopy_a_cut_of_more_than_one_span_is_re_encoded_at_the_planned_length(string codec, bool openGop, int[] keep)
    {
        await StreamCopyMoreThanOneSpanAsync(codec, openGop, keep);
    }

    [X265Theory]
    [InlineData("libx265", false, new[] { 0, 2, 4 })]
    [InlineData("libx265", true, new[] { 0, 2, 4 })]
    public async Task Plan_to_render_streamcopy_a_cut_of_more_than_one_span_from_an_x265_source_is_re_encoded_at_the_planned_length(string codec, bool openGop, int[] keep)
    {
        await StreamCopyMoreThanOneSpanAsync(codec, openGop, keep);
    }

    private static async Task StreamCopyMoreThanOneSpanAsync(string codec, bool openGop, int[] keep)
    {
        using MultiSourceFilmMedia.Work work = new();
        string source = StreamCopyMakeSource(work.Path, codec, openGop, withMovText: false);

        StreamCopyCompiled run = await StreamCopyCompileAsync(work, source, keep);

        run.Run.FfmpegCalls.Any(a => a.Contains("-c:v")).Should().BeTrue("a cut with more than one part is re-encoded");
        run.Run.FfmpegCalls.SelectMany(c => c).Should().NotContain(a => a.EndsWith(".mkv", StringComparison.Ordinal));
        run.Run.FfmpegCalls.Any(a => a.Contains("-ss") && a.Contains("-to") && a.Contains("-c") && a[a.ToList().IndexOf("-c") + 1] == "copy" && !a.Contains("-f"))
            .Should().BeFalse("no span is cut and copied");

        double planned = System.Text.Json.Nodes.JsonNode.Parse(run.Run.Render!.Output!)!["durationSec"]!.GetValue<double>();
        planned.Should().BeGreaterThan(keep.Length * StreamCopyShotSec - 0.1);
        double length = double.Parse(StreamCopyProbe(run.Produced, "v", "stream=duration"), CultureInfo.InvariantCulture);
        length.Should().BeApproximately(planned, 0.1, "frame-accurate at the planned spans");
        StreamCopyProbe(run.Produced, "a", "stream=codec_name").Should().Be("aac", "the source's audio is kept");
        StreamCopyDuplicateVideoTimes(run.Produced).Should().Be(0, "no two video packets print one time, so there is no packet pair");

        for (int seed = 1; seed <= 3; seed++)
        {
            ModerationMediaSample sample = await new FfmpegModerationMediaSampler(
                    new SystemProcessRunner(), StreamCopyModerationOptions(), new Random(seed), FfmpegModerationMediaSampler.TotalDeadline)
                .SampleAsync(File.OpenRead(run.Produced), "video/mp4", CancellationToken.None);
            sample.Failure.Should().BeNull($"the sampler accepts the output (seed {seed})");
        }
    }

    [X264Fact]
    public async Task Plan_to_render_streamcopy_a_single_continuous_span_is_a_lossless_copy_of_the_cut()
    {
        using MultiSourceFilmMedia.Work work = new();
        string source = StreamCopyMakeSource(work.Path, "libx264", false, withMovText: false);

        StreamCopyCompiled run = await StreamCopyCompileAsync(work, source, [1, 2]);

        run.Run.FfmpegCalls.Any(a => a.Contains("-c:v")).Should().BeFalse("one span is not re-encoded");
        run.Run.FfmpegCalls.Any(a => a.Contains("concat")).Should().BeTrue("the single piece still goes through the copy and the one-file concat it always did");

        List<string> cut = run.Run.FfmpegCalls.First(c => c.Contains("-ss")).ToList();
        string from = cut[cut.IndexOf("-ss") + 1], to = cut[cut.IndexOf("-to") + 1];
        cut.Where(x => x == "-c").Should().HaveCount(1);
        string piece = Path.Combine(work.Path, "expected-seg.mp4");
        StreamCopyRunOk("ffmpeg", ["-nostdin", "-hide_banner", "-y", "-loglevel", "error", "-protocol_whitelist", "file",
            "-ss", from, "-to", to, "-i", source, "-c", "copy", piece]);
        string list = Path.Combine(work.Path, "expected-concat.txt");
        File.WriteAllText(list, $"file '{piece}'\n");
        string expected = Path.Combine(work.Path, "expected.mp4");
        StreamCopyRunOk("ffmpeg", ["-nostdin", "-hide_banner", "-y", "-loglevel", "error", "-protocol_whitelist", "file,concat",
            "-f", "concat", "-safe", "0", "-i", list, "-c", "copy", expected]);
        StreamCopySha(run.Produced).Should().Be(StreamCopySha(expected), "a single-span StreamCopy is byte-identical to before");
        StreamCopyPacketHash(run.Produced, "v:0").Should().Be(StreamCopyPacketHash(expected, "v:0"));
    }

    [X264Fact]
    public async Task Plan_to_render_streamcopy_a_source_with_a_mov_text_track_compiles_with_one_span_as_before_and_with_more_than_one()
    {
        using MultiSourceFilmMedia.Work work = new();
        string source = StreamCopyMakeSource(work.Path, "libx264", false, withMovText: true);
        StreamCopyProbe(source, "s", "stream=codec_name").Should().Be("mov_text");

        StreamCopyCompiled one = await StreamCopyCompileAsync(work, source, [1, 2]);
        one.Run.Render!.Status.Should().Be(StepStatus.Completed, one.Run.Render.ErrorDetails ?? one.Run.Render.Output);

        StreamCopyCompiled many = await StreamCopyCompileAsync(work, source, [0, 2, 4]);
        many.Run.Render!.Status.Should().Be(StepStatus.Completed, many.Run.Render.ErrorDetails ?? many.Run.Render.Output);
        many.Run.FfmpegCalls.SelectMany(c => c).Should().NotContain(a => a.EndsWith(".mkv", StringComparison.Ordinal));
        StreamCopyDuplicateVideoTimes(many.Produced).Should().Be(0);
    }

    private static string StreamCopyMakeRichSource(string dir)
    {
        string path = Path.Combine(dir, "source-rich.mp4");
        string srt = Path.Combine(dir, "rich.srt");
        File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nhello\n");
        string chapters = Path.Combine(dir, "chapters.txt");
        File.WriteAllText(chapters, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=6000\ntitle=one\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=6000\nEND=12000\ntitle=two\n");
        StreamCopyRunOk("ffmpeg", ["-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=12",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=12", "-f", "lavfi", "-i", "sine=frequency=880:duration=12", "-i", srt, "-i", chapters,
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map_metadata", "4", "-map_chapters", "4",
            "-c:v", "libx264", "-g", "45", "-bf", "3", "-pix_fmt", "yuv420p", "-c:a", "aac", "-c:s", "mov_text",
            "-metadata", "location=+45.0000+009.0000/", "-metadata", "com.apple.quicktime.model=Phone", "-metadata:s:v:0", "language=ita", "-shortest", path]);
        return path;
    }

    private static string StreamCopyDelivered(string path)
    {
        (_, string streams) = StreamCopyRun("ffprobe", ["-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0", path]);
        (_, string tags) = StreamCopyRun("ffprobe", ["-v", "error", "-show_entries", "format_tags", "-of", "csv=p=0", path]);
        (_, string chapters) = StreamCopyRun("ffprobe", ["-v", "error", "-show_chapters", "-of", "csv=p=0", path]);
        return $"streams={string.Join(",", streams.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()))}|chapters={chapters.Trim()}|tags={tags.Trim()}";
    }

    [X264Fact]
    public async Task Plan_to_render_streamcopy_a_copy_carries_neither_extra_streams_nor_metadata_and_matches_the_re_encode()
    {
        using MultiSourceFilmMedia.Work work = new();
        string source = StreamCopyMakeRichSource(work.Path);
        StreamCopyRun("ffprobe", ["-v", "error", "-show_entries", "format_tags", "-of", "csv=p=0", source]).Output.Should().Contain("+45.0000");

        StreamCopyCompiled copied = await StreamCopyCompileAsync(work, source, [1, 2]);
        StreamCopyCompiled encoded = await StreamCopyCompileAsync(work, source, [0, 2]);

        copied.Run.FfmpegCalls.Any(a => a.Contains("-c:v")).Should().BeFalse("the one span is copied");
        encoded.Run.FfmpegCalls.Any(a => a.Contains("-c:v")).Should().BeTrue("the two spans are re-encoded");
        string delivered = StreamCopyDelivered(copied.Produced);
        delivered.Should().StartWith("streams=video,audio|chapters=|", "one picture, the one audio the plan plays, no subtitle, data or chapter");
        delivered.Should().NotContain("+45.0000").And.NotContain("Phone");
        StreamCopyDelivered(encoded.Produced).Replace("encoder=Lavf", "").Should().StartWith("streams=video,audio|chapters=|");
        StreamCopyDelivered(encoded.Produced).Should().NotContain("+45.0000").And.NotContain("Phone");
        StreamCopyDelivered(copied.Produced).Split("|tags=")[0].Should().Be(StreamCopyDelivered(encoded.Produced).Split("|tags=")[0]);
    }

    [X264Fact]
    public async Task Plan_to_render_streamcopy_a_single_span_with_the_trial_watermark_is_re_encoded_with_the_mark()
    {
        using MultiSourceFilmMedia.Work work = new();
        string source = StreamCopyMakeSource(work.Path, "libx264", false, withMovText: false);
        string mark = Path.Combine(work.Path, "mark.png");
        StreamCopyRunOk("ffmpeg", ["-y", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=white:s=64x32", "-frames:v", "1", mark]);
        ReelBolt.Shared.Tenancy.OrganizationEntitlementSet trial = new() { Tier = "trial", MaxOutputHeight = 4320, Watermark = true };

        StreamCopyCompiled run = await StreamCopyCompileAsync(work, source, [1, 2], entitlements: trial, watermarkAssetPath: mark);

        run.Run.FfmpegCalls.Any(a => a.Contains("-c:v")).Should().BeTrue("a watermarked film is encoded, not copied");
        run.Run.FfmpegCalls.Any(a => a.Contains(mark)).Should().BeTrue("the mark is an input of the delivery encode");
    }

    [X264Fact]
    public async Task Plan_to_render_streamcopy_a_single_span_with_a_loudness_target_is_re_encoded_and_normalised()
    {
        using MultiSourceFilmMedia.Work work = new();
        string source = StreamCopyMakeSource(work.Path, "libx264", false, withMovText: false);

        StreamCopyCompiled run = await StreamCopyCompileAsync(work, source, [1, 2], more: c => c with { LoudnessTarget = ProgramLoudness.Social });

        run.Run.FfmpegCalls.Any(a => a.Contains("-c:v")).Should().BeTrue("a loudness target needs the sound mixed and encoded");
        run.Run.FfmpegCalls.Any(a => a.Any(x => x.Contains("loudnorm"))).Should().BeTrue("the film is normalised to the target");
    }

    [X264Fact]
    public async Task Plan_to_render_streamcopy_a_single_span_with_silence_to_mute_is_never_delivered_as_an_unmuted_copy()
    {
        using MultiSourceFilmMedia.Work work = new();
        string source = StreamCopyMakeSource(work.Path, "libx264", false, withMovText: false);

        StreamCopyCompiled run = await StreamCopyCompileAsync(
            work, source, [1, 2], more: c => c with { SilenceTrim = new SilencePolicy(SilenceTrimMode.Mute), PrePaddingMs = 0, PostPaddingMs = 0 },
            allowRefusal: true,
            artifactOf: a => a with { SilenceSpans = [new VideoAnalysisSilenceSpan("g0", 2.5, 3.5, null)], OfferedIds = [.. a.OfferedIds!, "g0"] });

        bool refused = run.Run.Render is null || run.Run.Render.Status != StepStatus.Completed;
        bool copied = run.Run.FfmpegCalls.Any(a => a.Contains("-c") && a.Contains("-ss") && !a.Contains("-c:v"));
        (refused || !copied).Should().BeTrue("the muted windows are applied or the run is refused by name, never copied through");
    }
}
