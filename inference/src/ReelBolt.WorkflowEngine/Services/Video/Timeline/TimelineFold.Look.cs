using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>The grade family: a named look becomes <c>settings.program.grade</c>, the colour-grade plan's own four words.</summary>
public sealed partial class TimelineFold
{
    /// <summary>SetLook: the program grade words on the settings.</summary>
    private Step CompileSetLook(EditTimeline document, TimelineAction action, string key)
    {
        if (!Known(
                action,
                ("look", ["none", "warm", "cool", "filmic", "vibrant", "muted", "mono"]), ("strength", StrengthWords),
                ("shadows", ["neutral", "lifted", "deepened"]), ("highlights", ["neutral", "softened", "brightened"])))
            return Step.Fail(TimelineDropReason.ValidatorRefused);

        string look = Word(action, "look");
        if (string.IsNullOrWhiteSpace(look) || string.Equals(look, "none", StringComparison.OrdinalIgnoreCase))
            return Step.Ok(document);

        long end = ProgramEnd(document);
        if (end <= 0) return Step.Fail(TimelineDropReason.AnchorCutAway);

        // The look is program-level intent: the render maps the four words through the compile's own grade table
        // (ColorGradeFilterBuilder), so the document carries words, not a second numbers table.
        ProgramIntent? current = document.Settings.Program;
        ProgramIntent program = new(
            current?.Loudness, current?.Transition, current?.VoiceOverMode, current?.DuckDepth, current?.DuckRamp,
            current?.TransitionFrames, current?.SeamAudio,
            new ProgramGrade(look, Word(action, "strength", "normal"), Word(action, "shadows", "neutral"), Word(action, "highlights", "neutral")));
        EditTimelineSettings settings = new(
            document.Settings.Width, document.Settings.Height, document.Settings.Rate, document.Settings.SampleRate,
            document.Settings.PixelAspect, document.Settings.AspectPolicy, document.Settings.StartTimecodeFrames, program);
        return Step.Ok(document with { Settings = settings });
    }
}
