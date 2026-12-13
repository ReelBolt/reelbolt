#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The dynamic edit (docs/design/dynamic-edit.md) through the REAL <see cref="RunTimelinePlanner"/> and real ffmpeg:
/// two synthetic solid-colour sources (red = s0, blue = s1, 10 s at 30 fps each), a measured 120 bpm grid (beat 0.5 s,
/// bar 2 s, drop at 5 s) and the frame colours of the encoded file. Skipped where ffmpeg is not on PATH.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public partial class DynamicsRenderPortFfmpegTests
{
    private static readonly Guid ProjectId = Guid.Parse("88888888-8888-4888-8888-888888888888");
    private static readonly Guid TrackId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private const string AnalysisKey = "projects/p/agentFiles/video-analysis/e/dyn-analysis.json";
    private const string TrackKey = "projects/p/userFiles/track.wav";
    private const double Fps = 30.0;

    private static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private sealed record Run(JsonObject Output, string Graph, string OutputPath, List<(byte R, byte G, byte B)> Frames, double AudioSec = 0);

    private static VideoAnalysisMusicTrack Track(double bpm = 120, double drop = 5.0) => new(TrackId, "track.wav",
        new VideoAnalysisMusicBeat(bpm, 60.0 / bpm, 240.0 / bpm, 0, 0, 40, DropSec: drop, OutroSec: null, Confidence: 0.9, Tempo: bpm >= 130 ? "fast" : "medium"));

    private static VideoAnalysisArtifact TwoSources(IReadOnlyList<VideoAnalysisShot>? shots = null) => new(
        Version: 1, Media: new VideoAnalysisMedia(10.0, 30, 1, 320, 180),
        Shots: shots ?? [new VideoAnalysisShot("s0", 0, 10, SourceIndex: 0), new VideoAnalysisShot("s1", 0, 10, SourceIndex: 1)],
        SilenceSpans: [], Segments: [], Words: [], OfferedIds: (shots ?? [new VideoAnalysisShot("s0", 0, 10), new VideoAnalysisShot("s1", 0, 10)]).Select(s => s.Id).ToList(),
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false), Placements: null, OfferedPlacementIds: null,
        Sources:
        [
            new VideoAnalysisSourceInfo(0, "projects/p/userFiles/red.mp4", new VideoAnalysisMedia(10.0, 30, 1, 320, 180)),
            new VideoAnalysisSourceInfo(1, "projects/p/userFiles/blue.mp4", new VideoAnalysisMedia(10.0, 30, 1, 320, 180))
        ],
        Music: Track());

    private static string Decision(string keepIds, params object[] dynamics) => JsonSerializer.Serialize(new
    {
        keep = keepIds.Split(',').Select(id => new { fromId = id, toId = id, reason = "k" }).ToArray(),
        editRationale = "r",
        suggestedTitle = "T",
        dynamics
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static RunTimelineStepConfig Config(VideoDynamicsConfig? dynamics, VideoTransitionPolicy policy = VideoTransitionPolicy.Off) =>
        new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1)
        {
            Mode = RunTimelineMode.Reencode,
            RegisterProjectFile = false,
            LoudnessTarget = ProgramLoudness.Off,
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            MuteSourceAudio = true,
            EnableMusic = true,
            MusicTrackProjectFileId = TrackId,
            TransitionPolicy = policy,
            Dynamics = dynamics
        };





    [Fact]
    public void The_whip_filters_cover_whole_frames_on_each_side_of_the_cut()
    {
        var outgoing = new ResolvedSpan(0, 2, 0, 2, 0, 60, 0, null, 1.0, null, WhipOutFrames: 2, WhipWord: "WhipLeft");
        string o = RunTimelinePlanner.WhipFilters(outgoing, 30, 1);
        o.Should().Contain("enable='gte(n,58)'").And.Contain("scroll=horizontal=0.25").And.Contain("gblur=sigma=14");
        var incoming = new ResolvedSpan(0, 2, 0, 2, 0, 60, 0, null, 1.0, null, WhipInFrames: 2, WhipWord: "WhipRight");
        string i = RunTimelinePlanner.WhipFilters(incoming, 30, 1);
        i.Should().Contain("enable='lt(n,2)'").And.Contain("scroll=horizontal=-0.25").And.Contain("hpos=0.5");
        RunTimelinePlanner.WhipFilters(new ResolvedSpan(0, 2, 0, 2, 0, 60), 30, 1).Should().BeEmpty();
    }


    // ---- QA-DYN-28 / QA-DYN-31: the cold-open bed shift and fileMaxOffsetMs, in CI (synthetic sources, a fake grid, no media, no env var) ----

    private static RunTimelineStepConfig ColdOpenConfig(VideoDynamicsConfig? dynamics) =>
        Config(dynamics) with
        {
            BeatSync = VideoBeatSync.Beat,
            EnableGeneratedClips = true,
            GeneratedClips = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4),
            GeneratedClipAudio = GeneratedAudioMode.Mute
        };

    private static VideoAnalysisArtifact TwoSourcesAt(double bpm, double drop = 5.0, IReadOnlyList<VideoAnalysisShot>? shots = null) => TwoSources(shots) with { Music = Track(bpm, drop) };

    /// <summary>The first frame (index) of a colour after the run of another one: the file's own cut frame, from real frames.</summary>
    private static int FirstFrame(Run run, string colour, int from = 0)
    {
        for (int i = from; i < run.Frames.Count; i++)
            if (Colour(run.Frames[i]) == colour)
                return i;
        throw new InvalidOperationException($"no {colour} frame after {from}");
    }

    private static double OffGrid(double sec, double beatSec) => Math.Abs(sec - Math.Round(sec / beatSec) * beatSec);

    // ---- QA-DYN-54: every grid fact is in film time. The bed starts with the film; a cold open that is not a whole number of beats puts the
    // body at another place of the beat, and the cuts, the drop-aligned cut and the bars must follow the music in the FILE, not the track's own clock.











    /// <summary>The frame colours as runs: "red x300, green x24, ..." so a flash of one frame is visible in a failure message.</summary>
    private static string Runs(IEnumerable<(byte R, byte G, byte B)> frames)
    {
        var parts = new List<string>();
        string? last = null;
        int count = 0;
        foreach (string c in frames.Select(Colour))
        {
            if (c == last) { count++; continue; }
            if (last is not null) parts.Add($"{last}x{count}");
            last = c;
            count = 1;
        }

        if (last is not null) parts.Add($"{last}x{count}");
        return string.Join(", ", parts);
    }



    // ---- QA-DYN-43: a cutaway that starts on a cut starts on the cut's own frame ----


    // ---- QA-DYN-44: body cuts do not drift late by per-span rounding ----

    private static VideoAnalysisArtifact EightShots(double bpm)
    {
        // Alternating red (source 0) and blue (source 1) shots of irregular lengths: every cut is a visible colour change.
        (int Src, double From, double To)[] cuts = [(0, 0, 2.0), (1, 0, 1.9), (0, 2.0, 4.1), (1, 1.9, 4.2), (0, 4.1, 6.3), (1, 4.2, 6.0), (0, 6.3, 8.4), (1, 6.0, 8.5)];
        List<VideoAnalysisShot> shots = cuts.Select((c, i) => new VideoAnalysisShot($"s{i}", c.From, c.To, SourceIndex: c.Src)).ToList();
        return TwoSources(shots) with { Music = Track(bpm) };
    }


    // ---- QA-DYN-33: a cutaway anchored on a shot that hosts a BeatAlternate must not take over the alternation's cells ----

    private static VideoAnalysisArtifact AlternationShots() => TwoSources(
    [
        new VideoAnalysisShot("a0", 0, 3, SourceIndex: 0),
        new VideoAnalysisShot("a1", 3, 5.75, SourceIndex: 0),
        new VideoAnalysisShot("a2", 6, 9, SourceIndex: 0),
        new VideoAnalysisShot("s1", 0, 10, SourceIndex: 1)
    ]);

    private static object Alt(string anchor, string moment, string division, string beats, string winner) =>
        new { effect = "BeatAlternate", anchorId = anchor, otherId = "s1", moment, beats, division, winner, reason = "mix" };



    private static double AudioSeconds(string film)
    {
        // ffprobe can fail under load (empty stdout): check the exit code and the text, and retry once before the test fails on a parse.
        string last = "";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in new[] { "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=duration", "-of", "default=nw=1:nk=1", film }) psi.ArgumentList.Add(a);
            using Process p = Process.Start(psi)!;
            Task<string> err = p.StandardError.ReadToEndAsync();
            string text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            last = $"exit {p.ExitCode}, stdout '{text}', stderr '{err.Result.Trim()}'";
            if (p.ExitCode == 0 && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sec))
                return sec;
        }

        throw new InvalidOperationException("ffprobe gave no audio duration for " + film + ": " + last);
    }



    // ---- harness ----------------------------------------------------------------------------

    private static string Colour((byte R, byte G, byte B) f) =>
        f.R > 200 && f.G > 200 && f.B > 200 ? "white"
        : f.R > 150 && f.G < 100 && f.B < 100 ? "red"
        : f.B > 150 && f.R < 100 && f.G < 120 ? "blue"
        : f.G > 100 && f.R < 80 && f.B < 80 ? "green"
        : $"other({f.R},{f.G},{f.B})";


    /// <summary>The mean colour of every frame (one pixel each), in order.</summary>
    private static List<(byte R, byte G, byte B)> ReadFrames(string path)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-i", path, "-vf", "scale=1:1:flags=area,format=rgb24", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using var ms = new MemoryStream();
        Task<string> err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err.Result);
        byte[] bytes = ms.ToArray();
        var frames = new List<(byte, byte, byte)>(bytes.Length / 3);
        for (int i = 0; i + 2 < bytes.Length; i += 3)
            frames.Add((bytes[i], bytes[i + 1], bytes[i + 2]));
        return frames;
    }

    private static void Ff(params string[] args)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, error);
    }

    /// <summary>Passes every call on and keeps the text of every filtergraph it was given (inline or as a script file).</summary>
    private sealed class GraphReadingRunner(IVideoToolRunner inner, List<string> graphs) : IVideoToolRunner
    {
        private void Read(IReadOnlyList<string> args)
        {
            for (int i = 0; i + 1 < args.Count; i++)
            {
                if (args[i] == "-filter_complex_script" && File.Exists(args[i + 1])) graphs.Add(File.ReadAllText(args[i + 1]));
                else if (args[i] == "-filter_complex") graphs.Add(args[i + 1]);
            }
        }

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        { Read(args); return inner.RunFfmpegAsync(args, timeout, ct); }

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine)
        { Read(args); return inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine); }

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
            inner.RunFfprobeAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        { Read(args); return inner.RunFfmpegAsync(workspace, args, timeout, ct); }

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine)
        { Read(args); return inner.RunFfmpegAsync(workspace, args, timeout, ct, onStdOutLine); }

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority)
        { Read(args); return inner.RunFfmpegAsync(args, timeout, ct, priority); }

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority)
        { Read(args); return inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine, priority); }

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) =>
            inner.RunFfprobeAsync(args, timeout, ct, priority);
    }
}
