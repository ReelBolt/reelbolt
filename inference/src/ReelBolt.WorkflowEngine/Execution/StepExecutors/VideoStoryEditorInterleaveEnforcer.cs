using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// The interleave guard on the solo <c>Agent(VideoStoryEditor)</c> path — the twin of the edit room's
/// <c>EditRoomStepExecutor.CheckDecisionPolicy</c> (docs/video-editing.md "Using every clip offered").
///
/// <para>
/// Not the step-level retry: a failed step is retried by <c>WorkflowExecutorService</c> and FAILS the
/// workflow once retries run out, and a content policy must never do that. So the guard spends exactly
/// one extra call inside this step, with the precise feedback, keeps whichever answer satisfies it
/// (the original when neither does), and records the verdict as a top-level <c>"interleave"</c> node on
/// the step's output. The compile step re-derives the same verdict for review, and the ReviewLoop caps
/// the score when it is still unsatisfied.
/// </para>
///
/// <para>
/// Inert — the agent's result returned untouched, byte for byte — whenever the run did not offer two
/// or more usable clips, when no <c>VideoAnalyze</c> view can be found in the step's history, or when
/// the output carries no parseable decision (the schema check upstream owns that case).
/// </para>
/// </summary>
internal static class VideoStoryEditorInterleaveEnforcer
{
    private static readonly JsonSerializerOptions DecisionJsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task<AgentRunResult> EnforceAsync(
        StepExecutionContext context, IReelBoltAgent agent, string stepInput, AgentRunResult result, ILogger logger)
    {
        JsonNode? viewRoot = FindAnalyzeView(context);
        if (viewRoot is null)
            return result;

        InterleaveOffer offer = InterleaveOffer.FromView(viewRoot);
        if (offer.UsableSources.Count < 2)
            return result;

        (JsonObject? decisionNode, VideoEditDecisionOutput? decision) = ParseDecision(result.Output);
        if (decisionNode is null || decision is null)
            return result;

        InterleaveVerdict verdict = InterleaveGuard.Evaluate(offer, decision, context.UserRequest);
        AgentRunResult chosen = result;
        bool retried = false;
        int extraInput = 0, extraOutput = 0, extraTotal = 0;
        bool extraInputObserved = false, extraOutputObserved = false;

        if (!verdict.Satisfied && verdict.Reason != InterleaveGuard.ReasonNothingKept)
        {
            retried = true;
            string feedback = InterleaveGuard.BuildRetryFeedback(offer, verdict, roomProposal: null);
            string retryInput =
                $"{stepInput}\n\n---\nInterleave check (one retry):\n{feedback}\n" +
                "Return ONLY a single JSON object matching the VideoEditDecisionOutput schema.";

            logger.LogInformation(
                "Agent step {StepOrder}: VideoStoryEditor decision failed the interleave guard ({Reason}); retrying once with feedback",
                context.Step.StepOrder, verdict.Reason);

            try
            {
                AgentRunResult retry = await agent.RunAsync(retryInput, context.Step.AgentDefinitionId, context.CancellationToken);
                context.LoopFacts.RecordRun(retry);
                extraTotal = retry.TokensUsed;
                extraInput = retry.InputTokens ?? 0;
                extraOutput = retry.OutputTokens ?? 0;
                extraInputObserved = retry.InputTokens.HasValue;
                extraOutputObserved = retry.OutputTokens.HasValue;

                (JsonObject? retryNode, VideoEditDecisionOutput? retryDecision) =
                    retry.Success ? ParseDecision(retry.Output) : (null, null);
                if (retryNode is not null && retryDecision is not null)
                {
                    InterleaveVerdict retryVerdict = InterleaveGuard.Evaluate(offer, retryDecision, context.UserRequest);
                    if (retryVerdict.Satisfied)
                    {
                        chosen = retry;
                        decisionNode = retryNode;
                        verdict = retryVerdict;
                    }
                }
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Agent step {StepOrder}: interleave retry failed; keeping the original decision",
                    context.Step.StepOrder);
            }
        }

        decisionNode["interleave"] = verdict.ToJson(retried);

        return new AgentRunResult
        {
            Output = decisionNode.ToJsonString(),
            TokensUsed = result.TokensUsed + extraTotal,
            InputTokens = result.InputTokens.HasValue || extraInputObserved ? (result.InputTokens ?? 0) + extraInput : null,
            OutputTokens = result.OutputTokens.HasValue || extraOutputObserved ? (result.OutputTokens ?? 0) + extraOutput : null,
            PrimaryProviderId = result.PrimaryProviderId,
            PrimaryModelName = result.PrimaryModelName,
            ToolCalls = chosen.ToolCalls,
            Reasoning = chosen.Reasoning,
            Success = true,
            ModelCalls = chosen.ModelCalls,
            PeakContextChars = chosen.PeakContextChars,
            CharsCompacted = chosen.CharsCompacted,
            ToolLoopCapReached = chosen.ToolLoopCapReached
        };
    }

    /// <summary>
    /// The most recent prior step whose output is a <c>VideoAnalyze</c> envelope — a <c>view</c>
    /// object carrying a <c>shots</c> array. That is the offer the story editor was shown in every
    /// shipped template (the step immediately before it), and the latest one in any custom chain.
    /// </summary>
    internal static JsonNode? FindAnalyzeView(StepExecutionContext context)
    {
        for (int i = context.StepOutputHistory.Count - 1; i >= 0; i--)
        {
            string output = context.StepOutputHistory[i].Output;
            if (string.IsNullOrWhiteSpace(output) || !output.Contains("\"view\"", StringComparison.Ordinal))
                continue;

            try
            {
                string? json = RobustJsonExtractor.ExtractJsonObject(output);
                if (json is not null && ReelBolt.Shared.Workflows.VideoEvents.ReceiptOffers.Normalize(JsonNode.Parse(json)) is JsonObject root && root["view"]?["shots"] is JsonArray)
                    return root;
            }
            catch (JsonException)
            {
                // Not an analysis envelope; keep looking further back.
            }
        }

        return null;
    }

    /// <summary>
    /// The first keep span whose end id comes before its start id in the footage (the compile step
    /// would fail it INVALID_SPAN), as a reason in words and ids, never times. Null when every span is in order or
    /// cannot be judged (an id with no row, or a span across two sources, which the compile step owns).
    /// </summary>
    internal static string? FindInvertedSpan(VideoAnalysisArtifact artifact, VideoEditDecisionOutput decision)
    {
        Dictionary<string, (double Start, double End, int SourceIndex)> times = VideoCompileStepExecutor.BuildIdTimeIndex(artifact);
        foreach (VideoEditKeepSpan span in decision.Keep ?? [])
        {
            if (!times.TryGetValue(span.FromId, out var from) || !times.TryGetValue(span.ToId, out var to) || from.SourceIndex != to.SourceIndex)
                continue;
            if (to.End <= from.Start)
                return $"Keep span from '{span.FromId}' to '{span.ToId}' ends before it starts: '{span.ToId}' comes BEFORE '{span.FromId}' in the footage. " +
                       "Check which of the two comes first in the footage and put the earlier id in fromId and the later id in toId.";
        }

        return null;
    }

    /// <summary>
    /// The order twin of <see cref="EnforceAsync"/> (Full and Receipt views alike) for a keep span that runs backwards: one extra call inside this
    /// step with the reason, the retry kept only when it is in order, never a step failure. Inert (result untouched, byte
    /// for byte) when the analysis cannot be read, the output has no parseable decision, or
    /// every span is in order.
    /// </summary>
    internal static async Task<AgentRunResult> EnforceReceiptOrderAsync(
        StepExecutionContext context, IReelBoltAgent agent, string stepInput, AgentRunResult result, ILogger logger,
        Func<Task<(VideoAnalysisArtifact? Artifact, bool IsReceipt)>> loadAnalysis)
    {
        (JsonObject? node, VideoEditDecisionOutput? decision) = ParseDecision(result.Output);
        if (node is null || decision is null || decision.Keep is not { Count: > 0 })
            return result;

        (VideoAnalysisArtifact? artifact, _) = await loadAnalysis();
        if (artifact is null || FindInvertedSpan(artifact, decision) is not { } reason)
            return result;

        logger.LogInformation(
            "Agent step {StepOrder}: VideoStoryEditor decision has a keep span that runs backwards; retrying once with the reason",
            context.Step.StepOrder);
        string retryInput =
            $"{stepInput}\n\n---\nOrder check (one retry):\n{reason}\n" +
            "Return ONLY a single JSON object matching the VideoEditDecisionOutput schema.";
        try
        {
            AgentRunResult retry = await agent.RunAsync(retryInput, context.Step.AgentDefinitionId, context.CancellationToken);
            context.LoopFacts.RecordRun(retry);
            (JsonObject? retryNode, VideoEditDecisionOutput? retryDecision) = retry.Success ? ParseDecision(retry.Output) : (null, null);
            AgentRunResult chosen = retryNode is not null && retryDecision is not null && FindInvertedSpan(artifact, retryDecision) is null ? retry : result;
            return new AgentRunResult
            {
                Output = chosen.Output,
                TokensUsed = result.TokensUsed + retry.TokensUsed,
                InputTokens = result.InputTokens.HasValue || retry.InputTokens.HasValue ? (result.InputTokens ?? 0) + (retry.InputTokens ?? 0) : null,
                OutputTokens = result.OutputTokens.HasValue || retry.OutputTokens.HasValue ? (result.OutputTokens ?? 0) + (retry.OutputTokens ?? 0) : null,
                PrimaryProviderId = result.PrimaryProviderId,
                PrimaryModelName = result.PrimaryModelName,
                ToolCalls = chosen.ToolCalls,
                Reasoning = chosen.Reasoning,
                Success = true,
                ModelCalls = chosen.ModelCalls,
                PeakContextChars = chosen.PeakContextChars,
                CharsCompacted = chosen.CharsCompacted,
                ToolLoopCapReached = chosen.ToolLoopCapReached
            };
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Agent step {StepOrder}: order retry failed; keeping the original decision", context.Step.StepOrder);
            return result;
        }
    }

    /// <summary>
    /// The story editor's whole post-run check, in one order: the order retry first (when the footage analysis can be
    /// read), then the interleave guard on whatever decision that left, then a check-only look at order again. The guard's
    /// own retry may bring a backwards span back; that is accepted and only logged (no third model call, never a step
    /// failure), exactly as an order retry that stays inverted is kept and left to the compile step.
    /// </summary>
    internal static async Task<AgentRunResult> EnforceStoryEditorAsync(
        StepExecutionContext context, IReelBoltAgent agent, string stepInput, AgentRunResult result, ILogger logger,
        Func<Task<(VideoAnalysisArtifact? Artifact, bool IsReceipt)>>? loadAnalysis)
    {
        if (loadAnalysis is not null)
        {
            // One read of the analysis serves both order checks: the second one reuses what the first loaded.
            Func<Task<(VideoAnalysisArtifact? Artifact, bool IsReceipt)>> read = loadAnalysis;
            Task<(VideoAnalysisArtifact? Artifact, bool IsReceipt)>? loaded = null;
            loadAnalysis = () => loaded ??= read();
            result = await EnforceReceiptOrderAsync(context, agent, stepInput, result, logger, loadAnalysis);
        }

        AgentRunResult guarded = await EnforceAsync(context, agent, stepInput, result, logger);

        if (loadAnalysis is not null && !ReferenceEquals(guarded, result))
        {
            (JsonObject? node, VideoEditDecisionOutput? decision) = ParseDecision(guarded.Output);
            if (node is not null && decision is { Keep.Count: > 0 })
            {
                (VideoAnalysisArtifact? artifact, _) = await loadAnalysis();
                if (artifact is not null && FindInvertedSpan(artifact, decision) is { } reason)
                {
                    logger.LogWarning(
                        "Agent step {StepOrder}: the decision after the interleave check still has a backwards keep span; accepted, left to the compile step ({Reason})",
                        context.Step.StepOrder, reason);
                }
            }
        }

        return guarded;
    }

    private static (JsonObject? Node, VideoEditDecisionOutput? Decision) ParseDecision(string? output)
    {
        string? json = RobustJsonExtractor.ExtractLastJsonObject(output ?? string.Empty);
        if (json is null)
            return (null, null);

        try
        {
            if (JsonNode.Parse(json) is not JsonObject node)
                return (null, null);
            VideoEditDecisionOutput? decision = node.Deserialize<VideoEditDecisionOutput>(DecisionJsonOptions);
            if (decision is null)
                return (null, null);
            decision.Keep ??= [];
            return (node, decision);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
