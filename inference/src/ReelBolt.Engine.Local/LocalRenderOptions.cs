using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Local;

/// <summary>How the local engine reaches ffmpeg and ffprobe and which font a render uses.</summary>
public sealed class LocalRenderOptions
{
    public VideoEditingOptions Editing { get; set; } = new();

    public string? FontFilePath { get; set; }

    public string? CaptionFontsDir { get; set; }

    public string ResolveFontFilePath() => string.IsNullOrWhiteSpace(FontFilePath) ? Editing.FontFilePath : FontFilePath;
}
