namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>Config keys named once: a TimelineRender step with this key set renders the run timeline, so the run's film is the timeline's.</summary>
public static class RunTimelineConfigKeys
{
    /// <summary>The <c>TimelineRenderConfigJson</c> key the timeline editions set (<c>"useRunTimeline": true</c>).</summary>
    public const string UseRunTimeline = "useRunTimeline";
}
