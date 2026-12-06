namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>Replaces the names of the assistant's own tools in a message with wording a public caller can act on.</summary>
public static class PublicWording
{
    private static readonly (string Internal, string Neutral)[] Replacements =
    [
        ("find it with ListWorkflows", "list the project's workflows to find it"),
        ("ProposeWorkflow", "a full workflow save"),
        ("ApplyWorkflow", "a full workflow save"),
        ("ListWorkflows", "the workflow list"),
        ("ListProjects", "the project list"),
        ("ReadProjectFileLines", "the file lines route"),
        ("GetProjectFileOutline", "the file outline route"),
        ("ReadProjectFile", "the file content route")
    ];

    /// <summary>The message with every internal tool name replaced.</summary>
    public static string Neutral(string message)
    {
        foreach ((string internalName, string neutral) in Replacements)
            message = message.Replace(internalName, neutral, StringComparison.Ordinal);
        return message;
    }
}
