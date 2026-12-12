#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The film fingerprint is the same for the same film wherever it was rendered and changes with anything that decides the delivered bytes:
/// the picture regions, the audio mix, the final encode settings and the watermark.
/// </summary>
public sealed class FilmFingerprintTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly AssetRef Video = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly List<string> _directories = [];

    public void Dispose()
    {
        foreach (string directory in _directories.Where(Directory.Exists))
            Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task The_same_film_rendered_in_another_scratch_directory_from_other_local_files_has_the_same_fingerprint()
    {
        string first = await FingerprintAsync(Document(60), assetPath: "/work-a/a.mp4");
        string second = await FingerprintAsync(Document(60), assetPath: "/work-b/a.mp4");

        second.Should().Be(first);
        first.Should().HaveLength(64);
    }

    [Fact]
    public async Task An_audio_only_edit_changes_the_fingerprint_and_no_region()
    {
        (string quiet, IReadOnlyList<RenderedRegion> quietRegions, _) = await RenderAsync(Document(60, audioGain: -6));
        (string loud, IReadOnlyList<RenderedRegion> loudRegions, _) = await RenderAsync(Document(60, audioGain: -12));

        loudRegions.Select(r => r.RecipeHash).Should().Equal(quietRegions.Select(r => r.RecipeHash));
        loud.Should().NotBe(quiet);
    }

    [Fact]
    public async Task A_changed_region_changes_the_fingerprint()
    {
        string before = await FingerprintAsync(Document(60));
        string after = await FingerprintAsync(Document(90));

        after.Should().NotBe(before);
    }

    [Fact]
    public async Task A_changed_encode_setting_changes_the_fingerprint()
    {
        string baseline = await FingerprintAsync(Document(60));
        string crf = await FingerprintAsync(Document(60), encode: new TimelineRenderEncodeSettings(Crf: 18));
        string codec = await FingerprintAsync(Document(60), encode: new TimelineRenderEncodeSettings(Codec: TimelineRenderVideoCodec.H265));

        new[] { baseline, crf, codec }.Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task A_watermark_changes_the_fingerprint_by_its_content()
    {
        string watermarkA = Path.Combine(NewDirectory(), "mark.png");
        string watermarkB = Path.Combine(NewDirectory(), "mark.png");
        await File.WriteAllBytesAsync(watermarkA, [1, 2, 3]);
        await File.WriteAllBytesAsync(watermarkB, [1, 2, 3]);
        string other = Path.Combine(NewDirectory(), "mark.png");
        await File.WriteAllBytesAsync(other, [9, 9, 9]);

        string none = await FingerprintAsync(Document(60));
        string marked = await FingerprintAsync(Document(60), watermark: watermarkA);

        marked.Should().NotBe(none);
        (await FingerprintAsync(Document(60), watermark: watermarkB)).Should().Be(marked, "the same picture in another place is the same watermark");
        (await FingerprintAsync(Document(60), watermark: other)).Should().NotBe(marked);
    }

    [Fact]
    public void A_different_censor_window_or_loudness_stage_changes_the_fingerprint()
    {
        IReadOnlyList<string> mix = ["-i", "/s/a.mp4", "/s/mix.wav"];
        string Hash(string videoFilter, string target) => FilmFingerprint.Compute(
            "v", ["r1"], [mix, ["-af", $"loudnorm=I={target}"], ["-vf", videoFilter, "/s/out.mp4"]], null, [], ["/s"], null);

        Hash("blank=0:2", "-16").Should().Be(Hash("blank=0:2", "-16"));
        Hash("blank=0:3", "-16").Should().NotBe(Hash("blank=0:2", "-16"));
        Hash("blank=0:2", "-23").Should().NotBe(Hash("blank=0:2", "-16"));
    }

    [Fact]
    public async Task The_same_film_under_another_output_name_has_the_same_fingerprint_but_another_container_does_not()
    {
        string first = await FingerprintAsync(Document(60), outputName: "delivery.mp4");
        string renamed = await FingerprintAsync(Document(60), outputName: "run-7f3a-step-2.mp4");
        string container = await FingerprintAsync(Document(60), outputName: "delivery.mkv");

        renamed.Should().Be(first);
        container.Should().NotBe(first);
    }

    [Fact]
    public async Task A_different_threads_value_does_not_change_the_fingerprint_and_the_film_is_rendered_with_it()
    {
        (string two, _, IReadOnlyList<IReadOnlyList<string>> twoCalls) = await RenderAsync(Document(60), threads: 2);
        (string six, _, IReadOnlyList<IReadOnlyList<string>> sixCalls) = await RenderAsync(Document(60), threads: 6);

        six.Should().Be(two);
        twoCalls[^1].Should().ContainInOrder("-threads", "2");
        sixCalls[^1].Should().ContainInOrder("-threads", "6");
    }

    [Fact]
    public async Task A_loudness_normalised_film_is_fingerprinted_by_its_target()
    {
        TimelineRenderLoudness quiet = new(-23.0);
        TimelineRenderLoudness loud = new(-14.0);

        string first = await FingerprintAsync(Document(60), loudness: quiet);
        string again = await FingerprintAsync(Document(60), loudness: quiet);
        string other = await FingerprintAsync(Document(60), loudness: loud);
        (_, _, IReadOnlyList<IReadOnlyList<string>> calls) = await RenderAsync(Document(60), loudness: quiet);

        calls.Should().Contain(c => c.Any(a => a.Contains("loudnorm", StringComparison.Ordinal) && a.Contains("measured_I", StringComparison.Ordinal)), "the second loudnorm pass ran");
        again.Should().Be(first);
        other.Should().NotBe(first);
    }

    [Fact]
    public void The_mix_filter_script_is_part_of_the_fingerprint()
    {
        IReadOnlyList<IReadOnlyList<string>> stages = [["-i", "/s/a.mp4", "/s/mix.wav"]];
        string Hash(string? script) => FilmFingerprint.Compute("v", ["r1"], stages, script, [], ["/s"], null);

        Hash("duck=0.5").Should().Be(Hash("duck=0.5"));
        Hash("duck=0.9").Should().NotBe(Hash("duck=0.5"));
        Hash("duck=0.5").Should().NotBe(Hash(null));
    }

    [Fact]
    public async Task A_mix_filter_script_file_written_by_a_dense_mix_changes_the_fingerprint()
    {
        (string quiet, _, IReadOnlyList<IReadOnlyList<string>> quietCalls) = await RenderAsync(DenseDocument(-6));
        (string loud, _, _) = await RenderAsync(DenseDocument(-12));
        string again = await FingerprintAsync(DenseDocument(-6));

        quietCalls.Should().Contain(c => c.Contains("-filter_complex_script"), "the dense mix put its graph in a script file");
        loud.Should().NotBe(quiet);
        again.Should().Be(quiet);
    }

    private static EditTimeline DenseDocument(double lastGain)
    {
        MediaClip picture = new(Guid.Parse("c1c1c1c1-0000-4000-8000-000000000001"), "clip", 0, 60, Video, 0, 1.0, true, null, null);
        List<Item> sounds = [];
        for (int i = 0; i < 900; i++)
        {
            Guid id = new(i + 1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 2]);
            sounds.Add(new MediaClip(id, $"s{i}", i * 3, i * 3 + 2, Video, 0, 1.0, true, null, i == 899 ? new Keyframed<double>(lastGain) : null));
        }

        return new EditTimeline(
            Guid.Parse("d1d1d1d1-0000-4000-8000-000000000001"), ProjectId, "doc", Settings,
            [
                new Track(Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [picture]),
                new Track(Guid.Parse("a2a2a2a2-0000-4000-8000-000000000002"), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, sounds)
            ],
            [], null, null);
    }

    private string NewDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "film-fp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        _directories.Add(directory);
        return directory;
    }

    private static EditTimeline Document(long frames, double? audioGain = null)
    {
        MediaClip clip = new(Guid.Parse("c1c1c1c1-0000-4000-8000-000000000001"), "clip", 0, frames, Video, 0, 1.0, true, null, null);
        List<Track> tracks = [new Track(Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])];
        if (audioGain is { } gain)
        {
            MediaClip sound = new(Guid.Parse("c2c2c2c2-0000-4000-8000-000000000002"), "sound", 0, frames, Video, 0, 1.0, true, null, new Keyframed<double>(gain));
            tracks.Add(new Track(Guid.Parse("a2a2a2a2-0000-4000-8000-000000000002"), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [sound]));
        }

        return new EditTimeline(Guid.Parse("d1d1d1d1-0000-4000-8000-000000000001"), ProjectId, "doc", Settings, tracks, [], null, null);
    }

    private async Task<string> FingerprintAsync(
        EditTimeline document, string assetPath = "/work/a.mp4", TimelineRenderEncodeSettings? encode = null, string? watermark = null,
        string outputName = "out.mp4", int threads = 1, TimelineRenderLoudness? loudness = null) =>
        (await RenderAsync(document, assetPath, encode, watermark, outputName, threads, loudness)).Fingerprint;

    private async Task<(string Fingerprint, IReadOnlyList<RenderedRegion> Regions, IReadOnlyList<IReadOnlyList<string>> Invocations)> RenderAsync(
        EditTimeline document, string assetPath = "/work/a.mp4", TimelineRenderEncodeSettings? encode = null, string? watermark = null,
        string outputName = "out.mp4", int threads = 1, TimelineRenderLoudness? loudness = null)
    {
        string scratch = NewDirectory();
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Video] = new LocalAsset(assetPath, "a|100", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000))
        };
        TimelineRenderEnvironment env = new(new SucceedingRunner(), Path.Combine(scratch, "render"), "/fonts/missing.ttf", TimeSpan.FromMinutes(1), threads, NullRegionCache.Instance, ProjectId)
        {
            Clearance = StoredClearance.For(document),
            WatermarkAssetPath = watermark
        };

        TimelineRenderResult result = await new TimelineRenderer(NullLogger.Instance).RenderAsync(
            document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master, Encode: encode, Loudness: loudness), assets, Path.Combine(scratch, outputName), env, CancellationToken.None);

        result.FilmFingerprint.Should().NotBeNull();
        return (result.FilmFingerprint!, result.Regions, result.Invocations);
    }

    private sealed class SucceedingRunner : IVideoToolRunner
    {
        private Task<VideoToolResult> Record(IReadOnlyList<string> args)
        {
            string output = args[^1];
            if (output != "-" && output.Contains(Path.DirectorySeparatorChar))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.WriteAllBytes(output, [0]);
            }

            return Task.FromResult(new VideoToolResult(0, string.Empty, Loudnorm, false));
        }

        private const string Loudnorm = "{\"input_i\":\"-20.0\",\"input_tp\":\"-3.0\",\"input_lra\":\"8.0\",\"input_thresh\":\"-30.0\",\"target_offset\":\"1.0\"}";

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Record(args);
        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => Record(args);
        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Record(args);
    }
}
