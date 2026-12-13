using Microsoft.Extensions.Logging;
using ReelBolt.WorkflowEngine.Services.Storage;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>Turns a <see cref="MusicGridChoice"/> into a beat grid: the analysis facts when it has them, else the track measured in the media workspace.</summary>
public static class MusicGridResolver
{
    public const string AnalysisSource = "analysis";
    public const string MeasuredSource = "measured";

    public static async Task<ResolvedMusicGrid> ResolveAsync(
        MusicGridChoice choice, Guid projectId, IProjectFileWorkspace files, Func<Task<IMediaWorkspace?>> openWorkspace,
        IAudioExtractor extractor, ILogger logger, CancellationToken ct)
    {
        if (choice.FileId is not { } fileId)
            return new ResolvedMusicGrid(null, AnalysisSource, null, null, choice.Reason);
        if (choice.FactsGrid is { } facts)
            return new ResolvedMusicGrid(facts, AnalysisSource, choice.TrackName, fileId, null);

        IReadOnlyList<ProjectWorkspaceFile> projectFiles = await files.ListFilesAsync(projectId, ct);
        ProjectWorkspaceFile? file = projectFiles.FirstOrDefault(f => f.Id == fileId);
        if (file is null)
            return new ResolvedMusicGrid(null, MeasuredSource, choice.TrackName, fileId, "track_not_in_project");
        if (!file.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            return new ResolvedMusicGrid(null, MeasuredSource, choice.TrackName, fileId, "track_not_audio");

        IMediaWorkspace? workspace = await openWorkspace();
        if (workspace is null)
            return new ResolvedMusicGrid(null, MeasuredSource, file.OriginalFileName, fileId, "beat_grid_failed");

        MusicBeatMeasurement measured = await MusicBeatProbe.TryMeasureAsync(workspace, extractor, file, "beat-sync-music", logger, ct);
        return new ResolvedMusicGrid(measured.Analysis, MeasuredSource, file.OriginalFileName, fileId, measured.Analysis is null ? measured.Reason : null);
    }
}
