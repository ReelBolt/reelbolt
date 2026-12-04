using ReelBolt.WorkflowEngine.Agents;

namespace ReelBolt.WorkflowEngine.Execution;

/// <summary>
/// What a step's model loop did, accumulated across every model-calling run the step makes (an agent
/// run, its structured-output repair or reminder, a room's turns and synthesis) and persisted on the
/// step result by <c>WorkflowExecutorService</c> (docs/metering-and-billing.md "Measuring agent
/// steps"). Measurement only: nothing here feeds a cache key, a hold, an estimate or a usage row.
/// Every member is null until a run that really made a model call has been recorded, so a step with no
/// model call (and a step-cache hit) persists nulls, never zeros.
/// </summary>
public sealed class StepLoopFacts
{
    public long? CachedInputTokens { get; private set; }
    public int? ModelCalls { get; private set; }
    public int? ToolCallCount { get; private set; }
    public int? InputChars { get; private set; }
    public int? PeakContextChars { get; private set; }

    /// <summary>Sum, over the step's runs, of the most characters compaction removed from any one call of that run.</summary>
    public long? CharsCompacted { get; private set; }

    public int? CompactedCalls { get; private set; }
    public bool? IterationCapReached { get; private set; }

    /// <summary>True once any model call has been recorded.</summary>
    public bool HasData => ModelCalls is not null;

    /// <summary>Folds in one agent run. A run that did not go through the tool loop (null ModelCalls) records nothing.</summary>
    public void RecordRun(AgentRunResult run, int? inputChars = null)
    {
        if (run.ModelCalls is not { } calls || calls <= 0)
            return;

        ModelCalls = (ModelCalls ?? 0) + calls;
        ToolCallCount = (ToolCallCount ?? 0) + run.ToolCalls.Count;
        if (run.CachedInputTokens is { } cached)
            CachedInputTokens = (CachedInputTokens ?? 0) + cached;
        if (inputChars is { } chars)
            InputChars = Math.Max(InputChars ?? 0, chars);
        if (run.PeakContextChars is { } peak)
            PeakContextChars = Math.Max(PeakContextChars ?? 0, peak);
        CharsCompacted = (CharsCompacted ?? 0) + (run.CharsCompacted ?? 0);
        CompactedCalls = (CompactedCalls ?? 0) + (run.CompactedCalls ?? 0);
        IterationCapReached = (IterationCapReached ?? false) || run.ToolLoopCapReached;
    }

    /// <summary>
    /// Folds in one room seat turn. Counted as ONE model call, so for a seat that runs a tool loop of its own
    /// <c>ModelCalls</c> is a lower bound. The seat's tool calls are not counted: <c>ToolCallCount</c> is left as it
    /// was (null for a room of seat turns only) rather than reported as a false zero.
    /// </summary>
    public void RecordModelCall(long? cachedInputTokens)
    {
        ModelCalls = (ModelCalls ?? 0) + 1;
        if (cachedInputTokens is { } cached)
            CachedInputTokens = (CachedInputTokens ?? 0) + cached;
    }

    /// <summary>The size of the prompt a step was given, in characters (the largest seen).</summary>
    public void RecordInputChars(int chars)
        => InputChars = Math.Max(InputChars ?? 0, chars);
}
