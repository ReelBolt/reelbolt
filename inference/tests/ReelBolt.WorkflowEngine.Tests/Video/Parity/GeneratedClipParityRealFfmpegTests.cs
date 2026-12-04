#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.SeamParityRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// N7a on real ffmpeg: a run with one cutaway, a cold open and an end card, folded from the resolver's carried spans, renders a film whose
/// picture is the compile's film at every sample — the cold open first, the body moved by it, the cutaway over its anchor window, the end
/// card last — and is as long. The reference is built the way the compile lays it: the segments concatenated and the cutaway overlaid.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class GeneratedClipParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("33333333-3333-4333-8333-333333333334");
    private static readonly Guid FilmFile = Guid.Parse("dddddddd-0000-4000-8000-0000000000f1");
    private static readonly Guid ColdOpenFile = Guid.Parse("dddddddd-0000-4000-8000-0000000000c1");
    private static readonly Guid CutawayFile = Guid.Parse("dddddddd-0000-4000-8000-0000000000c2");
    private static readonly Guid EndCardFile = Guid.Parse("dddddddd-0000-4000-8000-0000000000c3");
    private static readonly Guid ScreenContentFile = Guid.Parse("dddddddd-0000-4000-8000-0000000000c4");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly string _work = Path.Combine(Path.GetTempPath(), "generated-clip-parity-" + Guid.NewGuid().ToString("N"));

    public GeneratedClipParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static VideoAnalysisArtifact Artifact() => new(
        Version: 2,
        Media: new VideoAnalysisMedia(4, 30, 1, 320, 180, "h264", "aac"),
        Shots: [new("s0", 0, 1), new("s1", 1, 2), new("s2", 2, 3), new("s3", 3, 4)],
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: ["s0", "s1", "s2", "s3"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(4, 30, 1, 320, 180, "h264", "aac"), ProjectFileId: FilmFile)]);

    private static string Decision() => JsonSerializer.Serialize(new
    {
        keep = new object[] { new { fromId = "s0", toId = "s0", reason = "a" }, new { fromId = "s2", toId = "s2", reason = "b" } },
        editRationale = "parity",
        suggestedTitle = "Parity"
    });

    private static VideoCompileStepConfig Config() => new VideoCompileStepConfig(
        Version: 1,
        Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
        AnalysisStepOrder: 1,
        GeneratedClips: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4),
        EnableGeneratedClips: true,
        MaxGeneratedClips: 8,
        PrePaddingMs: 0,
        PostPaddingMs: 0);

    private static string Manifest() => JsonSerializer.Serialize(new
    {
        version = 1,
        clips = new object[]
        {
            new { clipId = "v1", purpose = "ColdOpen", anchor = "", status = "succeeded", storageKey = Key("v1"), durationSeconds = 1 },
            new { clipId = "v2", purpose = "Cutaway", anchor = "s2", status = "succeeded", storageKey = Key("v2"), durationSeconds = 1 },
            new { clipId = "v3", purpose = "EndCard", anchor = "", status = "succeeded", storageKey = Key("v3"), durationSeconds = 1 }
        }
    });

    private static string Key(string clip) => $"projects/{ProjectId}/agentFiles/generated/e/step-4-{clip}.mp4";

    private async Task<EditTimeline> FoldDocumentAsync()
    {
        var files = new Mock<IProjectFileWorkspace>();
        files
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, _, dest, _, _) => { File.WriteAllBytes(dest, [0x00, 0x01]); return Task.CompletedTask; });
        files
            .Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus summary,
                FileIndexingStatus indexing, CancellationToken _, string category) =>
            {
                Guid id = key.Contains("v1", StringComparison.Ordinal) ? ColdOpenFile
                    : key.Contains("v2", StringComparison.Ordinal) ? CutawayFile : EndCardFile;
                return new ProjectWorkspaceFile(id, projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null);
            });

        var probe = new Mock<IMediaProbe>();
        int probes = 0;
        probe.Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken _) =>
            {
                probes++;
                return Task.FromResult(new MediaProbeResult(probes == 2 ? 2.0 : 1.0, 30, 1, 320, 180, "h264", null, null));
            });

        RunTimelineCutResolution cut = RunTimelineCutResolver.Resolve(Context(), Artifact(), JsonSerializer.Deserialize<VideoEditDecisionOutput>(Decision(), Web)!, Config());
        RunTimelineGeneratedClipsResult generated = await new RunTimelineGeneratedClips(files.Object, probe.Object)
            .ResolveAsync(ProjectId, Config(), Artifact(), cut.Kept, Manifest(), CancellationToken.None);
        generated.RefusedKinds.Should().BeEmpty();
        generated.Spans.Should().HaveCount(3);

        AnchorResolvedSpan[] spans = [.. cut.Kept, .. generated.Spans];
        FootageAnchors anchors = new(Artifact());
        anchors.SetResolvedSpans(spans);

        TranslatorAuthor author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0,
            [.. CutTranslator.Translate(author, JsonSerializer.Deserialize<VideoEditDecisionOutput>(Decision(), Web)!, null, spans).Actions,
             .. GeneratedTranslator.Translate(author, spans, anchors).Actions]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty(because: string.Join(",", fold.Dropped.Select(d => d.Reason)));
        return fold.Document with { Name = "generated" };
    }

    private static StepExecutionContext Context() => new()
    {
        Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
        Step = new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.ResolveRunTimeline },
        AllSteps = [],
        AccumulatedOutput = Decision(),
        StepOutputHistory = [],
        CurrentStepIndex = 0,
        IterationCount = 0,
        CorrelationId = "test",
        CancellationToken = CancellationToken.None
    };

    private string Clip(string name, string colour, string? tone, double seconds = 1)
    {
        string path = Path.Combine(_work, name + ".mp4");
        if (File.Exists(path)) return path;
        string length = seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        List<string> args = ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"color=c={colour}:s=320x180:r=30:d={length}"];
        if (tone is not null) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={tone}:sample_rate=48000:duration={length}"]);
        args.AddRange(["-t", length, "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15"]);
        if (tone is not null) args.AddRange(["-c:a", "aac", "-ac", "2"]);
        else args.Add("-an");
        args.Add(path);
        MediaOverlayParityRealFfmpegTests.Ffmpeg([.. args]);
        return path;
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
        MediaOverlayParityRealFfmpegTests.Ffmpeg([.. args]);
        return source;
    }

    private string CompileFilm()
    {
        string output = Path.Combine(_work, "compile-" + Guid.NewGuid().ToString("N") + ".mp4");
        string filter =
            "[0:v]trim=0:1,setpts=PTS-STARTPTS[v0];" +
            "[0:v]trim=2:3,setpts=PTS-STARTPTS[v1];" +
            "[1:v]trim=0:1,setpts=PTS-STARTPTS[v2];" +
            "[3:v]trim=0:1,setpts=PTS-STARTPTS[v3];" +
            "[v2][v0][v1][v3]concat=n=4:v=1:a=0[body];" +
            "[2:v]trim=0:1,setpts=PTS-STARTPTS[cut];" +
            "[body][cut]overlay=enable='between(t,2,3)'[vo]";
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", Source(), "-i", Clip("coldopen", "0xff00ff", null), "-i", Clip("cutaway", "0x00ffff", null, 2), "-i", Clip("endcard", "0xffffff", null),
            "-filter_complex", filter, "-map", "[vo]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-an", "-y", output]);
        return output;
    }

    private async Task<string> TimelineFilm(EditTimeline document)
    {
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Film] = new LocalAsset(Source(), "film|1", new MediaProbeResult(4, 30, 1, 320, 180, "h264", "aac", 48000)),
            [new AssetRef(AssetRefKind.ProjectFile, ColdOpenFile)] = new LocalAsset(Clip("coldopen", "0xff00ff", null), "cold|1", new MediaProbeResult(1, 30, 1, 320, 180, "h264", null, null)),
            [new AssetRef(AssetRefKind.ProjectFile, CutawayFile)] = new LocalAsset(Clip("cutaway", "0x00ffff", null, 2), "cut|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
            [new AssetRef(AssetRefKind.ProjectFile, EndCardFile)] = new LocalAsset(Clip("endcard", "0xffffff", null), "end|1", new MediaProbeResult(1, 30, 1, 320, 180, "h264", null, null))
        };
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    [Fact]
    public async Task The_run_timeline_of_a_run_with_a_cutaway_a_cold_open_and_an_end_card_matches_the_compiles_film()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;

        EditTimeline document = await FoldDocumentAsync();
        string compileFilm = CompileFilm();
        string timelineFilm = await TimelineFilm(document);

        double[] times = [0.5, 1.5, 2.5, 3.5];
        Seen compileSeen = Look(compileFilm, times);
        Seen timelineSeen = Look(timelineFilm, times);

        compileSeen.Seconds.Should().BeApproximately(4.0, 0.1);
        timelineSeen.Seconds.Should().BeApproximately(compileSeen.Seconds, LengthLimit, "the program is as long as the compile's");
        double worst = 0;
        for (int i = 0; i < times.Length; i++)
        {
            double gap = compileSeen.Picture[i].Zip(timelineSeen.Picture[i], (x, y) => Math.Abs(x - y)).Max();
            worst = Math.Max(worst, gap);
            gap.Should().BeLessThan(PictureLimit, $"the picture at {times[i]} s (compile {compileSeen.Picture[i].Average():F0}, timeline {timelineSeen.Picture[i].Average():F0})");
        }

        worst.Should().Be(0.0, "the requested cutaway length (1 s) bounds the window even though the generated clip is 2 s");
        Math.Abs(compileSeen.Seconds - timelineSeen.Seconds).Should().BeLessThan(0.01);

        Note("generated-clip parity", (worst, 0, Math.Abs(compileSeen.Seconds - timelineSeen.Seconds)));
    }

    private static readonly (double Start, double End) InsertWindow = (0.2, 0.9);
    private static readonly (int X, int Y, int W, int H) InsertQuad = (80, 40, 160, 100);

    private static ResolvedScreenInsert ScreenInsert(string path) => new(
        "r0", path, InsertWindow.Start, InsertWindow.End,
        [
            new InsertQuadFrame(0, 80, 40, 240, 40, 80, 140, 240, 140),
            new InsertQuadFrame(30, 80, 40, 240, 40, 80, 140, 240, 140)
        ], 30, 1);

    private static VideoCompileStepConfig InsertConfig() => Config() with
    {
        EnableInserts = true,
        MaxInsertExprKeyframes = 64,
        GeneratedClipAudio = GeneratedAudioMode.Keep
    };

    private static string ScreenRunManifest() => JsonSerializer.Serialize(new
    {
        version = 1,
        clips = new object[]
        {
            new { clipId = "v2", purpose = "Cutaway", anchor = "s2", status = "succeeded", storageKey = Key("v2"), durationSeconds = 1 },
            new { clipId = "v4", purpose = "ScreenContent", anchor = "s0", status = "succeeded", storageKey = Key("v4"), durationSeconds = 1 }
        }
    });

    private async Task<EditTimeline> FoldScreenRunAsync(ResolvedScreenInsert resolvedInsert)
    {
        var files = new Mock<IProjectFileWorkspace>();
        files
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, _, dest, _, _) => { File.WriteAllBytes(dest, [0x00, 0x01]); return Task.CompletedTask; });
        files
            .Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus summary,
                FileIndexingStatus indexing, CancellationToken _, string category) =>
            {
                Guid id = key.Contains("v4", StringComparison.Ordinal) ? ScreenContentFile : CutawayFile;
                return new ProjectWorkspaceFile(id, projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null);
            });

        var probe = new Mock<IMediaProbe>();
        probe.Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken _) => Task.FromResult(new MediaProbeResult(2, 30, 1, 320, 180, "h264", "aac", 48000)));

        VideoCompileStepConfig config = InsertConfig();
        RunTimelineCutResolution cut = RunTimelineCutResolver.Resolve(Context(), Artifact(), JsonSerializer.Deserialize<VideoEditDecisionOutput>(Decision(), Web)!, config);
        RunTimelineGeneratedClipsResult generated = await new RunTimelineGeneratedClips(files.Object, probe.Object)
            .ResolveAsync(ProjectId, config, Artifact(), cut.Kept, ScreenRunManifest(), CancellationToken.None);
        generated.RefusedKinds.Should().BeEmpty();
        generated.Spans.Should().HaveCount(1);
        generated.Spans[0].Kind.Should().Be(AnchorResolvedSpanKinds.Cutaway);
        generated.Spans[0].Audio.Should().BeFalse("a Keep cutaway is picture only, so the film's own sound is left alone");

        var applied = new JsonObject
        {
            ["appliedInserts"] = new JsonArray(new JsonObject { ["regionId"] = "r0", ["contentFileId"] = ScreenContentFile.ToString() })
        };
        AnchorInsert keptInsert = VideoCompileStepExecutor.BuildKeptInserts(config, [resolvedInsert], applied, 320, 180).Single();
        keptInsert.Unsupported.Should().BeNull("the generated screen clip is a project file the insert can name");

        AnchorResolvedSpan[] spans = [.. cut.Kept, .. generated.Spans];
        FootageAnchors anchors = new(Artifact());
        anchors.SetResolvedSpans(spans);
        anchors.AddInsert(keptInsert);

        TranslatorAuthor author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0,
            [.. CutTranslator.Translate(author, JsonSerializer.Deserialize<VideoEditDecisionOutput>(Decision(), Web)!, null, spans).Actions,
             .. GeneratedTranslator.Translate(author, spans, anchors).Actions,
             .. InsertTranslator.Translate(author, [resolvedInsert]).Actions]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty(because: string.Join(",", fold.Dropped.Select(d => d.Reason)));
        return fold.Document with { Name = "screen-content" };
    }

    private string CompileScreenRun(string screen, string cutaway)
    {
        string output = Path.Combine(_work, "compile-screen-" + Guid.NewGuid().ToString("N") + ".mp4");
        string prep =
            "[0:v]trim=0:1,setpts=PTS-STARTPTS[v0];" +
            "[0:v]trim=2:3,setpts=PTS-STARTPTS[v1];" +
            "[v0][v1]concat=n=2:v=1:a=0[body];" +
            "[2:v]trim=0:2,setpts=PTS-STARTPTS[cut];" +
            "[body][cut]overlay=enable='between(t,1,2)'[painted];" +
            "[0:a]atrim=0:1,asetpts=PTS-STARTPTS[a0];" +
            "[0:a]atrim=2:3,asetpts=PTS-STARTPTS[a1];" +
            "[a0][a1]concat=n=2:v=0:a=1[aout]";
        string chain = prep + ";" + string.Join(";", ScreenInsertFilterBuilder.BuildFilterChain("[painted]", [ScreenInsert(screen)], 320, 180, _ => 1, "[vout]"));
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", Source(), "-i", screen, "-i", cutaway, "-filter_complex", chain,
            "-map", "[vout]", "-map", "[aout]", "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ar", "48000", "-ac", "2", "-y", output]);
        return output;
    }

    [Fact]
    public async Task A_generated_screen_insert_and_a_keep_audio_cutaway_match_the_compiles_film()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;

        string screen = Clip("screen", "0xff00ff", null);
        string cutaway = Clip("cutaway", "0x00ffff", "1500", 2);
        EditTimeline document = await FoldScreenRunAsync(ScreenInsert(screen));

        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Film] = new LocalAsset(Source(), "film|1", new MediaProbeResult(4, 30, 1, 320, 180, "h264", "aac", 48000)),
            [new AssetRef(AssetRefKind.ProjectFile, ScreenContentFile)] = new LocalAsset(screen, "screen|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
            [new AssetRef(AssetRefKind.ProjectFile, CutawayFile)] = new LocalAsset(cutaway, "cut|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", "aac", 48000))
        };
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string timelineFilm = Path.Combine(_work, "out-screen-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, timelineFilm, env, CancellationToken.None);

        string compileFilm = CompileScreenRun(screen, cutaway);
        double[] times = [0.1, 0.5, 0.8, 1.5, 1.9];
        Seen compileSeen = Look(compileFilm, times);
        Seen timelineSeen = Look(timelineFilm, times);

        compileSeen.Seconds.Should().BeApproximately(2.0, 0.1);
        timelineSeen.Seconds.Should().BeApproximately(compileSeen.Seconds, LengthLimit, "the program is as long as the compile's");

        foreach (double t in times)
            MediaOverlayParityRealFfmpegTests.RectDiff(
                MediaOverlayParityRealFfmpegTests.Frame(compileFilm, t), MediaOverlayParityRealFfmpegTests.Frame(timelineFilm, t))
                .Should().BeLessThan(PictureLimit, $"the picture at {t} s");

        foreach (double t in new[] { 0.5, 0.8 })
            MediaOverlayParityRealFfmpegTests.RectDiff(
                MediaOverlayParityRealFfmpegTests.Frame(compileFilm, t), MediaOverlayParityRealFfmpegTests.Frame(timelineFilm, t), InsertQuad)
                .Should().BeLessThan(6.0, $"the generated screen insert inside its quad at {t} s");

        for (int i = 0; i < times.Length; i++)
            timelineSeen.Sound[i].Should().BeApproximately(compileSeen.Sound[i], SoundLimit, $"the sound at {times[i]} s");
        timelineSeen.Sound[3].Should().BeGreaterThan(-40, "the Keep cutaway leaves the film's own sound playing");

        Note("generated screen insert and keep-audio cutaway", (0, 0, Math.Abs(compileSeen.Seconds - timelineSeen.Seconds)));
    }
}
