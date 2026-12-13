using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>The insert family: a tracked screen insert is a <c>PinScreen</c> naming its region, flat or curved; a plate guard names its own guard id.</summary>
public static class InsertTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<ResolvedScreenInsert>? inserts)
    {
        List<TimelineAction> actions = [];
        IReadOnlyList<ResolvedScreenInsert> resolved = inserts ?? [];
        IReadOnlyList<string> ids = InsertPlateGuardPlanner.KeptIds(resolved);
        for (int i = 0; i < resolved.Count; i++)
        {
            ResolvedScreenInsert insert = resolved[i];
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.PinScreen, [ids[i]],
                TranslatorSupport.WordsOf(("surface", insert.Mesh is null ? "flat" : "curved"))));
        }

        return new TranslationResult(actions, []);
    }
}
