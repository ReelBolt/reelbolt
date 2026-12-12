using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>One translator family of the shadow: its name (for logs and refusals) and how it reads the compile's inputs.</summary>
public sealed record ShadowFamily(string Name, Func<TranslatorAuthor, ShadowTimelineInputs, TranslationResult> Translate);

/// <summary>
/// The shadow's translator registration, in batch order (the order the fold replays them). A slice that adds a family adds
/// one line here; the writer does not change.
/// </summary>
public static class ShadowTimelineFamilies
{
    public static readonly IReadOnlyList<ShadowFamily> All =
    [
        new("cut", (a, i) => WithoutRamps(CutTranslator.Translate(a, i.Decision, i.Config.SpeedRamps, i.ResolvedSpans))),
        new("generated", (a, i) => GeneratedTranslator.Translate(a, i.ResolvedSpans, i.Anchors)),
        new("grade", (a, i) => GradeTranslator.Translate(a, i.ColorGrade)),
        new("motion", (a, i) => MotionTranslator.Translate(a, i.Config.EventMoves, i.Config.FlashCues, i.Reframes)),
        new("audio", (a, i) => AudioTranslator.Translate(a, i.Music, i.Sfx, i.Voice)),
        new("captions", (a, i) => CaptionsTranslator.Translate(a, i.Captions, i.Config.CaptionStyle)),
        new("graphics", (a, i) => GraphicsTranslator.Translate(a, i.Overlays)),
        new("inserts", (a, i) => InsertTranslator.Translate(a, i.Inserts)),
        new("regionEffects", (a, i) => RegionEffectTranslator.Translate(a, i.RegionEffects)),
        new("mediaOverlays", (a, i) => MediaOverlayTranslator.Translate(a, i.MediaOverlays)),
        new("seams", (a, i) => TransitionParityTranslator.Translate(a, i.Decision, i.Config, i.Seams, i.SpanOrigins)),
        new("mix", (a, i) => AudioParityTranslator.Translate(a, i.Config, i.Music, i.Anchors)),
        // Ramps retime the FINISHED program (the render plan ramps last), so they fold after every other family: music, sound, moves,
        // flashes, captions and overlays placed on an event inside a window are retimed with it (RampRipple maps every item).
        new("ramps", (a, i) => OnlyRamps(CutTranslator.Translate(a, i.Decision, i.Config.SpeedRamps))),
        // LAST: it withholds the original picture of the censor windows from everything the families before it placed.
        new("censor", (a, i) => CensorTranslator.Translate(a, i.Censors))
    ];

    private static TranslationResult WithoutRamps(TranslationResult r) =>
        new([.. r.Actions.Where(x => x.Kind != TimelineActionKind.AddRamp)], r.Dropped);

    private static TranslationResult OnlyRamps(TranslationResult r) =>
        new([.. r.Actions.Where(x => x.Kind == TimelineActionKind.AddRamp)], []);

    /// <summary>Every family but the named ones, in the same order: a run whose resolve step owns families leaves them out of the compile's list.</summary>
    public static IReadOnlyList<ShadowFamily> Except(params string[] names) =>
        [.. All.Where(f => !names.Contains(f.Name, StringComparer.Ordinal))];

    /// <summary>The families the run-timeline resolver writes: the cut and the generated clips placed after it.</summary>
    public static IReadOnlyList<ShadowFamily> ResolvedPrefix =>
        [.. All.Where(f => f.Name is "cut" or "generated")];
}
