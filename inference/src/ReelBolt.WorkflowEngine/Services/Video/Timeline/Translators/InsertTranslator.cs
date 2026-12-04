using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>The insert family: a tracked screen insert is a <c>PinScreen</c> naming its region, flat or curved.</summary>
public static class InsertTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<ResolvedScreenInsert>? inserts)
    {
        List<TimelineAction> actions = [];
        foreach (ResolvedScreenInsert insert in inserts ?? [])
        {
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.PinScreen, [insert.RegionId],
                TranslatorSupport.WordsOf(("surface", insert.Mesh is null ? "flat" : "curved"))));
        }

        return new TranslationResult(actions, []);
    }
}
