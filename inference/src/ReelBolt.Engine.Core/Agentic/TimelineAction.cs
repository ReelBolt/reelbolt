namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The closed set of action kinds: one per write tool of the design's table plus the two solvers that rewrite
/// <c>cut</c>. Persisted by NAME and append-only.
/// </summary>
public enum TimelineActionKind
{
    KeepSpans,
    RemoveSpan,
    PlaceMusic,
    PlaceSound,
    AddTitle,
    AddGraphicAsset,
    PinScreen,
    SetLook,
    AddMove,
    FollowSubject,
    AddRamp,
    AddFlash,
    ApplyRegionEffect,
    PlaceGeneratedClip,
    PlaceOverlay,
    PlaceVoiceLine,
    ReviseItem,
    RemoveItem,
    AddNote,
    FitToLength,
    SnapCutsToBeat,
    WriteScene,
    ReorderScenes,
    RemoveScene,
    DirectScene,

    /// <summary>the program loudness target by word (social, streaming, broadcast).</summary>
    SetProgramLoudness,

    /// <summary>how voice-over sits over the dialogue: mode, duck depth and duck ramp words.</summary>
    SetVoiceoverMix,

    /// <summary>a seam between two cut clips gets a transition word and a length word.</summary>
    SetSeam,

    PlaceFilm,
    PlaceSceneVoice,

    /// <summary>Withholds the original picture inside a censor window (ids: the window's anchor id). Appended; privacy-bearing: a window it cannot place stops a timeline render.</summary>
    WithholdPicture,

    /// <summary>The start and end fades of the whole program (picture and sound); the lengths and the colour come from the compile's kept plan.</summary>
    SetProgramFades,

    /// <summary>The channel layout of the delivered sound (mono, stereo or 5.1); the word comes from the compile's kept plan.</summary>
    SetProgramAudioLayout,

    /// <summary>One reframe the compile resolved (its keyframes are read from the anchors by the id), laid as transform keys on the cut clip under it.</summary>
    ApplyReframe,

    /// <summary>A SilenceTrim Mute compile silences the cut's own sound over the compile's mute spans (read from the anchors).</summary>
    SetDialogueMutes
}

/// <summary>
/// One accepted write-tool call. Ids, enum words and sanitized text only (the strings-only invariant of
/// <c>EditProposalAction</c>): there is no numeric time, frame, pixel or dB property, and a test fails the build if
/// one is added. First-party compile functions alone turn ids into frames and words into numbers.
/// </summary>
/// <param name="Kind">What the call was.</param>
/// <param name="Lane">The lane it writes; a write outside the step's declared writes is refused at the tool.</param>
/// <param name="Ids">Offered ids: anchors (<c>e12</c>, <c>p3</c>), track or asset ids, or the alias of an item a revise or remove names.</param>
/// <param name="Words">Enum words by parameter name (<c>intensity</c> to <c>low</c>); never a number.</param>
/// <param name="Text">Sanitized free text (a title, a note), length-capped at the tool; empty when the kind has none.</param>
/// <param name="Reason">Why, shown beside the change.</param>
/// <param name="AuthorAgent">The agent (display name) that made the call.</param>
/// <param name="AuthorStep">The workflow step id that made the call.</param>
public sealed record TimelineAction(
    TimelineActionKind Kind,
    TimelineLane Lane,
    IReadOnlyList<string> Ids,
    IReadOnlyDictionary<string, string> Words,
    string Text,
    string Reason,
    string AuthorAgent,
    Guid AuthorStep)
{
    public const int MaxTextLength = 500;
    public const int MaxReasonLength = 300;
}

/// <summary>The lane a kind writes by default; revise and remove take the lane of the item they name.</summary>
public static class TimelineActionKinds
{
    public static TimelineLane? DefaultLane(TimelineActionKind kind) => kind switch
    {
        TimelineActionKind.KeepSpans or TimelineActionKind.RemoveSpan or TimelineActionKind.AddRamp
            or TimelineActionKind.PlaceGeneratedClip or TimelineActionKind.FitToLength
            or TimelineActionKind.SnapCutsToBeat or TimelineActionKind.SetSeam => TimelineLane.Cut,
        TimelineActionKind.PlaceMusic => TimelineLane.Music,
        TimelineActionKind.PlaceSound or TimelineActionKind.SetProgramLoudness or TimelineActionKind.SetVoiceoverMix or TimelineActionKind.SetProgramFades or TimelineActionKind.SetProgramAudioLayout or TimelineActionKind.SetDialogueMutes => TimelineLane.Sound,
        TimelineActionKind.AddTitle => TimelineLane.Captions,
        TimelineActionKind.AddGraphicAsset or TimelineActionKind.PinScreen or TimelineActionKind.PlaceOverlay => TimelineLane.Graphics,
        TimelineActionKind.SetLook => TimelineLane.Grade,
        TimelineActionKind.AddMove or TimelineActionKind.FollowSubject or TimelineActionKind.AddFlash
            or TimelineActionKind.ApplyReframe => TimelineLane.Motion,
        TimelineActionKind.ApplyRegionEffect or TimelineActionKind.WithholdPicture => TimelineLane.Effects,
        TimelineActionKind.PlaceVoiceLine => TimelineLane.Voice,
        TimelineActionKind.AddNote => TimelineLane.Notes,
        TimelineActionKind.WriteScene or TimelineActionKind.ReorderScenes or TimelineActionKind.RemoveScene => TimelineLane.Script,
        TimelineActionKind.DirectScene => TimelineLane.Direction,
        TimelineActionKind.PlaceFilm => TimelineLane.Composition,
        TimelineActionKind.PlaceSceneVoice => TimelineLane.Voice,
        _ => null
    };
}
