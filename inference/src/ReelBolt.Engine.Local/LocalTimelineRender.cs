using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.Engine.Local;

/// <summary>Named codes the local renderer answers.</summary>
public static class LocalRenderCodes
{
    public const string InvalidRenderConfig = "INVALID_RENDER_CONFIG";
    public const string NotFound = "NOT_FOUND";
    public const string RevisionNotFound = "REVISION_NOT_FOUND";
    public const string AssetNotAvailable = "ASSET_NOT_AVAILABLE";
    public const string InsertIntentsUnsupported = "INSERT_INTENTS_UNSUPPORTED";
    public const string RunTimelineUnsupported = "RUN_TIMELINE_UNSUPPORTED";
    public const string RenderFailed = "RENDER_FAILED";
    public const string OutputUnsafe = "RENDER_OUTPUT_UNSAFE";
    public const string FontNotAvailable = "FONT_NOT_AVAILABLE";
}

/// <summary>A named render refusal: the code a caller maps and one plain sentence.</summary>
public sealed class LocalRenderException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>One revision of a timeline, loaded for a render.</summary>
public sealed record LocalRenderRevision(EditTimeline Document, int Revision);

/// <summary>A finished local render: its report and the project file it became.</summary>
public sealed record LocalRenderResult(
    JsonObject Report,
    string OutputPath,
    Guid FileId,
    string Preset,
    string OutputFileName,
    double DurationSec,
    long SizeBytes);

/// <summary>
/// Renders a stored timeline to a project file with the shared <see cref="TimelineRenderer"/>. Assets are the
/// project's own indexed files, segmentation masks are the verified cloud-made masks (see
/// <see cref="LocalSegmentationMasks"/>), and the finished film is registered in <c>files</c> so the file content
/// route serves it. There is no moderation or publish gate locally.
/// </summary>
public sealed class LocalTimelineRender(
    LocalStore store,
    TimelineStore timelines,
    LocalRenderOptions options,
    ILogger? logger = null,
    ILoggerFactory? loggerFactory = null)
{
    private const int MinRenderTimeoutSeconds = 30;
    private const string RendersFolder = "renders";
    private const string ScratchFolder = "scratch";

    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;

    public LocalRenderRevision LoadRevision(Guid projectId, Guid timelineId, int? revision)
    {
        var record = timelines.Find(projectId, timelineId)
            ?? throw new LocalRenderException(LocalRenderCodes.NotFound, "The timeline does not exist in this project.");
        int chosen = revision ?? record.Revision;
        if (chosen < 1)
        {
            throw new LocalRenderException(LocalRenderCodes.InvalidRenderConfig, "revision must be >= 1 when supplied.");
        }

        string json;
        if (chosen == record.Revision)
        {
            json = record.DocumentJson;
        }
        else
        {
            json = timelines.SnapshotDocument(timelineId, chosen)
                ?? throw new LocalRenderException(
                    LocalRenderCodes.RevisionNotFound,
                    $"Revision {chosen} is not the current revision and has no snapshot, so it cannot be rendered.");
        }

        var document = JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options)
            ?? throw new LocalRenderException(LocalRenderCodes.RenderFailed, "The stored timeline document could not be read.");
        return new LocalRenderRevision(document, chosen);
    }

    private void RequireShippedFonts(EditTimeline document)
    {
        if (!options.UseShippedFonts)
        {
            return;
        }

        var items = document.Tracks.SelectMany(track => track.Items ?? []).ToList();
        if (!items.Any(item => item is TitleClip or Caption))
        {
            return;
        }

        RequireFontFile(options.ResolveFontFilePath());
        foreach (var caption in items.OfType<Caption>().Where(caption => caption.FontSizePx is not null))
        {
            if (Enum.TryParse(caption.Font, ignoreCase: true, out CaptionFont font)
                && CaptionFontCatalog.Get(font).FileName is { } fileName)
            {
                RequireFontFile(Path.Combine(options.ResolveCaptionFontsDir()!, fileName));
            }
        }
    }

    private static void RequireFontFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new LocalRenderException(
                LocalRenderCodes.FontNotAvailable,
                $"The font file {Path.GetFileName(path)} is missing from the fonts folder of the engine.");
        }
    }

    public async Task<LocalRenderResult> RenderAsync(
        Guid projectId,
        Guid timelineId,
        TimelineRenderStepConfig config,
        Action<string, int>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);

        var project = store.FindProject(projectId)
            ?? throw new LocalRenderException(LocalRenderCodes.NotFound, "The project does not exist.");

        var errors = config.Validate();
        if (errors.Count > 0)
        {
            throw new LocalRenderException(LocalRenderCodes.InvalidRenderConfig, string.Join(" ", errors));
        }

        LocalRenderRevision revision = LoadRevision(projectId, timelineId, config.Revision);
        if (string.Equals(revision.Document.Name, RunTimelineDocumentNames.Shadow, StringComparison.Ordinal))
        {
            throw new LocalRenderException(
                LocalRenderCodes.RunTimelineUnsupported,
                "A run timeline needs the hosted censor guard, so it cannot be rendered locally.");
        }

        var document = TimelineFlattener.Flatten(revision.Document);
        if (document.Tracks.SelectMany(track => track.Items ?? []).OfType<InsertClip>().Any(insert => insert.InsertIntent is not null))
        {
            throw new LocalRenderException(
                LocalRenderCodes.InsertIntentsUnsupported,
                "An insert intent needs the hosted engine's analysis, so this timeline cannot be rendered locally.");
        }

        RequireShippedFonts(document);

        var runner = new FfmpegVideoToolRunner(options.Editing, _loggerFactory.CreateLogger<FfmpegVideoToolRunner>());
        var probe = new FfprobeMediaProbe(runner, options.Editing, _loggerFactory.CreateLogger<FfprobeMediaProbe>());
        var scratch = Path.Combine(store.Root, LocalStore.StateDirectoryName, ScratchFolder, "render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var temporary = Path.Combine(scratch, "delivery");
        try
        {
            var assets = await ResolveAssetsAsync(project, document, probe, ct).ConfigureAwait(false);
            var segmentation = await LocalSegmentationMasks
                .ResolveAsync(
                    document, projectId, assets, timelines.Segmentation,
                    (path, token) => probe.ProbeAsync(path, token), Path.Combine(scratch, "masks"), ct)
                .ConfigureAwait(false);
            if (segmentation.RefusalCode is { } refusalCode)
            {
                throw new LocalRenderException(refusalCode, segmentation.Refusal ?? "A segmentation mask could not be verified.");
            }

            ResolvedRenderTarget target = TimelineRenderPresets.Resolve(config, document.Settings);
            temporary = Path.Combine(scratch, "delivery" + target.Extension);
            var environment = new TimelineRenderEnvironment(
                Runner: runner,
                ScratchDirectory: scratch,
                FontFilePath: options.ResolveFontFilePath(),
                Timeout: TimeSpan.FromSeconds(Math.Clamp(
                    options.Editing.CompileTimeoutSeconds, MinRenderTimeoutSeconds, SourceTimeoutPolicy.MaxSeconds)),
                Threads: Math.Max(1, options.Editing.FfmpegThreads),
                Cache: new FolderRegionCache(store.Root),
                ProjectId: projectId,
                Progress: progress is null ? null : (stage, percent) =>
                {
                    progress(stage, percent);
                    return Task.CompletedTask;
                },
                SegmentationMasks: segmentation.Masks.Count == 0 ? null : segmentation.Masks,
                CaptionFontsDir: options.ResolveCaptionFontsDir())
            {
                Clearance = null,
                StreamCopy = false,
            };

            TimelineRenderResult result;
            try
            {
                result = await new TimelineRenderer(_logger)
                    .RenderAsync(document, config, assets, temporary, environment, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not LocalRenderException)
            {
                throw new LocalRenderException(LocalRenderCodes.RenderFailed, Describe(ex, project, scratch));
            }

            var renders = RenderDirectory(project);
            var outputName = AvailableName(renders, Path.GetFileNameWithoutExtension(config.OutputFileName) + target.Extension);
            var outputPath = Path.Combine(renders, outputName);
            MoveFile(temporary, outputPath);
            if (!ResolvedPath.IsInside(project.Path, outputPath))
            {
                DeleteQuietly(outputPath);
                throw UnsafeOutput("the render output resolved outside the project folder");
            }

            MediaProbeResult stored;
            try
            {
                stored = await probe.ProbeAsync(outputPath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DeleteQuietly(outputPath);
                throw new LocalRenderException(LocalRenderCodes.RenderFailed, Describe(ex, project, scratch));
            }

            var info = new FileInfo(outputPath);
            var sha = await Sha256Async(outputPath, ct).ConfigureAwait(false);
            var record = new FileRecord(
                Guid.NewGuid(),
                projectId,
                RendersFolder + "/" + outputName,
                info.Length,
                info.LastWriteTimeUtc.Ticks,
                sha,
                FileKinds.Video,
                JsonSerializer.Serialize(stored, JsonSerializerOptions.Web),
                FileStates.Indexed,
                DateTimeOffset.UtcNow);
            store.InsertFile(record);

            JsonObject report = TimelineRenderReport.Build(
                config,
                timelineId,
                revision.Revision,
                result.Target,
                result,
                outputStorageKey: null,
                timelineStorageKey: null,
                artifactStorageKey: null,
                result.Target.Fps);
            return new LocalRenderResult(
                report,
                outputPath,
                record.Id,
                config.Preset.ToString(),
                outputName,
                result.Plan.DurationFrames / result.Target.Fps,
                info.Length);
        }
        finally
        {
            DeleteQuietly(temporary);
            DeleteDirectoryQuietly(scratch);
        }
    }

    /// <summary>
    /// The project's <c>renders</c> folder, resolved before anything is written. A symlink (a pre-existing
    /// <c>renders</c> pointing elsewhere) or a path that is not a real folder directly under the project refuses the
    /// render, so the output and its <c>files</c> row cannot leave the project's real path.
    /// </summary>
    internal static string RenderDirectory(ProjectRecord project)
    {
        var renders = Path.Combine(project.Path, RendersFolder);
        if (ResolvedPath.IsLink(renders))
        {
            throw UnsafeOutput("the project's renders folder is a symbolic link");
        }

        if (File.Exists(renders) && !Directory.Exists(renders))
        {
            throw UnsafeOutput("the project's renders path is a file, not a folder");
        }

        try
        {
            Directory.CreateDirectory(renders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw UnsafeOutput("the project's renders folder could not be created");
        }

        var parent = Path.GetDirectoryName(Path.GetFullPath(renders));
        if (ResolvedPath.IsLink(renders) || parent is null
            || !ResolvedPath.IsInside(project.Path, renders) || !ResolvedPath.Same(parent, project.Path))
        {
            throw UnsafeOutput("the project's renders folder is not a real folder inside the project");
        }

        return renders;
    }

    private static LocalRenderException UnsafeOutput(string reason) =>
        new(LocalRenderCodes.OutputUnsafe, $"Refusing to write the render: {reason}.");

    private string Describe(Exception ex, ProjectRecord project, string? scratch = null) =>
        RenderErrorText.Scrub(
            ex.Message,
            (project.Path, "the project folder"),
            (scratch ?? string.Empty, "the scratch folder"),
            (store.Root, "the engine folder"));

    private async Task<Dictionary<AssetRef, LocalAsset>> ResolveAssetsAsync(
        ProjectRecord project, EditTimeline document, IMediaProbe probe, CancellationToken ct)
    {
        var files = store.ListFiles(project.Id).ToDictionary(file => file.Id);
        var luts = TimelineAssetReferences.LutFiles(document).ToHashSet();
        var assets = new Dictionary<AssetRef, LocalAsset>();
        foreach (var reference in TimelineAssetReferences.MediaSources(document).Concat(luts).Distinct())
        {
            if (assets.ContainsKey(reference))
            {
                continue;
            }

            if (reference.ProjectFileId is not { } fileId || !files.TryGetValue(fileId, out var file))
            {
                throw new LocalRenderException(
                    LocalRenderCodes.AssetNotAvailable,
                    "A source this timeline plays is not a file of this project.");
            }

            var path = Path.Combine(project.Path, file.RelPath.Replace('/', Path.DirectorySeparatorChar));
            MediaProbeResult result;
            if (luts.Contains(reference))
            {
                result = new MediaProbeResult(0, 0, 1, 0, 0, null, null, null);
            }
            else
            {
                try
                {
                    result = await probe.ProbeAsync(path, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new LocalRenderException(
                        LocalRenderCodes.AssetNotAvailable,
                        $"A source this timeline plays could not be probed: {Describe(ex, project)}");
                }
            }

            assets[reference] = new LocalAsset(path, file.Sha256, result);
        }

        return assets;
    }

    private static string AvailableName(string directory, string name)
    {
        if (!File.Exists(Path.Combine(directory, name)))
        {
            return name;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{stem} ({suffix}){extension}";
            if (!File.Exists(Path.Combine(directory, candidate)))
            {
                return candidate;
            }
        }
    }

    private static void MoveFile(string source, string destination)
    {
        try
        {
            File.Move(source, destination);
        }
        catch (IOException)
        {
            File.Copy(source, destination);
            File.Delete(source);
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

}
