using System.Globalization;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.VideoEvents;

/// <summary>
/// The receipt a <c>VideoAnalyze</c> step in Receipt view mode hands the agents instead of the bounded view: whether each kind of
/// material exists and how much of it, in counts and words. No id, no time and no text taken from the media or from a file name.
/// What the analysis offers is counted by the same rules the read tools use, so "has.shots: 41" means 41 shots a tool will list.
/// Pure over the stored artifact.
/// </summary>
public static class VideoReceipt
{
    /// <summary>A source up to this long reads "short".</summary>
    public const double ShortUpToSec = 15;

    /// <summary>A source up to this long (and above <see cref="ShortUpToSec"/>) reads "medium"; longer reads "long".</summary>
    public const double MediumUpToSec = 120;

    /// <summary>The word for a length in seconds: short, medium or long.</summary>
    public static string LengthWord(double durationSec) =>
        durationSec <= ShortUpToSec ? "short" : durationSec <= MediumUpToSec ? "medium" : "long";

    /// <summary>
    /// The receipt. <paramref name="warningCodes"/> are the step's warning codes only (never their messages);
    /// <paramref name="degraded"/> is true when a part of the analysis failed and another run may find more.
    /// </summary>
    public static JsonObject Build(VideoAnalysisArtifact artifact, IEnumerable<string> warningCodes, bool degraded)
    {
        IReadOnlyList<VideoAnalysisSourceInfo> sourceInfos = artifact.Sources is { Count: > 0 } s
            ? s
            : [new VideoAnalysisSourceInfo(0, string.Empty, artifact.Media)];
        HashSet<int> spoken = [.. VideoAnalysisReader.OfferedSegments(artifact).Select(x => x.SourceIndex)];

        JsonArray sources = [];
        foreach (VideoAnalysisSourceInfo info in sourceInfos.OrderBy(x => x.SourceIndex))
        {
            sources.Add(new JsonObject
            {
                ["index"] = info.SourceIndex,
                ["name"] = info.IsComposition
                    ? "composition"
                    : info.ClipId is not null
                        ? "generated clip " + (info.SourceIndex + 1).ToString(CultureInfo.InvariantCulture)
                        : "source " + (info.SourceIndex + 1).ToString(CultureInfo.InvariantCulture),
                ["length"] = LengthWord(info.Media.DurationSec),
                ["hasSpeech"] = spoken.Contains(info.SourceIndex)
            });
        }

        JsonObject has = new()
        {
            ["shots"] = VideoAnalysisReader.OfferedShots(artifact).Count,
            ["speech"] = VideoAnalysisReader.OfferedSegments(artifact).Count,
            ["events"] = VideoEventOutline.DetectedEvents(artifact).Count,
            ["placements"] = VideoAnalysisReader.OfferedPlacements(artifact).Count,
            ["insertRegions"] = VideoAnalysisReader.OfferedInsertRegions(artifact).Count,
            ["tracks"] = artifact.SegmentationTracks?.Count ?? 0,
            ["music"] = VideoAnalysisReader.OfferedMusic(artifact).Count,
            ["sfx"] = VideoAnalysisReader.OfferedSfx(artifact).Count,
            ["overlayWindows"] = VideoAnalysisReader.OfferedOverlayWindows(artifact).Count,
            ["overlayMedia"] = VideoAnalysisReader.OfferedOverlayMedia(artifact).Count,
            ["generatedClips"] = VideoAnalysisReader.GeneratedClips(artifact).Count
        };

        return new JsonObject
        {
            ["ok"] = true,
            ["sources"] = sources,
            ["has"] = has,
            ["outline"] = new JsonObject { ["sections"] = VideoSpeechOutline.SectionsFor(artifact).Count },
            ["warnings"] = new JsonArray([.. warningCodes.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(c => (JsonNode)c)]),
            ["degraded"] = degraded
        };
    }
}
