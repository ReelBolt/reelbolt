using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Local;

/// <summary>The size and count limits the hosted timeline routes enforce.</summary>
public static class TimelineLimits
{
    public const int MaxDocumentBytes = 8 * 1024 * 1024;
    public const int MaxOpsBytes = 1024 * 1024;
    public const int MaxRequestBodyBytes = MaxDocumentBytes + MaxOpsBytes + (64 * 1024);
    public const int MaxNameLength = 200;
    public const int MaxOpsPerCall = 200;
    public const int MaxVersionNameLength = 80;
    public const int MaxTimelinesPerProject = 500;
    public const string TimelineLimitCode = "timeline_limit_reached";
    public const string TimelineLimitMessage = "This project already has 500 timelines. Delete one to add another.";

    public const string NameTooLongMessage = "The name can be at most 200 characters long.";
    public const string NameHasControlCharacterMessage = "The name cannot contain control characters such as line breaks, tabs or invisible codes.";

    public static readonly IReadOnlySet<string> OpTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "insert", "overwrite", "lift", "extract", "trim", "blade", "deleteGap", "closeGaps", "move", "setProperty",
        "addMarker", "setMarker", "removeMarker", "append", "replace", "fitToFill", "placeOnTop", "join", "nudge",
        "addTrack", "removeTrack", "moveTrack", "setTrackProperty", "setTimelineSettings", "setInOut", "setKeyframe",
        "removeKeyframe", "moveKeyframe", "retime", "addTransition", "removeTransition", "setColorGroup", "setSequence",
        "setBus",
    };

    public static readonly IReadOnlyList<string> Lanes = [.. Enum.GetNames<TimelineLane>().Select(name => name.ToLowerInvariant())];
}

/// <summary>Blank documents, settings checks and the validation context of the local timeline routes.</summary>
public static class TimelineDocuments
{
    private const int BlankSampleRate = 48000;

    public static EditTimeline Blank(Guid projectId, Guid timelineId, string name, EditTimelineSettings? chosen = null)
    {
        var settings = chosen ?? new EditTimelineSettings(
            Width: 1920,
            Height: 1080,
            Rate: new Rational(30, 1),
            SampleRate: BlankSampleRate,
            PixelAspect: new Rational(1, 1),
            AspectPolicy: AspectPolicy.Fit,
            StartTimecodeFrames: 0);
        return new EditTimeline(
            id: timelineId,
            projectId: projectId,
            name: name,
            settings: settings,
            tracks: [BlankTrack("V1", TrackKind.Video, "Video"), BlankTrack("A1", TrackKind.Audio, "Audio")],
            markers: Array.Empty<Marker>());
    }

    public static string? SettingsProblem(EditTimelineSettings s)
    {
        if (s.Width is < 16 or > 8192 || s.Height is < 16 or > 8192)
        {
            return "the picture size must be between 16 and 8192 pixels.";
        }

        if (s.Rate is null || s.Rate.Num <= 0 || s.Rate.Den <= 0 || (double)s.Rate.Num / s.Rate.Den > 120)
        {
            return "the frame rate must be above 0 and at most 120.";
        }

        if (!Enum.IsDefined(s.AspectPolicy))
        {
            return "the aspect policy must be fit, fill or stretch.";
        }

        if (s.PixelAspect is null || s.PixelAspect.Num <= 0 || s.PixelAspect.Den <= 0)
        {
            return "the pixel shape must be positive.";
        }

        return s.StartTimecodeFrames < 0 ? "the start timecode cannot be negative." : null;
    }

    public static string? NameProblem(string name)
    {
        if (HasForbiddenCharacter(name))
        {
            return TimelineLimits.NameHasControlCharacterMessage;
        }

        return name.Length > TimelineLimits.MaxNameLength ? TimelineLimits.NameTooLongMessage : null;
    }

    public static bool HasForbiddenCharacter(string name) =>
        name.Any(IsForbidden) || name.EnumerateRunes().All(IsInvisible);

    private static bool IsInvisible(System.Text.Rune rune) =>
        System.Text.Rune.IsWhiteSpace(rune)
        || System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.EnclosingMark
        || rune.Value is 0x3164 or 0x2800 or 0x115F or 0x1160 or 0xFFA0 or 0x17B4 or 0x17B5;

    public static string CutAtGrapheme(string text, int maxUnits)
    {
        var end = 0;
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var next = elements.ElementIndex + ((string)elements.Current).Length;
            if (next > maxUnits)
            {
                break;
            }

            end = next;
        }

        return text[..end];
    }

    private static bool IsForbidden(char character) =>
        char.IsControl(character)
        || character is '\u2028' or '\u2029' or '\u061C' or '\u200E' or '\u200F'
        || character is >= '\u202A' and <= '\u202E'
        || character is >= '\u2066' and <= '\u2069';

    public static IReadOnlyList<(string Path, string Message)> Violations(
        TimelineStore timelines, Guid projectId, Guid timelineId, EditTimeline document)
    {
        var violations = new List<(string Path, string Message)>();
        if (document.Id != timelineId)
        {
            violations.Add(("id", $"id must be this timeline's id {timelineId}, found {document.Id}"));
        }

        if (document.ProjectId != projectId)
        {
            violations.Add(("projectId", $"projectId must be this timeline's project {projectId}, found {document.ProjectId}"));
        }

        var segmentation = timelines.Segmentation.Resolve(projectId, TimelineAssetReferences.SegmentationMaskStepResultIds(document));
        violations.AddRange(EditTimelineValidator.Validate(document, ContextFor(timelines, projectId, document, segmentation)).Violations);
        foreach (var unverified in segmentation.Unverified)
        {
            violations.Add(("analysisStepResultId", $"{LocalErrorCodes.SegmentationMaskUnverified}: the mask files of analysis {unverified} do not match the recorded SHA-256 or are missing"));
        }

        foreach (var (refusedId, reason) in segmentation.Refused ?? new Dictionary<Guid, string>())
        {
            violations.Add(("analysisStepResultId", $"{LocalErrorCodes.SegmentationMaskUnverified}: analysis {refusedId} is not registered: {reason}"));
        }

        return violations;
    }

    public static EditTimelineValidationContext ContextFor(TimelineStore timelines, Guid projectId, EditTimeline document) =>
        ContextFor(timelines, projectId, document, timelines.Segmentation.Resolve(projectId, TimelineAssetReferences.SegmentationMaskStepResultIds(document)));

    public static EditTimelineValidationContext ContextFor(TimelineStore timelines, Guid projectId, EditTimeline document, SegmentationResolution segmentation)
    {
        var fileIds = TimelineAssetReferences.MediaSources(document)
            .Concat(TimelineAssetReferences.LutFiles(document))
            .Select(reference => reference?.ProjectFileId)
            .OfType<Guid>()
            .ToList();
        var fps = document.Settings is { Rate: { Den: > 0 } rate } ? (double)rate.Num / rate.Den : 0;
        var durations = new Dictionary<AssetRef, long>();
        if (fps > 0)
        {
            var seconds = timelines.SourceSeconds(projectId, fileIds);
            foreach (var reference in TimelineAssetReferences.MediaSources(document).OfType<AssetRef>().Distinct())
            {
                if (reference.ProjectFileId is { } fileId && seconds.TryGetValue(fileId, out var known))
                {
                    durations[reference] = (long)Math.Ceiling(known * fps);
                }
            }
        }

        return new EditTimelineValidationContext(
            ExpectedProjectId: projectId,
            AssetDurationFrames: durations,
            ProjectFileOwners: timelines.FileOwners(fileIds),
            StepResultOwners: new Dictionary<Guid, Guid>(),
            FramesPerSecond: fps > 0 ? fps : null,
            SegmentationTrackIds: segmentation.TrackIds,
            SegmentationTrackFacts: segmentation.Facts);
    }

    private static Track BlankTrack(string label, TrackKind kind, string name) =>
        new(
            Id: EditTimelineSeeder.TrackId(label),
            Kind: kind,
            Name: name,
            Color: null,
            Height: 100,
            Locked: false,
            Enabled: true,
            Mute: false,
            Solo: false,
            BusId: null,
            Items: Array.Empty<Item>());
}
