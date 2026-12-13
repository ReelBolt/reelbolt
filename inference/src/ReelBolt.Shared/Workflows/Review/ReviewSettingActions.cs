using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Shared.Workflows.Review;

/// <summary>Where a <see cref="ReviewAdjustableSetting"/> lands on a timeline edition: one compiled action, or a render setting.</summary>
/// <param name="Action">The write action the setting maps to, or null when it is a render setting.</param>
/// <param name="RenderSetting">The <c>TimelineRenderStepConfig</c> member, or null when it maps to an action.</param>
public sealed record ReviewSettingTarget(TimelineActionKind? Action, string? RenderSetting)
{
    /// <summary>The lane the action writes (null for a render setting).</summary>
    public TimelineLane? Lane => Action is { } kind ? TimelineActionKinds.DefaultLane(kind) : null;
}

/// <summary>
/// <see cref="ReviewAdjustableSettings"/> stays the closed allowlist; on a timeline edition each entry maps to one compiled action or a
/// render setting instead of a compile property (docs/design/shared-project-engine.md, "Review loops"). A drift test fails the build
/// when an entry has no mapping or a mapping names no entry.
/// </summary>
public static class ReviewSettingActions
{
    private static readonly IReadOnlyDictionary<string, ReviewSettingTarget> Map = new Dictionary<string, ReviewSettingTarget>(StringComparer.Ordinal)
    {
        [Key(StepType.ResolveRunTimeline, "overlayFontSizePct")] = new(TimelineActionKind.AddTitle, null),
        [Key(StepType.ResolveRunTimeline, "minOverlayCapHeightPct")] = new(TimelineActionKind.AddTitle, null),
        [Key(StepType.ResolveRunTimeline, "overlayBoxHeightPct")] = new(TimelineActionKind.AddTitle, null),
        [Key(StepType.ResolveRunTimeline, "maxSfxCueSeconds")] = new(TimelineActionKind.PlaceSound, null),
        [Key(StepType.ResolveRunTimeline, "targetDurationSec")] = new(TimelineActionKind.FitToLength, null),
        [Key(StepType.ResolveRunTimeline, "minSegmentMs")] = new(TimelineActionKind.KeepSpans, null),
        [Key(StepType.ResolveRunTimeline, "outputFit")] = new(null, "preset"),
        [Key(StepType.ResolveRunTimeline, "subjectSafeArea")] = new(TimelineActionKind.FollowSubject, null),
        [Key(StepType.ResolveRunTimeline, "captionFontSizePct")] = new(TimelineActionKind.AddTitle, null),
        [Key(StepType.ResolveRunTimeline, "musicGainDb")] = new(TimelineActionKind.PlaceMusic, null),
        [Key(StepType.ResolveRunTimeline, "transitionPolicy")] = new(TimelineActionKind.KeepSpans, null),
        // The analysis is read by the editors before anything is written: no action and no render setting, so nothing to map on the timeline.
        [Key(StepType.VideoAnalyze, "maxOutputChars")] = new(null, null),
        [Key(StepType.VideoAnalyze, "maxSubShotsPerShot")] = new(null, null),
    };

    /// <summary>The mapping of <paramref name="setting"/>, or null when it has none.</summary>
    public static ReviewSettingTarget? For(ReviewAdjustableSetting setting) =>
        Map.TryGetValue(Key(setting.StepType, setting.Name), out ReviewSettingTarget? target) ? target : null;

    /// <summary>Every mapped key as <c>StepType.name</c>, for the drift test.</summary>
    public static IReadOnlyCollection<string> MappedKeys => [.. Map.Keys];

    /// <summary>The map key of a setting.</summary>
    public static string Key(StepType type, string name) => $"{type}.{name}";
}
