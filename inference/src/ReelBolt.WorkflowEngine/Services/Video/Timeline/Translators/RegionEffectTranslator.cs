using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The region-effect family: one <c>ApplyRegionEffect</c> action per effect the compile resolved, keyed by the effect's own kept key. The numbers
/// (feather, opacity, window, the analysis artifact and mask tracks) stay in the compile's kept member; the fold reads them through the anchors, so a
/// lost carry drops the action instead of guessing a mask.
/// </summary>
public static class RegionEffectTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<AnchorRegionEffect>? effects)
    {
        List<TimelineAction> actions = [];
        foreach (AnchorRegionEffect effect in effects ?? [])
        {
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.ApplyRegionEffect, [effect.Key],
                TranslatorSupport.WordsOf(("effect", effect.Effect))));
        }

        return new TranslationResult(actions, []);
    }
}
