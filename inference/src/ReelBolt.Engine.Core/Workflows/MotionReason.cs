using System.Text.RegularExpressions;

namespace ReelBolt.Shared.Workflows;

/// <summary>Why a motion cue exists (S47). Closed and append-only: a cue without one of these, resolvable against the analysis, is dropped.</summary>
public enum MotionReasonKind
{
    /// <summary>Follow a tracked subject (<c>r{n}</c> or <c>g{n}</c>).</summary>
    FollowSubject = 0,
    /// <summary>Follow the cursor of a screen recording (<c>u{n}</c>).</summary>
    FollowCursor = 1,
    /// <summary>Emphasis on a spoken key word (a transcript word id <c>w{n}</c>).</summary>
    Emphasis = 2,
    /// <summary>An offered event (<c>e{n}</c>) or cut.</summary>
    Event = 3
}

/// <summary>What a reason can resolve against: the ids the analysis really has. Words and ids only; no times.</summary>
public sealed record MotionReasonContext(
    IReadOnlyCollection<string> EventIds,
    IReadOnlyCollection<string> SubjectIds,
    IReadOnlyCollection<string> CursorIds,
    IReadOnlyCollection<string> WordIds,
    IReadOnlyCollection<string>? JustifyingEventIds = null)
{
    /// <summary>Test convenience: every offered event justifies motion; no track, cursor or word resolves.</summary>
    public static MotionReasonContext EventsOnly(IReadOnlyCollection<string> eventIds) => new(eventIds, [], [], [], eventIds);

    /// <summary>
    /// The event ids that justify motion on their own: an impact (Hit, Flash), or a strong moment that is neither a caption tick
    /// nor plain footage. Anything else (a weak move, a text tick, an ordinary footage move) does not.
    /// </summary>
    public static IReadOnlyList<string> JustifyingFrom(IEnumerable<VideoAnalysisRenderEvent>? events) =>
        [.. (events ?? []).Where(MotionReasons.EventJustifiesMotion).Select(e => e.Id)];
}

/// <summary>Parses and resolves a cue's reason.</summary>
public static class MotionReasons
{
    public const string WithoutReasonCode = "motion_without_reason";

    private static readonly Regex CursorId = new("^u(0|[1-9][0-9]{0,3})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WordId = new("^w(0|[1-9][0-9]{0,6})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsCursorId(string? id) => id is not null && CursorId.IsMatch(id);
    public static bool IsWordId(string? id) => id is not null && WordId.IsMatch(id);

    /// <summary>An impact (Hit/Flash) justifies motion from medium strength up; any other event only when strong and neither a caption tick nor plain footage.</summary>
    public static bool EventJustifiesMotion(VideoAnalysisRenderEvent e)
    {
        if (!Enum.TryParse(e.Type, out ReelBolt.Shared.Workflows.VideoEvents.VideoEventType type))
            return false;
        if (type is ReelBolt.Shared.Workflows.VideoEvents.VideoEventType.Hit or ReelBolt.Shared.Workflows.VideoEvents.VideoEventType.Flash)
            return ReelBolt.Shared.Workflows.VideoEvents.VideoEventWords.StrengthWord(e.Strength ?? 0) != "weak";
        if (type == ReelBolt.Shared.Workflows.VideoEvents.VideoEventType.CaptionTick
            || ReelBolt.Shared.Workflows.VideoEvents.SfxWorthyEvents.IsPlainFootage(e))
            return false;
        return ReelBolt.Shared.Workflows.VideoEvents.VideoEventWords.StrengthWord(e.Strength ?? 0) == "strong";
    }

    /// <summary>Word form: followSubject | followCursor | emphasis | event (case-insensitive); anything else is no reason.</summary>
    public static bool TryParse(string? word, out MotionReasonKind kind)
    {
        kind = default;
        string w = (word ?? string.Empty).Trim();
        foreach (MotionReasonKind k in Enum.GetValues<MotionReasonKind>())
        {
            if (string.Equals(k.ToString(), w, StringComparison.OrdinalIgnoreCase))
            {
                kind = k;
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the kind and reference name something the analysis has. An event reason refers to the cue's own event id.</summary>
    public static bool Resolves(string? kindWord, string? reference, string cueEventId, MotionReasonContext context)
    {
        if (!TryParse(kindWord, out MotionReasonKind kind))
            return false;
        string r = (reference ?? string.Empty).Trim();
        switch (kind)
        {
            case MotionReasonKind.Event:
                return (r.Length == 0 || r == cueEventId) && context.EventIds.Contains(cueEventId)
                    && (context.JustifyingEventIds ?? []).Contains(cueEventId);
            case MotionReasonKind.FollowSubject:
                return ReelBolt.Shared.Workflows.FollowSubjectRequest.IsTrackId(r) && r[0] != 'u' && context.SubjectIds.Contains(r);
            case MotionReasonKind.FollowCursor:
                return IsCursorId(r) && context.CursorIds.Contains(r);
            case MotionReasonKind.Emphasis:
                return IsWordId(r) && context.WordIds.Contains(r);
            default:
                return false;
        }
    }

    /// <summary>The frame an emphasis word's move lands on: the word's start on its source timeline, rounded to the frame grid.</summary>
    public static int? EmphasisFrame(IReadOnlyList<VideoAnalysisWord> words, string wordId, double fps)
    {
        if (!double.IsFinite(fps) || fps <= 0)
            return null;
        VideoAnalysisWord? w = words.FirstOrDefault(x => x.Id == wordId);
        return w is null ? null : (int)Math.Round(w.StartSec * fps, MidpointRounding.AwayFromZero);
    }
}
