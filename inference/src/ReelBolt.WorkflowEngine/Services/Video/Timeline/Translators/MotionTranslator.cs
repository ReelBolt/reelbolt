using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The motion family: the reframes the compile resolved (<c>ApplyReframe</c>, one per keyed camera move, follow or hand-written
/// reframe) and its flash cues (<c>AddFlash</c>), each named by its id. When the compile resolved its reframes they are carried
/// whole; the raw event moves and follows then have no actions of their own, so a move the compile dropped is dropped here too.
/// </summary>
public static class MotionTranslator
{
    public static TranslationResult Translate(
        TranslatorAuthor author, IReadOnlyList<EventMoveRequest>? moves, IReadOnlyList<FlashCueRequest>? flashes,
        IReadOnlyList<AnchorReframe>? reframes = null)
    {
        List<TimelineAction> actions = [];

        if (reframes is not null)
        {
            foreach (AnchorReframe reframe in reframes)
                actions.Add(TranslatorSupport.Make(author, TimelineActionKind.ApplyReframe, [reframe.Id]));
        }
        else
        {
            foreach (EventMoveRequest move in moves ?? [])
            {
                actions.Add(TranslatorSupport.Make(
                    author, TimelineActionKind.AddMove, [move.EventId],
                    TranslatorSupport.WordsOf(
                        ("move", TranslatorSupport.Word(move.Move)),
                        ("intensity", TranslatorSupport.Word(move.Intensity)),
                        ("hold", TranslatorSupport.Word(move.Hold)),
                        ("easing", TranslatorSupport.Word(move.Easing)))));
            }
        }

        foreach (FlashCueRequest flash in flashes ?? [])
        {
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.AddFlash, [flash.EventId],
                TranslatorSupport.WordsOf(
                    ("colour", TranslatorSupport.Word(flash.Colour)),
                    ("strength", TranslatorSupport.Word(flash.Strength)),
                    ("length", TranslatorSupport.Word(flash.Length)))));
        }

        return new TranslationResult(actions, []);
    }
}
