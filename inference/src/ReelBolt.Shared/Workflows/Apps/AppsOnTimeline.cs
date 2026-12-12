using Microsoft.Extensions.Configuration;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>
/// The apps-on-timeline switch (design <c>docs/design/apps-on-timeline.md</c>): one setting, <c>AppsOnTimeline:Enabled</c>
/// (env <c>APPS_ON_TIMELINE_ENABLED</c>, default false), read by the Inference API and the workflow engine. Off, every route
/// refuses a <see cref="VideoSourceKind.TimelineRange"/> source with <see cref="SourceDisabledCode"/> and a run is exactly what it was.
/// </summary>
public static class AppsOnTimeline
{
    /// <summary>The configuration key of the switch.</summary>
    public const string EnabledKey = "AppsOnTimeline:Enabled";

    /// <summary>The run-start refusal while the switch is off.</summary>
    public const string SourceDisabledCode = "TIMELINE_SOURCE_DISABLED";

    /// <summary>The refusal while the switch is on but the timeline source is not built yet.</summary>
    public const string SourceNotAvailableCode = "TIMELINE_SOURCE_NOT_AVAILABLE";

    /// <summary>The engine's refusal of a timeline range that was not pinned to a revision at run start.</summary>
    public const string SourceUnpinnedCode = "TIMELINE_SOURCE_UNPINNED";

    /// <summary>The refusal of a step that sinks onto a timeline before the sink exists.</summary>
    public const string SinkNotAvailableCode = "TIMELINE_SINK_NOT_AVAILABLE";

    /// <summary>The message that goes with <see cref="SinkNotAvailableCode"/>.</summary>
    public const string SinkNotAvailableMessage = "A step that writes onto a timeline is not available yet.";

    /// <summary>The refusal of a timeline that is missing, deleted or belongs to another project.</summary>
    public const string TimelineNotFoundCode = "TIMELINE_NOT_FOUND";

    /// <summary>The refusal of a run whose pinned revision is no longer the timeline's current one.</summary>
    public const string TimelineChangedCode = "TIMELINE_CHANGED";

    /// <summary>The refusal of a range that is empty, backwards or past the end of the timeline.</summary>
    public const string RangeInvalidCode = "TIMELINE_RANGE_INVALID";

    /// <summary>The refusal of a step config that names a timeline source but cannot be read unambiguously.</summary>
    public const string SourceUnreadableCode = "TIMELINE_SOURCE_UNREADABLE";

    /// <summary>The refusal of a staged operation that lies outside the selected range.</summary>
    public const string ChangeOutsideRangeCode = "CHANGE_OUTSIDE_RANGE";

    /// <summary>Whether the switch is on; unset or unreadable is off.</summary>
    public static bool IsEnabled(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return bool.TryParse(configuration[EnabledKey], out bool on) && on;
    }

    /// <summary>The run-start refusal code for a timeline source: disabled while off, not available until the source is built.</summary>
    public static string SourceRefusalCode(bool enabled) => enabled ? SourceNotAvailableCode : SourceDisabledCode;
}
