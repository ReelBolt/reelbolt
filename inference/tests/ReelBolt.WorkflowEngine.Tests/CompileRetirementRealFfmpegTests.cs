#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The converted film on the real ffmpeg: each scoped render of a converted run films what its compile cut (PSNR at the calibrated golden-parity
/// floor), and a second compile's film holds none of the first compile's picture. The compile's cut is made by ffmpeg directly from the same
/// source range the compile's plan step decided; the render is the real <see cref="TimelineRenderer"/> over the run timeline folded for that scope
/// (the author tracks of the steps <see cref="RunTimelineScope.LeftOut"/> does not leave out).
/// </summary>
public sealed class CompileRetirementRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly string _work = Path.Combine(Path.GetTempPath(), "compile-retire-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<AssetRef, LocalAsset> _assets = [];

    public CompileRetirementRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed record Source(AssetRef Reference, string Path);

    private Source MakeSource(string name, int hueDegrees, double seconds)
    {
        string path = Path.Combine(_work, name + ".mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=30", "-f", "lavfi", "-i", "sine=f=440:sample_rate=48000", "-vf", $"hue=h={hueDegrees}",
            "-t", seconds.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", "-c:a", "aac", "-ac", "2", path]);
        AssetRef reference = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        _assets[reference] = new LocalAsset(path, name + "|" + Guid.NewGuid().ToString("N"), new MediaProbeResult(seconds, 30, 1, 320, 180, "h264", "aac", 48000));
        return new Source(reference, path);
    }

    private string CompileCut(Source source, double fromSeconds, double lengthSeconds)
    {
        string output = Path.Combine(_work, "compile-" + Guid.NewGuid().ToString("N") + ".mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-i", source.Path, "-ss", fromSeconds.ToString(CultureInfo.InvariantCulture),
            "-t", lengthSeconds.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ac", "2", output]);
        return output;
    }

    private static (Track Video, Track Audio) AuthorTracks(AssetRef asset, long sourceIn, long frames)
    {
        Track video = new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "cut", 0, frames, asset, SourceIn: sourceIn)]);
        Track audio = new(Guid.NewGuid(), TrackKind.Audio, "A", null, 48, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "cut", 0, frames, asset, SourceIn: sourceIn)]);
        return (video, audio);
    }

    private async Task<string> RenderFoldAsync(IEnumerable<(Track Video, Track Audio)> authors)
    {
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, null);
        List<Track> tracks = [.. authors.SelectMany(a => new[] { a.Video, a.Audio })];
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "fold", settings, tracks, []);
        FfmpegVideoToolRunner runner = new(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 },
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string output = Path.Combine(_work, "film-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N")), "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId)
        { Clearance = StoredClearance.For(doc) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), _assets, output, env, CancellationToken.None);
        return output;
    }

    private async Task<double> PsnrAsync(string reference, string candidate)
    {
        FfmpegVideoToolRunner runner = new(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 },
            NullLogger<FfmpegVideoToolRunner>.Instance);
        return (await new PsnrComparer(runner, TimeSpan.FromMinutes(2)).CompareAsync(reference, candidate)).AverageDb;
    }

    private static async Task<ExecutionRunPlan> ConvertAsync(string key, WorkflowDefinitionKind kind)
    {
        (List<WorkflowStep> steps, Dictionary<Guid, AgentType> types) = ConversionSeeds.OfTemplate(WorkflowTemplateCatalog.GetByKey(key)!);
        ConversionSeeds.Seeded seeded = await ConversionSeeds.SeedAsync(key, steps, types, kind, snapshot: true);
        await using WorkflowEngineDbContext db = seeded.Db;
        return await ExecutionSnapshotter.PrepareAsync(db, await ConversionSeeds.ReloadAsync(db, seeded.ExecutionId), CancellationToken.None);
    }

    private static IReadOnlyList<Guid> ScopeOf(WorkflowStep render) =>
        JsonSerializer.Deserialize<TimelineRenderStepConfig>(render.TimelineRenderConfigJson!, Web)!.ScopeStepIds!;

    [X264Fact]
    public async Task Two_compiles_on_one_path_render_two_scoped_films_each_matching_its_compile_and_the_second_holds_none_of_the_first()
    {
        ExecutionRunPlan plan = await ConvertAsync("video-derush-edit", WorkflowDefinitionKind.ExecutionSnapshot);
        List<WorkflowStep> compiles = [.. plan.Steps.Where(RenderPlanStep.Is).OrderBy(s => s.StepOrder)];
        List<WorkflowStep> renders = [.. plan.Steps.Where(s => s.StepType == StepType.TimelineRender).OrderBy(s => s.StepOrder)];
        compiles.Should().HaveCount(2);
        renders.Should().HaveCount(2);
        ScopeOf(renders[0]).Should().Contain(compiles[0].Id).And.NotContain(compiles[1].Id);
        ScopeOf(renders[1]).Should().Contain(compiles[1].Id).And.NotContain(compiles[0].Id);

        Source first = MakeSource("first", 0, 4);
        Source second = MakeSource("second", 180, 4);
        Dictionary<Guid, (Track Video, Track Audio)> authored = new()
        {
            [compiles[0].Id] = AuthorTracks(first.Reference, 30, 60),
            [compiles[1].Id] = AuthorTracks(second.Reference, 15, 75)
        };
        string firstCompile = CompileCut(first, 1.0, 2.0);
        string secondCompile = CompileCut(second, 0.5, 2.5);

        IReadOnlySet<Guid> leftOutOfFirst = RunTimelineScope.LeftOut(plan.Steps, ScopeOf(renders[0]));
        IReadOnlySet<Guid> leftOutOfSecond = RunTimelineScope.LeftOut(plan.Steps, ScopeOf(renders[1]));
        string firstFilm = await RenderFoldAsync(authored.Where(a => !leftOutOfFirst.Contains(a.Key)).Select(a => a.Value));
        string secondFilm = await RenderFoldAsync(authored.Where(a => !leftOutOfSecond.Contains(a.Key)).Select(a => a.Value));

        Duration(firstFilm).Should().BeApproximately(Duration(firstCompile), 0.15);
        Duration(secondFilm).Should().BeApproximately(Duration(secondCompile), 0.15);
        (await PsnrAsync(firstCompile, firstFilm)).Should().BeGreaterThanOrEqualTo(36.0);
        (await PsnrAsync(secondCompile, secondFilm)).Should().BeGreaterThanOrEqualTo(36.0);
        (await PsnrAsync(firstCompile, secondFilm)).Should().BeLessThan(20.0, "the second film holds none of the first film's picture");
        Duration(secondFilm).Should().BeLessThan(Duration(firstCompile) + Duration(secondCompile) - 0.5, "the second film is its own cut, not the first cut followed by it");
    }

    [X264Fact]
    public async Task A_stored_replay_snapshot_with_a_compile_converts_in_place_and_its_film_matches_the_compile()
    {
        ExecutionRunPlan plan = await ConvertAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey, WorkflowDefinitionKind.ExecutionSnapshot);
        WorkflowStep compile = plan.Steps.Single(RenderPlanStep.Is);
        WorkflowStep render = plan.Steps.Single(s => s.StepType == StepType.TimelineRender);
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);

        Source source = MakeSource("replay", 0, 4);
        string compileFilm = CompileCut(source, 1.0, 2.0);
        IReadOnlySet<Guid> leftOut = RunTimelineScope.LeftOut(plan.Steps, [compile.Id]);
        string film = await RenderFoldAsync(new Dictionary<Guid, (Track Video, Track Audio)> { [compile.Id] = AuthorTracks(source.Reference, 30, 60) }
            .Where(a => !leftOut.Contains(a.Key)).Select(a => a.Value));

        render.TimelineRenderConfigJson.Should().Contain("useRunTimeline");
        Duration(film).Should().BeApproximately(Duration(compileFilm), 0.15);
        (await PsnrAsync(compileFilm, film)).Should().BeGreaterThanOrEqualTo(36.0);
    }

    private static double Duration(string path)
    {
        string text = RunText("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", path]);
        return double.Parse(text.Trim(), CultureInfo.InvariantCulture);
    }

    private static void Run(string tool, IEnumerable<string> args) => RunText(tool, args);

    private static string RunText(string tool, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args)
            info.ArgumentList.Add(arg);
        using Process process = Process.Start(info)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(60_000);
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
        return stdout.Result;
    }
}
