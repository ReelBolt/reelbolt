namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The allowlisted extensions for rendered insert assets and for still-image insert content,
/// plus the repair of a model-authored rendered-asset key onto the prefix it must live under.
/// </summary>
internal static class RenderedAssetKeyPolicy
{
    /// <summary>
    /// The formats <c>RenderVideoAndUploadToStorage</c>'s documented recipe actually produces.
    /// A rendered-asset key is model-authored and its extension becomes a local scratch file
    /// path, so it is allowlisted rather than trusted verbatim.
    /// </summary>
    internal static readonly HashSet<string> AllowedRenderedAssetExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".webm", ".mp4", ".mov" };

    internal static readonly HashSet<string> AllowedInsertImageExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp" };

    internal static string? NormalizeRenderedAssetKey(string? modelKey, string expectedPrefix)
    {
        if (string.IsNullOrWhiteSpace(modelKey))
            return null;

        if (modelKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
            return modelKey;

        string fileName;
        try
        {
            fileName = Path.GetFileName(modelKey.Trim());
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
            return null;

        if (fileName.Contains('/') || fileName.Contains('\\'))
            return null;

        return expectedPrefix + fileName;
    }
}
