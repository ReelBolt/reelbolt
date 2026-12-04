namespace ReelBolt.Inference.Api.Services.Assistant.McpListings;

/// <summary>
/// The words an MCP client reads about a directory listing: the server instructions (served in the tool-catalog response and
/// passed to the client at initialize), the one-sentence "what works here" in a refusal, and the credit-wording rule.
/// A listing's text may only name tools that listing serves (a drift test scans every text against the classification data),
/// and buyer copy never names the media tools, the rendering stack or the database. Plain words, no jargon.
/// </summary>
public static class McpListingGuidance
{
    /// <summary>What every MCP client is told about page context and the token. Part of every instruction text.</summary>
    private const string ContextSentence =
        "Page context (projectId / workflowId / imageDocumentId) is supplied via the optional `context` property; "
        + "the token is never a tool argument.";

    private const string GeneralPath =
        "Create: start with CreateProject, or CreateFromTemplate to begin from a ready-made workflow. "
        + "Run: call EstimateWorkflowRun to see the credit cost, then ExecuteWorkflow, and follow it with GetExecutionStatus. "
        + "Look: call GetOutput for the result and LookAtOutput to see what it shows. "
        + "Revise: call GetChangeOptions, then ReviseComposition or StepChange to change one part without starting over, and look again.";

    /// <summary>The generic text for plain /mcp (no listing): the whole catalog is served there, so every tool named is too.</summary>
    public const string GenericInstructions = "ReelBolt makes and edits videos. " + ContextSentence + " " + GeneralPath;

    private const string ClaudeLead =
        "This connector edits, reviews and analyses videos: change a timeline, add sound or text, check a result frame by frame, "
        + "and make videos from code. AI generation is not available here.";

    private const string ChatGptLead =
        "This connector turns a prompt into a video, and can use avatars that have the person's consent. "
        + "Find one with ListAvatarLibrary or ImportLibraryAvatar, and make a short clip of it with GenerateSubjectClip.";

    private const string DeveloperLead =
        "This connector treats video as code: keep the video's files in your repository, read them with ListProjectFiles and "
        + "ReadProjectFile, change them with WriteProjectFile or EditProjectFile, check them with ValidateWorkflow, "
        + "and render with ReviseComposition.";

    private const string GeneralLead =
        "This connector makes and edits videos from a prompt, a template or your own files.";

    private const string ClaudePath =
        "Create: start with CreateProject, or CreateFromTemplate to begin from a ready-made workflow. "
        + "Edit: use PatchWorkflow, EditProjectFile, SetMediaOverlay or AddSoundEffect. "
        + "Run: call EstimateWorkflowRun to see the credit cost, then ExecuteWorkflow, and follow it with GetExecutionStatus. "
        + "Look: call GetOutput for the result, then LookAtOutput or DescribeVideoWindow to review it. "
        + "Revise: call GetChangeOptions, then ReviseComposition or StepChange to change one part, and look again.";

    private const string ChatGptPath =
        "Create: start with CreateProject, then CreateFromTemplate with the user's prompt. "
        + "Run: call EstimateWorkflowRun to see the credit cost, then ExecuteWorkflow, and follow it with GetExecutionStatus. "
        + "Look: call GetOutput for the result and LookAtOutput to see what it shows. "
        + "Revise: call GetChangeOptions, then ReviseComposition or StepChange to change one part, and look again.";

    private const string DeveloperPath =
        "Create: start with CreateProject, then WriteProjectFile for each file. "
        + "Run: call EstimateWorkflowRun to see the credit cost, then ExecuteWorkflow, and follow it with GetExecutionStatus. "
        + "Look: call GetOutput for the result and LookAtOutput to see what it shows. "
        + "Revise: change the files with EditProjectFile, then ReviseComposition or StepChange, and look again.";

    /// <summary>
    /// The instructions for a listing: the lead paragraph, the context sentence and the create, run, look, revise path.
    /// <see langword="null"/> (plain /mcp) and an unknown id get the generic text.
    /// </summary>
    public static string InstructionsFor(string? listingId)
    {
        if (listingId is null || !McpListingPolicy.ListingIds.Contains(listingId))
            return GenericInstructions;

        string path = listingId switch
        {
            "claude" => ClaudePath,
            "chatgpt" => ChatGptPath,
            "cursor" or "vscode" => DeveloperPath,
            _ => GeneralPath,
        };
        return $"{LeadFor(listingId)} {ContextSentence} {path}";
    }

    /// <summary>The per-listing lead paragraph.</summary>
    public static string LeadFor(string listingId) => listingId switch
    {
        "claude" => ClaudeLead,
        "chatgpt" => ChatGptLead,
        "cursor" or "vscode" => DeveloperLead,
        _ => GeneralLead,
    };

    /// <summary>One plain sentence saying what does work at the listing, for a refusal. Never names a tool.</summary>
    public static string WhatWorksHere(string? listingId) => listingId switch
    {
        "claude" => "This connector edits and reviews videos; AI generation is not available here.",
        "chatgpt" => "This connector makes videos from a prompt and uses avatars that have consent; anything else is not available here.",
        "cursor" or "vscode" => "This connector works on video as code, from your repository; tools outside that are not available here.",
        "microsoft" or "gemini" or "community" => "This connector makes and edits videos from a prompt, a template or your own files; other tools are not available here.",
        _ => "Only the tools this connector lists are available here.",
    };

    /// <summary>
    /// True where a credit shortfall must be reported without any way to pay: the listing's store rules bar starting a
    /// checkout from the connector (OpenAI section 5.1, Microsoft 1140.3.1). "You need more credits" is fine there;
    /// a top-up, checkout or purchase link or wording is not.
    /// </summary>
    public static bool BarsPurchaseWording(string? listingId) =>
        listingId is "chatgpt" or "microsoft";
}
