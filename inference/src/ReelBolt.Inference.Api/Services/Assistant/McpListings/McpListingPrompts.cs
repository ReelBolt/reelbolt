namespace ReelBolt.Inference.Api.Services.Assistant.McpListings;

/// <summary>One optional or required value a prompt takes; <see cref="Default"/> stands in when the client sends none.</summary>
public sealed record McpPromptArgument(string Name, string Description, bool Required, string Default);

/// <summary>
/// A ready-made start. <see cref="Text"/> holds <c>{argument}</c> placeholders the MCP server fills from the client's
/// arguments (or the argument's default). <see cref="Tools"/> are the tools the prompt leads to; a drift test requires
/// every one to be served at the listing the prompt belongs to.
/// </summary>
public sealed record McpPrompt(
    string Name,
    string Title,
    string Description,
    IReadOnlyList<McpPromptArgument> Arguments,
    string Text,
    IReadOnlyList<string> Tools);

/// <summary>
/// The MCP prompts per directory listing. The API owns the text (the MCP server only lists and fills them in).
/// Claude's and ChatGPT's lists match the example and starter prompts in docs/mcp-directories.md. Plain /mcp and an
/// unknown id get the generic set; no listing's prompt leads to a tool that listing does not serve.
/// </summary>
public static class McpListingPrompts
{
    private static readonly McpPromptArgument Project = new("project", "The ReelBolt project to look at.", false, "my ReelBolt project");

    private static McpPromptArgument Workflow(string description) => new("workflow", description, false, "product launch");

    private static readonly McpPrompt FailedRuns = new(
        "failed-runs",
        "Which runs failed",
        "Look at the last five runs of a project and say which ones failed.",
        [Project],
        "Show me the last five runs in {project} and tell me which ones failed.",
        ["ListWorkflowExecutions", "GetWorkflowExecution"]);

    private static readonly McpPrompt WorkflowSteps = new(
        "workflow-steps",
        "Steps of a workflow",
        "Open a workflow and list its steps in order.",
        [Workflow("The name of the workflow to open.")],
        "Open my {workflow} workflow and list the steps in order.",
        ["ListWorkflows", "GetWorkflow"]);

    private static readonly McpPrompt CheckWorkflow = new(
        "check-workflow",
        "Check a workflow",
        "Check a workflow for errors and say what a run would cost.",
        [Workflow("The name of the workflow to check.")],
        "Check my {workflow} workflow for errors and tell me what a run would cost.",
        ["ValidateWorkflow", "EstimateWorkflowRun"]);

    private static readonly McpPrompt ReviewLastRender = new(
        "review-last-render",
        "Review the last render",
        "Look at the latest finished video in a project and list what to fix.",
        [Project],
        "Look at the latest finished video in {project} and tell me what to fix.",
        ["ListWorkflowExecutions", "GetOutput", "LookAtOutput"]);

    private static readonly McpPrompt MakeShortVideo = new(
        "make-short-video",
        "Make a short video",
        "Start a short video about a topic in a project.",
        [
            new McpPromptArgument("topic", "What the video is about.", false, "my product launch"),
            Project,
        ],
        "Make a short video about {topic} in {project}.",
        ["CreateFromTemplate", "ExecuteWorkflow"]);

    private static readonly McpPrompt ProjectFiles = new(
        "project-files",
        "How a video is put together",
        "List a project's files and explain how the video is built from them.",
        [Project],
        "List the files in {project} and tell me how the video is put together.",
        ["ListProjectFiles", "ReadProjectFile"]);

    private static readonly McpPrompt EditAndCheck = new(
        "edit-and-check",
        "Change a file and check it",
        "Change the title text in a project's files, then check the workflow for errors.",
        [Project, Workflow("The name of the workflow to check afterwards.")],
        "Change the title text in the files of {project}, then check my {workflow} workflow for errors.",
        ["EditProjectFile", "ValidateWorkflow"]);

    private static readonly IReadOnlyList<McpPrompt> General = [FailedRuns, WorkflowSteps, CheckWorkflow, ReviewLastRender];

    private static readonly IReadOnlyList<McpPrompt> Claude = [FailedRuns, WorkflowSteps, CheckWorkflow, ReviewLastRender];

    private static readonly IReadOnlyList<McpPrompt> ChatGpt = [FailedRuns, WorkflowSteps, MakeShortVideo];

    private static readonly IReadOnlyList<McpPrompt> Developer = [ProjectFiles, EditAndCheck, CheckWorkflow, ReviewLastRender];

    /// <summary>The prompts for a listing; <see langword="null"/> (plain /mcp) and an unknown id get the generic set.</summary>
    public static IReadOnlyList<McpPrompt> For(string? listingId) => listingId switch
    {
        "claude" => Claude,
        "chatgpt" => ChatGpt,
        "cursor" or "vscode" => Developer,
        _ => General,
    };
}
