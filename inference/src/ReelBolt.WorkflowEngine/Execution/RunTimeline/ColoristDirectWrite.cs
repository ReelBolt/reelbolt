using System.Text.Json;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

namespace ReelBolt.WorkflowEngine.Execution.RunTimeline;

/// <summary>
/// What a Colorist that wrote its look onto the run timeline hands the rest of the workflow: the plan that look stands for, in the
/// <see cref="ColorGradePlanOutput"/> form <c>VideoCompile</c> and the step cards already read, so a mixed chain (this step, then a
/// compile that reads the plan) keeps working. A run that wrote nothing keeps the agent's own output, so it behaves as it did.
/// </summary>
public static class ColoristDirectWrite
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// What the running step has written so far: the actions its timeline host buffered (the host commits them once, at the step's end).
    /// Empty when the step has no host, so a step without declared lanes sees nothing here.
    /// </summary>
    public static async Task<IReadOnlyList<TimelineAction>> WrittenAsync()
    {
        if (TimelineStepAmbient.Host is not { } host)
            return [];
        IReadOnlyList<TimelineBatch> batches = await host.ListBatchesAsync(CancellationToken.None);
        return [.. batches.Where(b => b.Id == Guid.Empty).SelectMany(b => b.Actions)];
    }

    /// <summary>
    /// The newest <c>SetLook</c> of <paramref name="written"/> that no later <c>RemoveItem</c> removed, with any later <c>ReviseItem</c>
    /// of it applied (an intensity word is the look's strength word); null when none stands.
    /// </summary>
    public static TimelineAction? LastLook(IReadOnlyList<TimelineAction> written)
    {
        IReadOnlyList<string> keys = TimelineItemKeys.KeysFor(written);
        HashSet<string> removed = [.. written.Where(a => a.Kind == TimelineActionKind.RemoveItem && a.Ids.Count > 0).Select(a => a.Ids[0])];
        for (int i = written.Count - 1; i >= 0; i--)
        {
            if (written[i].Kind != TimelineActionKind.SetLook || removed.Contains(keys[i]))
                continue;
            TimelineAction look = written[i];
            foreach (TimelineAction revise in written.Skip(i + 1).Where(a => a.Kind == TimelineActionKind.ReviseItem && a.Ids.Count > 0 && a.Ids[0] == keys[i]))
            {
                Dictionary<string, string> words = new(look.Words, StringComparer.Ordinal);
                if (revise.Words.TryGetValue("intensity", out string? strength))
                    words["strength"] = strength;
                look = look with { Words = words };
            }

            return look;
        }

        return null;
    }

    /// <summary><paramref name="result"/> with its output replaced by the plan of the look written; the same instance when none stands.</summary>
    public static AgentRunResult Reconcile(AgentRunResult result, IReadOnlyList<TimelineAction> written) =>
        LastLook(written) is { } action ? ReconcileAction(result, action) : result;

    /// <summary><paramref name="result"/> with its output replaced by the plan <paramref name="action"/> stands for; unchanged when it is not a look.</summary>
    public static AgentRunResult ReconcileAction(AgentRunResult result, TimelineAction action) =>
        GradeTranslator.ToPlan(action) is { } plan ? Copy(result, JsonSerializer.Serialize(plan, Json)) : result;

    private static AgentRunResult Copy(AgentRunResult result, string output) => new()
    {
        Output = output,
        TokensUsed = result.TokensUsed,
        InputTokens = result.InputTokens,
        OutputTokens = result.OutputTokens,
        PrimaryProviderId = result.PrimaryProviderId,
        PrimaryModelName = result.PrimaryModelName,
        ToolCalls = result.ToolCalls,
        Reasoning = result.Reasoning,
        Success = result.Success,
        FailureReason = result.FailureReason,
        ModelCalls = result.ModelCalls,
        PeakContextChars = result.PeakContextChars,
        CharsCompacted = result.CharsCompacted,
        CompactedCalls = result.CompactedCalls,
        CachedInputTokens = result.CachedInputTokens,
        ToolLoopCapReached = result.ToolLoopCapReached
    };
}
