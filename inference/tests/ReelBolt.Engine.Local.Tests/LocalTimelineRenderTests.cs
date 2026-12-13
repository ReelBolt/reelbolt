using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalTimelineRenderTests : IDisposable
{
    private static readonly Guid Analysis = Guid.Parse("3c1f0a52-9d4e-4b7a-8e21-6a5b4c3d2e10");
    private static readonly Guid ClipId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-render-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectFolder;
    private readonly LocalStore _store;
    private readonly TimelineStore _timelines;
    private readonly ProjectRecord _project;
    private readonly string _sourcePath;
    private readonly FileRecord _source;
    private readonly Guid _timelineId;
    private readonly EditTimeline _document;
    private readonly TimelineRenderStepConfig _config;

    public LocalTimelineRenderTests()
    {
        _projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(_projectFolder);
        _store = new LocalStore(_root);
        _project = _store.UpsertProject("trip", _projectFolder);
        _timelines = new TimelineStore(_store);
        _sourcePath = Path.Combine(_projectFolder, "source.mp4");
        MakeSource(_sourcePath);
        _source = new FileRecord(
            Guid.NewGuid(), _project.Id, "source.mp4", new FileInfo(_sourcePath).Length,
            new FileInfo(_sourcePath).LastWriteTimeUtc.Ticks, HashFile(_sourcePath), FileKinds.Video, null, FileStates.Indexed,
            DateTimeOffset.UtcNow);
        _store.InsertFile(_source);

        _timelineId = Guid.NewGuid();
        _document = Document(_project.Id, _timelineId);
        _timelines.Insert(new TimelineRecord(
            _timelineId, _project.Id, _document.Name,
            JsonSerializer.Serialize(_document, EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        _config = new TimelineRenderStepConfig(_timelineId, Preset: TimelineRenderPreset.Master, OutputFileName: "film.mp4");

        WriteCloudMasks();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_run_timeline_named_document_is_refused_before_any_render()
    {
        Guid id = Guid.NewGuid();
        EditTimeline document = _document with { Id = id, Name = RunTimelineDocumentNames.Shadow };
        _timelines.Insert(new TimelineRecord(
            id, _project.Id, document.Name,
            JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        var config = new TimelineRenderStepConfig(id, Preset: TimelineRenderPreset.Master, OutputFileName: "run.mp4");

        Func<Task> act = () => Renderer().RenderAsync(_project.Id, id, config, null, default);

        (await act.Should().ThrowAsync<LocalRenderException>()).Which.Code.Should().Be(LocalRenderCodes.RunTimelineUnsupported);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Real_ffmpeg_cloud_masks_render_the_matte_and_match_the_direct_render_bytes()
    {
        // Given a project with a two-track cloud mask
        var render = Renderer();

        // When it renders
        var first = await render.RenderAsync(_project.Id, _timelineId, _config, null, default);

        // Then the mask keeps the left half and drops the right half
        byte[] rendered = Frame(first.OutputPath, 10, 320, 180);
        byte[] original = Frame(_sourcePath, 10, 320, 180);
        (int X, int Y) left = Brightest(original, 20, 140, 10);
        (int X, int Y) right = Brightest(original, 180, 300, 10);
        Sum(rendered, left).Should().BeGreaterThan(Sum(original, left) / 2, "the left half is kept");
        Sum(rendered, right).Should().BeLessThan(24, "the right half is dropped");
        first.OutputFileName.Should().Be("film.mp4");
        _store.ListFiles(_project.Id).Should().Contain(file => file.Id == first.FileId && file.RelPath == "renders/film.mp4");

        // When the same document renders directly with the same local mask files and no cache
        var directPath = Path.Combine(_root, "direct.mp4");
        var directScratch = Path.Combine(_root, "direct-scratch");
        Directory.CreateDirectory(directScratch);
        var environment = new TimelineRenderEnvironment(
            new FfmpegVideoToolRunner(new VideoEditingOptions(), NullLogger<FfmpegVideoToolRunner>.Instance),
            directScratch,
            FontPath(),
            TimeSpan.FromSeconds(1800),
            4,
            NullRegionCache.Instance,
            _project.Id,
            SegmentationMasks: MaskMap())
        {
            Clearance = null,
        };
        var direct = await new TimelineRenderer(NullLogger.Instance)
            .RenderAsync(TimelineFlattener.Flatten(_document), _config, Assets(), directPath, environment, default);

        // Then both runs produced the same file bytes
        HashFile(first.OutputPath).Should().Be(HashFile(direct.OutputPath));

        // And a second render never overwrites the first user file
        var second = await render.RenderAsync(_project.Id, _timelineId, _config, null, default);
        second.OutputFileName.Should().Be("film (2).mp4");
        File.Exists(Path.Combine(_projectFolder, "renders", "film.mp4")).Should().BeTrue();
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Real_ffmpeg_a_tampered_mask_refuses_the_render_and_registers_no_file()
    {
        // Given a verified cloud mask that is then rewritten
        File.WriteAllText(MaskPath("g1"), "tampered");
        var filesBefore = _store.ListFiles(_project.Id).Count;

        // When the timeline renders
        var act = () => Renderer().RenderAsync(_project.Id, _timelineId, _config, null, default);

        // Then it is refused with the code and no output file is registered
        var error = await act.Should().ThrowAsync<LocalRenderException>();
        error.Which.Code.Should().Be(LocalErrorCodes.SegmentationMaskUnverified);
        _store.ListFiles(_project.Id).Should().HaveCount(filesBefore);
        Directory.Exists(Path.Combine(_projectFolder, "renders")).Should().BeFalse();
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_symlinked_renders_folder_refuses_the_render_and_writes_nothing_outside()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_projectFolder, "renders"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        var act = () => Renderer().RenderAsync(_project.Id, _timelineId, _config, null, default);

        var error = await act.Should().ThrowAsync<LocalRenderException>();
        error.Which.Code.Should().Be(LocalRenderCodes.OutputUnsafe);
        Directory.EnumerateFileSystemEntries(outside).Should().BeEmpty();
    }

    private LocalTimelineRender Renderer() =>
        new(_store, _timelines, new LocalRenderOptions { Editing = new VideoEditingOptions(), FontFilePath = FontPath() });

    private Dictionary<AssetRef, LocalAsset> Assets()
    {
        var reference = new AssetRef(AssetRefKind.ProjectFile, _source.Id, null);
        var runner = new FfmpegVideoToolRunner(new VideoEditingOptions(), NullLogger<FfmpegVideoToolRunner>.Instance);
        var probe = new FfprobeMediaProbe(runner, new VideoEditingOptions(), NullLogger<FfprobeMediaProbe>.Instance);
        return new() { [reference] = new LocalAsset(_sourcePath, _source.Sha256, probe.ProbeAsync(_sourcePath, default).GetAwaiter().GetResult()) };
    }

    private Dictionary<SegmentationMaskRef, LocalSegmentationMask> MaskMap() => new()
    {
        [new SegmentationMaskRef(Analysis, "g1")] = new LocalSegmentationMask(MaskPath("g1"), HashFile(MaskPath("g1"))),
        [new SegmentationMaskRef(Analysis, "g2")] = new LocalSegmentationMask(MaskPath("g2"), HashFile(MaskPath("g2"))),
    };

    private EditTimeline Document(Guid projectId, Guid timelineId)
    {
        var asset = new AssetRef(AssetRefKind.ProjectFile, _source.Id, null);
        var clip = new MediaClip(
            ClipId, "clip", 0, 30, asset, 0, 1.0, true, null, null, null, null, false, false, 0, 0, null,
            new ShapeMask(ShapeMask.SegmentationKind, AnalysisStepResultId: Analysis, TrackIds: ["g1"]),
            null, null, false, null, "frame", null, "stereo", null,
            [new RegionClipEffect("blur", 0.5, new ShapeMask(ShapeMask.SegmentationKind, AnalysisStepResultId: Analysis, TrackIds: ["g2"]))]);
        return new EditTimeline(
            timelineId, projectId, "doc", Settings,
            [new Track(Guid.Parse("44444444-4444-4444-8444-444444444444"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])],
            []);
    }

    private string MaskPath(string track) => Path.Combine(SegmentationRegistry.FolderOf(_projectFolder), track + ".mkv");

    private void WriteCloudMasks()
    {
        var folder = SegmentationRegistry.FolderOf(_projectFolder);
        Directory.CreateDirectory(folder);
        MakeMask(MaskPath("g1"), leftKeeps: true);
        MakeMask(MaskPath("g2"), leftKeeps: false);
        var artifact = Encoding.UTF8.GetBytes(
            $$"""{"segmentationTracks":[{"id":"g1","sourceIndex":0,"frameCount":30,"fps":30},{"id":"g2","sourceIndex":0,"frameCount":30,"fps":30}],"sources":[{"sourceIndex":0,"projectFileId":"{{_source.Id}}"}]}""");
        File.WriteAllBytes(Path.Combine(folder, "artifact.json"), artifact);
        var manifest = $$"""
            {"entries":[{"analysisStepResultId":"{{Analysis}}","trackIds":["g1","g2"],"file":"g1.mkv","sha256":"{{HashFile(MaskPath("g1"))}}","tracks":[{"id":"g1","file":"g1.mkv","sha256":"{{HashFile(MaskPath("g1"))}}"},{"id":"g2","file":"g2.mkv","sha256":"{{HashFile(MaskPath("g2"))}}"}],"artifactFile":"artifact.json","artifactSha256":"{{Convert.ToHexStringLower(SHA256.HashData(artifact))}}"}]}
            """;
        File.WriteAllText(Path.Combine(folder, SegmentationRegistry.ManifestFileName), manifest);
    }

    private static void MakeSource(string path) =>
        Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=1",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "1", path);

    private static void MakeMask(string path, bool leftKeeps)
    {
        string box = leftKeeps ? "drawbox=x=160:y=0:w=160:h=180:c=black:t=fill" : "drawbox=x=0:y=0:w=160:h=180:c=black:t=fill";
        Run("ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"color=c=white:s=320x180:r=30:d=1,{box}",
            "-c:v", "ffv1", "-pix_fmt", "gray", path);
    }

    private static string FontPath()
    {
        string? found = Directory.Exists("/usr/share/fonts")
            ? Directory.EnumerateFiles("/usr/share/fonts", "*.ttf", SearchOption.AllDirectories).FirstOrDefault()
            : null;
        return found ?? new VideoEditingOptions().FontFilePath;
    }

    private static byte[] Frame(string video, int index, int width, int height)
    {
        using var process = Process.Start(new ProcessStartInfo("ffmpeg")
        {
            ArgumentList = { "-hide_banner", "-loglevel", "error", "-i", video, "-vf", $"select=eq(n\\,{index})", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" },
            RedirectStandardOutput = true,
        })!;
        using var memory = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(memory);
        process.WaitForExit();
        memory.Length.Should().Be(width * height * 3);
        return memory.ToArray();
    }

    private static (int X, int Y) Brightest(byte[] frame, int fromX, int toX, int y)
    {
        (int X, int Y) best = (fromX, y);
        var bestSum = -1;
        for (var x = fromX; x < toX; x += 3)
        {
            var sum = Sum(frame, (x, y));
            if (sum > bestSum)
            {
                bestSum = sum;
                best = (x, y);
            }
        }

        return best;
    }

    private static int Sum(byte[] rgb, (int X, int Y) point)
    {
        var index = ((point.Y * 320) + point.X) * 3;
        return rgb[index] + rgb[index + 1] + rgb[index + 2];
    }

    private static void Run(string exe, params string[] args)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardError = true };
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, error);
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

}
