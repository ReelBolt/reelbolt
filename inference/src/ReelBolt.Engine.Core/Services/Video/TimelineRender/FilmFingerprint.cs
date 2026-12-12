using System.Security.Cryptography;
using System.Text;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The identity of a delivered film: a hash of everything that decides its bytes. The renderer version and the ordered region recipe
/// hashes fix the picture; the audio mix, the loudness pass and the final encode are hashed through the exact ffmpeg arguments that
/// were built for them (and the mix's filter script when the mix wrote one), so the music bed, track audio edits, buses, loudness
/// target, codec, preset, rate control, size cap, watermark, censor windows, program fades and container are all in it without
/// the fingerprint having to list them. Anything that only describes where the files happen to sit on this host is normalised
/// away first, so the same film rendered twice hashes the same.
/// </summary>
public static class FilmFingerprint
{
    /// <summary>The fingerprint of one render.</summary>
    /// <param name="regionHashes">The region recipe hashes in timeline order.</param>
    /// <param name="stages">The argument lists of the mix, the loudness normalisation (when it ran) and the final encode, in that order.</param>
    /// <param name="mixFilterScript">The mix's filter script, or null when the mix wrote none.</param>
    /// <param name="assets">The resolved assets; their local paths are replaced by their content fingerprints.</param>
    /// <param name="scratchDirectories">Directories that only exist for this render.</param>
    /// <param name="watermarkPath">The watermark picture, hashed by content, or null.</param>
    /// <param name="outputPath">Where the delivery was written; only its base name is normalised, its extension (the container) stays in the fingerprint.</param>
    public static string Compute(
        string rendererVersion,
        IEnumerable<string> regionHashes,
        IEnumerable<IReadOnlyList<string>> stages,
        string? mixFilterScript,
        IEnumerable<LocalAsset> assets,
        IEnumerable<string> scratchDirectories,
        string? watermarkPath,
        string? outputPath = null)
    {
        List<(string From, string To)> substitutions =
        [
            .. assets.Where(a => !string.IsNullOrEmpty(a.LocalPath)).Select(a => (a.LocalPath, "asset:" + a.Fingerprint)),
            .. scratchDirectories.Where(d => !string.IsNullOrEmpty(d)).Select(d => (d, "<scratch>"))
        ];
        if (!string.IsNullOrEmpty(outputPath))
            substitutions.Add((outputPath, "<output>" + Path.GetExtension(outputPath)));
        if (!string.IsNullOrEmpty(watermarkPath))
            substitutions.Add((watermarkPath, "watermark:" + ContentHash(watermarkPath)));
        substitutions = [.. substitutions.OrderByDescending(s => s.From.Length)];

        StringBuilder sb = new();
        sb.Append(rendererVersion).Append('\n');
        foreach (string hash in regionHashes)
            sb.Append("region:").Append(hash).Append('\n');
        foreach (IReadOnlyList<string> stage in stages)
        {
            sb.Append("stage\n");
            for (int i = 0; i < stage.Count; i++)
            {
                if (stage[i] == "-threads")
                {
                    i++;
                    continue;
                }

                sb.Append(Normalise(stage[i], substitutions)).Append('\n');
            }
        }

        if (mixFilterScript is not null)
            sb.Append("mixscript:").Append(Normalise(mixFilterScript, substitutions)).Append('\n');

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static string Normalise(string value, List<(string From, string To)> substitutions)
    {
        foreach ((string from, string to) in substitutions)
            value = value.Replace(from, to, StringComparison.Ordinal);
        return value;
    }

    private static string ContentHash(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unreadable";
        }
    }
}
