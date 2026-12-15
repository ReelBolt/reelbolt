using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Local;

/// <summary>How the local engine reaches ffmpeg and ffprobe and which font a render uses.</summary>
public sealed class LocalRenderOptions
{
    public VideoEditingOptions Editing { get; set; } = new();

    public IDerivativeProducer? DerivativeProducer { get; set; }

    public string? FontFilePath { get; set; }

    public string? CaptionFontsDir { get; set; }

    /// <summary>
    /// Whether fonts come from the files shipped beside the engine executable. On by default on Windows, which has no
    /// font at a fixed path; a render that needs a missing one is then refused.
    /// </summary>
    public bool UseShippedFonts { get; set; } = OperatingSystem.IsWindows();

    public string ShippedFontsDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "fonts");

    public string ResolveFontFilePath() =>
        !string.IsNullOrWhiteSpace(FontFilePath) ? FontFilePath
        : UseShippedFonts ? Path.Combine(ShippedFontsDirectory, "DejaVuSans.ttf")
        : Editing.FontFilePath;

    public string? ResolveCaptionFontsDir() =>
        !string.IsNullOrWhiteSpace(CaptionFontsDir) ? CaptionFontsDir
        : UseShippedFonts ? Path.Combine(ShippedFontsDirectory, "captions")
        : null;
}
