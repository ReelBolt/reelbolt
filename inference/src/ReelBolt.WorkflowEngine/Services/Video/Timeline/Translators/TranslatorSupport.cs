using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>Who an action is attributed to: the compiling step. Translators never see the run.</summary>
public sealed record TranslatorAuthor(Guid Step, string Agent = nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile));

/// <summary>What a translator produced: the actions and the ones it could not carry (closed reasons).</summary>
public sealed record TranslationResult(IReadOnlyList<TimelineAction> Actions, IReadOnlyList<TimelineActionDrop> Dropped)
{
    public static readonly TranslationResult Empty = new([], []);
}

/// <summary>Shared helpers: ids and words only, lengths capped, lane from the kind.</summary>
internal static class TranslatorSupport
{
    public static TimelineAction Make(
        TranslatorAuthor author, TimelineActionKind kind, IReadOnlyList<string> ids,
        IReadOnlyDictionary<string, string>? words = null, string? text = null, string? reason = null)
    {
        TimelineLane lane = TimelineActionKinds.DefaultLane(kind)
            ?? throw new ArgumentException($"{kind} has no default lane.", nameof(kind));
        return new TimelineAction(
            kind, lane, ids, words ?? new Dictionary<string, string>(),
            Clip(text, TimelineAction.MaxTextLength), Clip(reason, TimelineAction.MaxReasonLength),
            author.Agent, author.Step);
    }

    /// <summary>A kind the shadow cannot carry yet: dropped with <see cref="TimelineDropReason.PartMissing"/>, keyed like an action.</summary>
    public static TimelineActionDrop NoParity(TranslatorAuthor author, TimelineActionKind kind, IReadOnlyList<string> ids, int ordinal) =>
        new(TimelineItemKeys.Key(author.Step, kind, ids, ordinal), TimelineDropReason.PartMissing);

    public static string Word(object value) => value.ToString()!.ToLowerInvariant();

    public static Dictionary<string, string> WordsOf(params (string Key, string? Value)[] pairs)
    {
        Dictionary<string, string> words = new();
        foreach ((string key, string? value) in pairs)
        {
            if (!string.IsNullOrWhiteSpace(value))
                words[key] = value.Trim().ToLowerInvariant();
        }

        return words;
    }

    public static string Clip(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= max ? value : value[..max];
    }
}
