using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Styles;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>
/// What a run's own choices (its editing style and its brief) add to a compile step's config before the compile reads it, as far as
/// the settings the run timeline does not carry yet are concerned. <see cref="ForcesReencode"/> is true when the run's output format or
/// resolution turns a stream copy into a re-encode.
/// </summary>
public sealed record RunSettingContext(StyleConfig? Style, StoredRunBrief? Brief, bool ForcesReencode = false, RunOutputFormat? Format = null)
{
    /// <summary>
    /// Where a run-chosen setting comes from, so a refusal can say which choice to change.
    /// </summary>
    public enum Source
    {
        /// <summary>The editing style the run chose.</summary>
        Style,

        /// <summary>A field of the run's brief.</summary>
        Brief,

        /// <summary>The output format the run chose.</summary>
        Format
    }

    /// <summary>
    /// The step orders the run can reach with its chosen app input values, when they are known; null judges every step. A compile on a branch
    /// the run's inputs rule out is not judged for the settings the run timeline does not carry yet.
    /// </summary>
    public IReadOnlySet<int>? ReachableStepOrders { get; init; }

    /// <summary>
    /// The writer of the run's overrides, when the host has the compile's own (the engine does); null uses the built-in reading below,
    /// which the API side uses because it cannot reach the engine's writers.
    /// </summary>
    public Func<VideoCompileStepConfig, IReadOnlyList<(string Member, Source From)>>? OverrideWriter { get; init; }

    /// <summary>
    /// The inventory's open members that this run's style and brief set on <paramref name="config"/> (the pace turns the dynamic edit and
    /// its transitions on, a smooth-transitions style turns transitions on, the brief's insert file and card sound fill their settings),
    /// under the same conditions the compile applies them. Not yet set by the config itself.
    /// </summary>
    public IReadOnlyList<string> OpenMembersSetBy(VideoCompileStepConfig config) => [.. OpenSettingsSetBy(config).Select(x => x.Member).Distinct(StringComparer.Ordinal)];

    /// <summary>The same members with the choice each comes from.</summary>
    public IReadOnlyList<(string Member, Source From)> OpenSettingsSetBy(VideoCompileStepConfig config)
    {
        if (OverrideWriter is not null)
            return OverrideWriter(config);

        List<(string Member, Source From)> set = [];
        bool reencode = config.Mode == VideoCompileMode.Reencode || (config.Mode == VideoCompileMode.StreamCopy && ForcesReencode);

        StyleDynamics? briefPace = Brief?.Pace?.Trim().ToLowerInvariant() switch
        {
            RunBrief.PaceCalm => StyleDynamics.Calm,
            RunBrief.PaceMedium => StyleDynamics.Medium,
            RunBrief.PaceFast => StyleDynamics.Fast,
            _ => (StyleDynamics?)null
        };
        StyleDynamics? pace = briefPace ?? Style?.Dynamics;
        Source paceFrom = briefPace is not null ? Source.Brief : Source.Style;
        if (pace is not null && config.Dynamics is null && reencode)
        {
            set.Add((nameof(VideoCompileStepConfig.Dynamics), paceFrom));
            if (config.TransitionPolicy == VideoTransitionPolicy.Off)
                set.Add((nameof(VideoCompileStepConfig.TransitionPolicy), paceFrom));
        }

        if (Style?.Editing == StyleEditing.SmoothTransitions && config.TransitionPolicy == VideoTransitionPolicy.Off && reencode)
            set.Add((nameof(VideoCompileStepConfig.TransitionPolicy), Source.Style));

        if (Brief is not null
            && config.InsertContentProjectFileId is null && config.InsertContentRef is null && config.InsertContents is not { Count: > 0 }
            && Brief.SourceFiles?.Any(f => f.Role == RunBriefFileRole.InsertContent && f.FileIds is { Count: > 0 }) == true)
        {
            set.Add((nameof(VideoCompileStepConfig.InsertContentProjectFileId), Source.Brief));
        }

        MediaOverlayCardAudio? card = Brief?.OverlayCardAudio?.Trim().ToLowerInvariant() switch
        {
            RunBrief.OverlayCardAudioKeep => MediaOverlayCardAudio.Keep,
            RunBrief.OverlayCardAudioMute => MediaOverlayCardAudio.Mute,
            _ => null
        };
        if (card is not null && config.MediaOverlayCardAudioDefault != card)
            set.Add((nameof(VideoCompileStepConfig.MediaOverlayCardAudioDefault), Source.Brief));

        VideoOutputFormat? chosen = Format switch
        {
            RunOutputFormat.Vertical => VideoOutputFormat.Vertical,
            RunOutputFormat.Square => VideoOutputFormat.Square,
            RunOutputFormat.Landscape => VideoOutputFormat.Landscape,
            RunOutputFormat.Portrait => VideoOutputFormat.Portrait,
            _ => null
        };
        if (chosen is { } fixedFormat)
        {
            if (config.OutputFormat != fixedFormat)
                set.Add((nameof(VideoCompileStepConfig.OutputFormat), Source.Format));
            if (fixedFormat is VideoOutputFormat.Vertical or VideoOutputFormat.Square or VideoOutputFormat.Portrait && config.OutputFit == VideoOutputFit.Crop)
                set.Add((nameof(VideoCompileStepConfig.OutputFit), Source.Format));
        }

        HashSet<string> open = [.. VideoCompileParityInventory.OpenOnly(set.Select(x => x.Member))];
        return [.. set.Where(x => open.Contains(x.Member))];
    }
}
