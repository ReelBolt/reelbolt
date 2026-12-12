using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// S14 post-pass over the cut: the render plan's seam transitions become <c>SetSeam</c> actions. The seams are the plans the render plan
/// resolved from its measured facts through its own tables (every <c>TransitionPolicy</c>: Auto, Expressive, Editor), matched to the
/// decision's kept spans by origin id; the xfade name snaps to the closest word of the document's catalogue and the duration to a
/// length word (approximate). A hard cut needs no action. A dip cut (no picture overlap) and an audio-only ramp leave the picture a cut and
/// move only the sound, which the document cannot hold without a picture transition, so they drop with
/// <see cref="TimelineDropReason.PartMissing"/>, as do seams whose plan cannot be matched. The program fades (picture and sound) and music
/// gain have no field in the document yet (schema batch 2): the same closed reason.
/// </summary>
public static class TransitionParityTranslator
{
    /// <param name="seams">
    /// The seam plans the render plan resolved (from its measured facts and its own word tables). <c>SeamIndex</c> k joins the resolved
    /// spans k and k+1.
    /// </param>
    /// <param name="spanOrigins">
    /// For each resolved span, the offered ids of the decision's kept spans it came from (<c>OriginKeepFromIds</c>): coalescing,
    /// the minimum length and the segment cap make the resolved spans differ from the decision's, so a plan is matched to a kept span
    /// by origin id, never by count. Without them only the Editor words on the kept spans can be carried.
    /// </param>
    public static TranslationResult Translate(
        TranslatorAuthor author, VideoEditDecisionOutput? decision, RunTimelineStepConfig config,
        IReadOnlyList<SeamPlan>? seams = null, IReadOnlyList<IReadOnlyList<string>?>? spanOrigins = null)
    {
        List<TimelineAction> actions = [];
        List<TimelineActionDrop> dropped = [];
        int ordinal = 0;

        if (config.TransitionPolicy != VideoTransitionPolicy.Off)
        {
            VideoEditKeepSpan[] spans = [.. (decision?.Keep ?? []).Where(s => !string.IsNullOrWhiteSpace(s.FromId) && !string.IsNullOrWhiteSpace(s.ToId))];
            if (config.ShadowOnly)
            {
                foreach (SeamPlan plan in seams ?? [])
                {
                    if (plan.Treatment == SeamTreatment.HardCut) continue;
                    if (spanOrigins is null || plan.SeamIndex + 1 >= spanOrigins.Count)
                        dropped.Add(new TimelineActionDrop(TimelineItemKeys.Key(author.Step, TimelineActionKind.SetSeam, [$"seam{plan.SeamIndex}"], ordinal++), TimelineDropReason.TransitionUnplaceable));
                }
            }
            else if (seams is not null && spanOrigins is not null)
            {
                foreach (SeamPlan plan in seams)
                {
                    // A hard cut is a cut: nothing to carry. A blend with no overlap (a dip cut) and an audio-only ramp leave the picture a cut
                    // and move only the sound, which the document cannot hold without a picture transition: they drop, never vanish.
                    if (plan.Treatment == SeamTreatment.HardCut) continue;
                    string? anchor = plan.SeamIndex + 1 < spanOrigins.Count
                        ? spanOrigins[plan.SeamIndex + 1]?.FirstOrDefault(id => spans.Any(sp => sp.FromId == id))
                        : null;
                    string? type = plan.Treatment == SeamTreatment.AudioOnly || plan.OverlapSec <= 0 ? null : XfadeWord(plan.XfadeTransition);
                    if (anchor is null || type is null)
                    {
                        dropped.Add(TranslatorSupport.NoParity(author, TimelineActionKind.SetSeam, [anchor ?? $"seam{plan.SeamIndex}"], ordinal++));
                        continue;
                    }

                    actions.Add(TranslatorSupport.Make(
                        author, TimelineActionKind.SetSeam, [anchor],
                        TranslatorSupport.WordsOf(("transition", type), ("length", SeamWords.LengthWord(Math.Max(plan.DurationSec, plan.OverlapSec) * 1000)))));
                }
            }
            else if (config.TransitionPolicy == VideoTransitionPolicy.Editor)
            {
                for (int i = 1; i < spans.Length; i++)
                {
                    string? type = TransitionWord(spans[i].Transition);
                    if (type is null)
                    {
                        dropped.Add(TranslatorSupport.NoParity(author, TimelineActionKind.SetSeam, [spans[i].FromId], ordinal++));
                        continue;
                    }

                    actions.Add(TranslatorSupport.Make(
                        author, TimelineActionKind.SetSeam, [spans[i].FromId],
                        TranslatorSupport.WordsOf(("transition", type), ("length", LengthWord(spans[i].TransitionSpeed))),
                        reason: spans[i].Reason));
                }
            }
            else if (spans.Length > 1)
            {
                // Auto/Expressive seams come from measured facts the translator was not given: nothing is guessed.
                for (int i = 1; i < spans.Length; i++)
                    dropped.Add(TranslatorSupport.NoParity(author, TimelineActionKind.SetSeam, [spans[i].FromId], ordinal++));
            }
        }

        if (config.ProgramFadeInMs > 0 || config.ProgramFadeOutMs > 0 || config.ProgramAudioFadeInMs > 0 || config.ProgramAudioFadeOutMs > 0)
        {
            // A timeline-edition compile keeps the fades it resolved, and the fold lays them on the program; any other compile has no kept plan.
            if (config.ShadowOnly)
                actions.Add(TranslatorSupport.Make(author, TimelineActionKind.SetProgramFades, []));
            else
                dropped.Add(TranslatorSupport.NoParity(author, TimelineActionKind.SetSeam, ["program-fade"], ordinal));
        }

        return new TranslationResult(actions, dropped);
    }

    /// <summary>The xfade name the render plan chose, as the closest word of the document's transition catalogue (null when it has none).</summary>
    public static string? XfadeWord(string? xfade)
    {
        string name = (xfade ?? "").Trim().ToLowerInvariant();
        if (EditTimelineValidator.TransitionTypes.Contains(name)) return name;
        return name switch
        {
            "hblur" or "vblur" or "zoomin" => "slideleft",
            "" => null,
            _ => "dissolve"
        };
    }

    /// <summary>The xfade word for an editor preset word; null for an empty or unknown preset (that seam stays a cut).</summary>
    public static string? TransitionWord(string? preset) => (preset ?? "").Trim().ToLowerInvariant() switch
    {
        "crossfade" or "dissolve" or "softcut" or "soft" => "dissolve",
        "dip" or "dipcut" or "diptoblack" or "fadeblack" => "fadeblack",
        "whip" or "whipblur" => "slideleft",
        _ => null
    };

    private static string LengthWord(string? speed) => (speed ?? "").Trim().ToLowerInvariant() switch
    {
        "fast" or "quick" or "short" => "short",
        "slow" or "long" => "long",
        _ => "medium"
    };
}
