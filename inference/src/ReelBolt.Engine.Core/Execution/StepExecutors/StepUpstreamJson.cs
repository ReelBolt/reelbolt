namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

public static class StepUpstreamJson
{
    /// <summary>
    /// An upstream agent step's output as the JSON object it carries. Agent output is stored as the
    /// model returned it, so it can arrive wrapped in a markdown fence or with prose around it (a
    /// styled run's narration writer once answered with a ```json block); every other consumer
    /// extracts with <see cref="RobustJsonExtractor.ExtractLastJsonObject"/> — the same extractor
    /// AgentStepExecutor validated the output with — and so must these. Falls back to the raw text
    /// so a genuinely malformed answer still fails with its own parse error.
    /// </summary>
    public static string UpstreamJson(string output) =>
        RobustJsonExtractor.ExtractLastJsonObject(output ?? string.Empty) ?? output ?? string.Empty;
}
