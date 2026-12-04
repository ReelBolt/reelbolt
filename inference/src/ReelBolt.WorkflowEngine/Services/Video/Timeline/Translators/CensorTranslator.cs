using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The censor family (display only: what the editor shows; the film's privacy is enforced at render time from the compile's stored windows): one <c>WithholdPicture</c> per censor window the compile resolved (each output stretch a censored object's
/// held window survives into). The action names the window by an anchor id; the window's seconds come from the compile's own
/// resolved regions through the anchors, never from the action. The compile obscures only the tracked region; the timeline
/// withholds the whole picture of the window, which is the editor's own representation (<c>EditTimelineSeeder</c>) and the safe side.
/// </summary>
public static class CensorTranslator
{
    /// <summary>The anchor id of a censor window: its region id and the window's ordinal among that region's windows.</summary>
    public static string WindowId(string regionId, int ordinal) => $"censor:{regionId}:{ordinal}";

    /// <summary>Every window with its anchor id, in the compile's order, each widened outward to whole frames (the stored <c>censorWindows</c> rule).</summary>
    public static IReadOnlyList<(string Id, CensorWindow Window)> Windows(IReadOnlyList<ResolvedCensorRegion>? regions)
    {
        Dictionary<string, int> ordinals = new(StringComparer.Ordinal);
        List<(string, CensorWindow)> windows = [];
        foreach (ResolvedCensorRegion r in regions ?? [])
        {
            int n = ordinals.GetValueOrDefault(r.RegionId);
            ordinals[r.RegionId] = n + 1;
            windows.Add((WindowId(r.RegionId, n), RunTimelineCensorGuard.Widen(r.SourceIndex, r.OutputStartSec, r.OutputEndSec, r.FpsNum, r.FpsDen)));
        }

        return windows;
    }

    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<ResolvedCensorRegion>? regions) =>
        new([.. Windows(regions).Select(w => TranslatorSupport.Make(author, TimelineActionKind.WithholdPicture, [w.Id], null, null, "a censored stretch"))], []);
}
