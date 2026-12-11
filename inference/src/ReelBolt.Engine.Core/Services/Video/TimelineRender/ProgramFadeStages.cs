using ReelBolt.Shared.Editing;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The program's start and end fades as filter stages: the compile's own strings (<see cref="ProgramEnvelopeFilterBuilder"/>) for the lengths the
/// document keeps, so the timeline fades exactly as the compile does. Null or empty fades give no stage.
/// </summary>
public static class ProgramFadeStages
{
    private static ProgramFadeResolved Resolved(ProgramFades fades) =>
        new(fades.VideoInMs / 1000.0, fades.VideoOutMs / 1000.0, fades.AudioInMs / 1000.0, fades.AudioOutMs / 1000.0, fades.Color);

    /// <summary>The picture fades (no leading comma), or an empty string.</summary>
    public static string Video(ProgramFades? fades, double programSec) =>
        fades is null ? string.Empty : ProgramEnvelopeFilterBuilder.BuildVideoFadeSuffix(Resolved(fades), programSec).TrimStart(',');

    /// <summary>The sound fades (no leading comma), or an empty string.</summary>
    public static string Audio(ProgramFades? fades, double programSec) =>
        fades is null ? string.Empty : ProgramEnvelopeFilterBuilder.BuildAudioFadeSuffix(Resolved(fades), programSec).TrimStart(',');
}
