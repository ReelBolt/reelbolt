namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// Shared project engine, phase 2: <c>SharedProjectEngine:OpenRunInEditor</c>. Off by default; off, the run-to-editor
/// copy routes answer 404 and the run page hides "Open in editor".
/// </summary>
public sealed class OpenRunInEditorOptions
{
    public const string SectionName = "SharedProjectEngine";

    /// <summary>The flag <c>openRunInEditor</c>.</summary>
    public bool OpenRunInEditor { get; set; }
}
