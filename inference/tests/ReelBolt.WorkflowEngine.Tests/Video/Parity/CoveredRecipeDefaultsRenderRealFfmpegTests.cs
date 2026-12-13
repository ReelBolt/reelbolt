#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The acceptance sweep: every recipe <see cref="NewEngine.CoveredKeys"/> lists is rendered at its shipped default compile config through
/// both the compile and the run timeline on a short real-ffmpeg source, and the sound level, length, fades and captions are compared within
/// limits set from a two-compile baseline. A newly covered recipe joins the sweep automatically. Returns early where ffmpeg, libx264 or a
/// font is absent.
/// </summary>
public class CoveredRecipeDefaultsRenderRealFfmpegTests
{
    private const int W = 320, H = 180;
    private const double Program = 8;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid MusicFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid SfxFile = Guid.Parse("cccccccc-0000-4000-8000-000000000003");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private static readonly AssetRef Music = new(AssetRefKind.ProjectFile, MusicFile, null);
    private static readonly AssetRef Sfx = new(AssetRefKind.ProjectFile, SfxFile, null);
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private static readonly ResolvedCaptionCue Cue = new("l1", 0, "Hello caption", 0.5, 1.5);

    public static IEnumerable<object[]> Recipes => NewEngine.CoveredKeys.OrderBy(k => k, StringComparer.Ordinal).Select(k => new object[] { k });

    private static string? Font()
    {
        foreach (string p in new[] { "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/TTF/DejaVuSans.ttf", "/usr/share/fonts/dejavu/DejaVuSans.ttf" })
            if (File.Exists(p)) return p;
        return null;
    }

    private static bool FfmpegWithX264()
    {
        try
        {
            ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-encoders");
            using Process p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return o.Contains("libx264", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static void Ffmpeg(IEnumerable<string> args, bool captureStdout = false, MemoryStream? stdout = null)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error" }.Concat(args)) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        Task copy = p.StandardOutput.BaseStream.CopyToAsync(stdout ?? Stream.Null);
        string err = p.StandardError.ReadToEnd();
        copy.Wait();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
    }

    private static RunTimelineStepConfig ShippedConfig(string key)
    {
        WorkflowTemplateDefinition? template = WorkflowTemplateCatalog.GetByKey(key);
        List<RunTimelineStepConfig> configs = template is null
            ? []
            : [.. template.Steps
                .Where(s => s.StepType == StepType.VideoCompile && s.PlanConfigJson is not null)
                .Select(s => JsonSerializer.Deserialize<RunTimelineStepConfig>(s.PlanConfigJson!, ConfigJson)!)];
        if (configs.Count == 0)
            return new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0);

        static int Score(RunTimelineStepConfig c) => (c.EnableMusic ? 4 : 0) + (c.EnableSfx ? 2 : 0) + (c.EnableCaptions ? 1 : 0);
        return configs.OrderByDescending(Score).First();
    }

    private sealed record Run(string Dir, string Film, string Music, string Sfx);

    private static Run Media()
    {
        string dir = Directory.CreateTempSubdirectory("covered-defaults-").FullName;
        string film = Path.Combine(dir, "film.mp4"), music = Path.Combine(dir, "music.wav"), sfx = Path.Combine(dir, "sfx.wav");
        string d = Program.ToString(CultureInfo.InvariantCulture);
        Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d={d}", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", film]);
        Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=5,volume=-6dB", "-c:a", "pcm_s16le", "-y", music]);
        Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=48000:duration=6,volume=-6dB", "-c:a", "pcm_s16le", "-y", sfx]);
        return new Run(dir, film, music, sfx);
    }

    private static ResolvedMusic DefaultMusic(Run run, RunTimelineStepConfig config)
    {
        double bed = Math.Round(Math.Pow(10, config.MusicBedBalancedDb / 20.0), 5);
        double duck = Math.Round(Math.Pow(10, (config.MusicBedBalancedDb + config.MusicDuckNormalDb) / 20.0), 5);
        return new ResolvedMusic("m", MusicFile, "m", run.Music, 5, Program, Program, true, bed, duck,
            config.MusicDuckRampMs / 1000.0, config.MusicFadeInMs / 1000.0, config.MusicFadeOutMs / 1000.0, []);
    }

    private static ResolvedSfxCue DefaultCue(Run run, RunTimelineStepConfig config) =>
        new("x1", "e1", SfxFile, "hit", run.Sfx, 1.0, Math.Min(6, config.MaxSfxCueSeconds),
            Math.Round(Math.Pow(10, config.SfxNormalDb / 20.0), 5), config.SfxFadeOutMs / 1000.0, "OnCut");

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

    private static string CompileAudio(Run run, ResolvedMusic? music, ResolvedSfxCue? cue, string name)
    {
        string outFile = Path.Combine(run.Dir, name);
        if (music is not null)
        {
            Ffmpeg(["-stream_loop", "-1", "-i", run.Music, "-filter_complex", MusicMixFilterBuilder.BuildMusicBranch(0, music),
                "-map", "[amus]", "-ar", "48000", "-ac", "2", "-t", Program.ToString(CultureInfo.InvariantCulture), "-y", outFile]);
        }
        else
        {
            Ffmpeg(["-i", run.Sfx, "-filter_complex", SfxMixFilterBuilder.BuildCueBranch(0, 0, cue!) + ";[sfx0]apad=whole_dur=" + Program.ToString(CultureInfo.InvariantCulture) + "[o]",
                "-map", "[o]", "-ar", "48000", "-ac", "2", "-y", outFile]);
        }

        return outFile;
    }

    private static string TimelineAudio(Run run, ResolvedMusic? music, ResolvedSfxCue? cue, string name)
    {
        VideoAnalysisMedia media = new(Program, 30, 1, W, H, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, Program)], [], [], [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)],
            Events: cue is null ? null : [new VideoAnalysisRenderEvent("e1", "hit", "hit", 30, cue.OutputStartSec, SourceIndex: 0)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddAsset("m", new AnchorAsset(Music, 5));
        anchors.AddAsset("x1", new AnchorAsset(Sfx, 6));
        if (RunTimelinePlanner.BuildSoundMix(cue is null ? [] : [cue], music) is { } mix) anchors.SetSoundMix(mix);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. AudioTranslator.Translate(Author, music, cue is null ? null : [cue]).Actions]);
        Track video = new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1"))), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, (long)(Program * 30), Film)]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings) with { Tracks = [video] }, [batch]);
        fold.Dropped.Should().BeEmpty($"{name}: {string.Join("; ", batch.Actions.Select(a => a.Kind + ":" + string.Join("/", a.Ids)))}");
        MediaProbeResult probe = new(Program, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Film] = new LocalAsset(run.Film, "film|1", probe),
            [Music] = new LocalAsset(run.Music, "music|1", new MediaProbeResult(5, 0, 1, 0, 0, null, "pcm_s16le", null)),
            [Sfx] = new LocalAsset(run.Sfx, "sfx|1", new MediaProbeResult(6, 0, 1, 0, 0, null, "pcm_s16le", null)),
        };
        ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), fold.Document.Settings);
        string timeline = Path.Combine(run.Dir, name);
        Ffmpeg(AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(fold.Document, null), render, assets, timeline, 2, fold.Document.Tracks, fold.Document.Buses));
        return timeline;
    }

    private static void AudioMatches(string recipe, string what, string a, string b, string t, params (double From, double To)[] windows)
    {
        MeanDb(a, 0, Program).Should().BeApproximately(MeanDb(b, 0, Program), 0.05, $"{recipe}: two compiles are the baseline");
        foreach ((double from, double to) in windows)
            MeanDb(t, from, to).Should().BeApproximately(MeanDb(a, from, to), 0.05, $"{recipe}: the timeline plays the {what} as the compile does ({from:0.0}-{to:0.0}s)");
    }

    [X264FontTheory]
    [MemberData(nameof(Recipes))]
    public void Every_covered_recipe_at_its_defaults_renders_as_the_compile(string recipe)
    {
        RunTimelineStepConfig config = ShippedConfig(recipe);
        Run run = Media();
        try
        {
            if (config.EnableMusic)
            {
                ResolvedMusic music = DefaultMusic(run, config);
                string a = CompileAudio(run, music, null, "c-music1.wav"), b = CompileAudio(run, music, null, "c-music2.wav");
                string t = TimelineAudio(run, music, null, "timeline-music.wav");
                AudioMatches(recipe, "music bed", a, b, t, (0.0, 0.5), (2.0, 3.5), (5.5, 6.5), (7.6, 8.0));
            }

            if (config.EnableSfx)
            {
                ResolvedSfxCue cue = DefaultCue(run, config);
                string a = CompileAudio(run, null, cue, "c-sfx1.wav"), b = CompileAudio(run, null, cue, "c-sfx2.wav");
                string t = TimelineAudio(run, null, cue, "timeline-sfx.wav");
                AudioMatches(recipe, "sound effect", a, b, t, (1.5, 3.5), (4.2, 4.8));
            }

            if (config.EnableCaptions)
                CaptionMatches(recipe, config, run);

            if (!config.EnableMusic && !config.EnableSfx && !config.EnableCaptions)
                SilentMatches(recipe, run);
        }
        finally
        {
            Directory.Delete(run.Dir, true);
        }
    }

    private static void SilentMatches(string recipe, Run run)
    {
        string t = TimelineAudio(run, null, null, "timeline.wav");
        MeanDb(t, 0, Program).Should().BeLessThan(-80, $"{recipe}: the compile adds no sound at its defaults, so the timeline is silent too");
        DurationSec(t).Should().BeApproximately(Program, 0.05, $"{recipe}: the timeline mix is as long as the program");
    }

    private static double DurationSec(string file)
    {
        ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true };
        foreach (string a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return double.Parse(o.Trim(), CultureInfo.InvariantCulture);
    }

    private static void CaptionMatches(string recipe, RunTimelineStepConfig config, Run run)
    {
        string source = run.Film;
        int fontSize = CaptionLayout.Resolve(W, H, config.CaptionStyle, config.CaptionFontSizePct, config.CaptionPosition).FontSizePx;
        string textPath = Path.Combine(run.Dir, CaptionFilterBuilder.SlotFileName(CaptionFilterBuilder.MainTextSlot(Cue.CueIndex)));
        File.WriteAllText(textPath, Cue.Text);
        string chain = CaptionFilterBuilder.BuildFilterChain(
            "[0:v]", [Cue], W, H, config.CaptionStyle, config.CaptionFontSizePct, "white", "black@0.6", "yellow", Font()!,
            _ => textPath, fontSizePx: fontSize);
        string c1 = Path.Combine(run.Dir, "cap1.mp4"), c2 = Path.Combine(run.Dir, "cap2.mp4");
        foreach (string outp in new[] { c1, c2 })
            Ffmpeg(["-i", source, "-filter_complex", chain, "-map", "[vout]", "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", outp]);

        AnchorCaptionLook look = RunTimelinePlanner.BuildCaptionLook(config with { EnableCaptions = true }, W, H)!;
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddSpan(CaptionsTranslator.CueAnchorId(Cue), new AnchorSpan(AnchorDomain.Program, Cue.OutputStartSec, Cue.OutputEndSec));
        anchors.SetCaptionLook(look);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. CaptionsTranslator.Translate(Author, [Cue]).Actions]);
        Track video = new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1"))), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, 60, Film)]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings) with { Tracks = [video] }, [batch]);
        fold.Dropped.Should().BeEmpty();
        EditTimeline doc = fold.Document;
        MediaProbeResult probe = new(2, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(source, "grey|1", probe) };
        ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), doc.Settings);
        List<(long Start, long End, string File)> regions = [];
        int r = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(doc, null).Regions)
        {
            string output = Path.Combine(run.Dir, $"region-{r}.mp4");
            int index = r++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, render, assets, output, Font()!, k => Path.Combine(run.Dir, $"t{index}-{k}.txt"), 2);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
            Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        foreach (double t in new[] { 0.7, 1.0, 1.3 })
        {
            long frame = (long)Math.Floor(t * 30);
            (long start, _, string file) = regions.First(x => frame >= x.Start && frame < x.End);
            byte[] expected = FrameOf(c1, t), baseLine = FrameOf(c2, t), actual = FrameOf(file, t - start / 30.0);
            int from = (int)(0.6 * H) * W * 3, to = H * W * 3;
            double Diff(byte[] x, byte[] y)
            {
                long sum = 0;
                for (int i = from; i < to; i++) sum += Math.Abs(x[i] - y[i]);
                return sum / (double)(to - from);
            }

            Diff(expected, baseLine).Should().BeLessThan(0.05, $"{recipe}: two compiles are the caption baseline");
            Diff(expected, actual).Should().BeLessThan(0.5, $"{recipe}: the timeline draws the default caption as the compile does at {t:0.0}s");
        }
    }

    private static byte[] FrameOf(string file, double t)
    {
        using MemoryStream stdout = new();
        Ffmpeg(["-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true, stdout: stdout);
        return stdout.ToArray();
    }
}
