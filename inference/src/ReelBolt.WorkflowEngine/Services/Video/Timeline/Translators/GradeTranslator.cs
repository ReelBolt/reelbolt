using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>The grade family: the colour grade plan's look, strength and tones become one <c>SetLook</c> over the whole film.</summary>
public static class GradeTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, ColorGradePlanOutput? plan)
    {
        if (plan is null || string.IsNullOrWhiteSpace(plan.Look)) return TranslationResult.Empty;

        TimelineAction action = TranslatorSupport.Make(
            author, TimelineActionKind.SetLook, [],
            TranslatorSupport.WordsOf(
                ("look", plan.Look), ("strength", plan.Strength),
                ("shadows", plan.ShadowTone), ("highlights", plan.HighlightTone)),
            reason: plan.Reason);
        return new TranslationResult([action], []);
    }

    /// <summary>
    /// The inverse: the plan a <c>SetLook</c> action stands for, words capitalised as the compile expects them. Null when the action is
    /// not a <c>SetLook</c> or carries no look. The same words go in and come out, so a look written by the tool and a plan translated
    /// by <see cref="Translate"/> are the same decision.
    /// </summary>
    public static ColorGradePlanOutput? ToPlan(TimelineAction action)
    {
        if (action.Kind != TimelineActionKind.SetLook || !action.Words.TryGetValue("look", out string? look) || look.Length == 0)
            return null;
        return new ColorGradePlanOutput
        {
            Look = Capitalise(look),
            Strength = Capitalise(Word(action, "strength")),
            ShadowTone = Capitalise(Word(action, "shadows")),
            HighlightTone = Capitalise(Word(action, "highlights")),
            Reason = action.Reason,
            PlanRationale = "Written directly onto the run timeline."
        };
    }

    private static string Word(TimelineAction action, string key) => action.Words.TryGetValue(key, out string? value) ? value : "";

    private static string Capitalise(string word) => word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..];
}
