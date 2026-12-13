namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// A named slice of the run timeline (docs/design/shared-project-engine.md "Lanes and the dependency graph").
/// Closed enum, persisted by NAME and append-only: never reorder, rename or remove a member.
/// </summary>
public enum TimelineLane
{
    Cut,
    Sound,
    Music,
    Voice,
    Captions,
    Graphics,
    Motion,
    Grade,
    Effects,
    Notes,
    Script,
    Direction,
    Plates,
    Composition
}

public static class TimelineLanes
{
    /// <summary>
    /// Anything that changes program time is a <c>cut</c>-class write (ramps, target length, beat snapping), so a
    /// <c>Parallel</c> may never hold one.
    /// </summary>
    public static bool IsCutClass(TimelineLane lane) => lane == TimelineLane.Cut;

    /// <summary>
    /// Lanes whose items are anchored to clips, so every one of them reads <c>cut</c> implicitly. The notes, the
    /// promo's script, direction, plates and composition lanes are not.
    /// </summary>
    public static bool IsClipAnchored(TimelineLane lane) => lane is TimelineLane.Sound or TimelineLane.Music
        or TimelineLane.Voice or TimelineLane.Captions or TimelineLane.Graphics or TimelineLane.Motion
        or TimelineLane.Grade or TimelineLane.Effects;
}
