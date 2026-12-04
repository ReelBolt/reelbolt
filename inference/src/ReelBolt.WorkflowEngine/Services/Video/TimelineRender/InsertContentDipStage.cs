using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// A content file an insert names could not be read while its near-black stretches were measured: the
/// customer's input, refused by name instead of compositing a file nobody could decode.
/// </summary>
public sealed class InsertContentUnreadableException(string message) : Exception(message);

/// <summary>
/// The compile's own derived insert content, reproduced for the run timeline: for each insert whose
/// <see cref="InsertClip.ContentDips"/> names a treatment, blackdetect the content file with the compile's own
/// thresholds and substitute a video-only re-encode with the black stretches frozen or cut, before the insert is
/// composited. One copy per (content file, thresholds, treatment), cached on disk under the render's scratch root so
/// a second render of the same content makes no new derivative. Content with no black keeps its original bytes.
/// </summary>
public static class InsertContentDipStage
{
    public const string Freeze = "Freeze";
    public const string Cut = "Cut";

    /// <summary>Names the derivation in the cache key and the derived asset's fingerprint; a change to how the copy is made bumps it.</summary>
    public const string CacheVersion = "insert-content-dips-v1";

    /// <summary>The blackdetect filter the compile runs, kept here in one place so the render cannot drift from it.</summary>
    public static string BlackDetectFilter =>
        $"blackdetect=d={FfmpegArgvFormat.Number(ScreenInsertResolver.InsertDipMinSec)}:pic_th=0.98:pix_th=0.10";

    /// <summary>The plain sentence of an unreadable insert content refusal.</summary>
    public const string UnreadableMessage =
        "The video used as insert content could not be read, so the film was not made. Upload the file again, " +
        "or export it as MP4, then run it again.";

    /// <summary>The scratch subdirectory the derived copies live in when no cache directory is supplied.</summary>
    public static string DefaultCacheDirectory(string scratchDirectory) => Path.Combine(scratchDirectory, "insert-content-dips");

    /// <summary>The stable code of the warning a render records when it composites the original content instead.</summary>
    public const string DegradedCode = "insert_content_dips_unavailable";

    /// <summary>The plain sentence naming the inserts whose content was composited unchanged, with no path.</summary>
    public static string DegradedMessage(IReadOnlyList<string> insertNames) =>
        $"The near-black stretches in the content of {string.Join(", ", insertNames.Select(n => $"\"{n}\""))} could not be handled, so the insert was composited unchanged.";

    /// <summary>One piece of insert content and the treatment applied to it: two treatments of one file are two copies.</summary>
    public sealed record ContentDipsRef(AssetRef Asset, string Treatment);

    /// <summary>
    /// Derives the copy each insert needs and returns it by (content file, treatment); an insert with no dips, no
    /// treatment or an unreadable asset is absent, so its layer keeps the original asset. The same (content file,
    /// thresholds, treatment) is derived once and shared. An insert whose derivation failed (not the customer's
    /// unreadable file) is named in <see cref="Outcome.DegradedInserts"/> and keeps the original content, as the
    /// compile does.
    /// </summary>
    public sealed record Outcome(IReadOnlyDictionary<ContentDipsRef, LocalAsset> Assets, IReadOnlyList<string> DegradedInserts);

    public static async Task<Outcome> ApplyAsync(
        IEnumerable<InsertClip> inserts,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        IVideoToolRunner runner,
        TimeSpan timeout,
        string cacheDirectory,
        ILogger logger,
        CancellationToken ct)
    {
        Dictionary<string, Derived> byKey = new(StringComparer.Ordinal);
        Dictionary<ContentDipsRef, LocalAsset> overrides = [];
        HashSet<string> degraded = new(StringComparer.Ordinal);
        foreach (InsertClip insert in inserts)
        {
            if (insert.AssetRef is not { } reference || !assets.TryGetValue(reference, out LocalAsset? asset))
                continue;
            if (insert.ContentDips is not (Freeze or Cut))
                continue;

            InsertContentDipMode mode = insert.ContentDips == Cut ? InsertContentDipMode.Cut : InsertContentDipMode.Freeze;
            string key = CacheKey(asset.Fingerprint, mode);
            if (!byKey.TryGetValue(key, out Derived? derived))
            {
                derived = await DeriveAsync(key, asset, mode, runner, timeout, cacheDirectory, logger, ct).ConfigureAwait(false);
                byKey[key] = derived;
            }

            if (derived.Path is { } path && derived.Probe is { } probe)
            {
                overrides[new ContentDipsRef(reference, insert.ContentDips)] =
                    new LocalAsset(path, $"{asset.Fingerprint}|{CacheVersion}:{mode}:{key[..16]}", probe);
            }
            else if (derived.Degraded)
            {
                degraded.Add(insert.Name);
            }
        }

        return new Outcome(overrides, [.. degraded.Order(StringComparer.Ordinal)]);
    }

    private sealed record Derived(string? Path, MediaProbeResult? Probe, bool Degraded = false);

    private static string CacheKey(string fingerprint, InsertContentDipMode mode)
    {
        string material = $"{CacheVersion}\n{fingerprint}\n{BlackDetectFilter}\n{mode}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static async Task<Derived> DeriveAsync(
        string key, LocalAsset asset, InsertContentDipMode mode, IVideoToolRunner runner, TimeSpan timeout,
        string cacheDirectory, ILogger logger, CancellationToken ct)
    {
        string directory = Path.GetFullPath(cacheDirectory);
        string final = Path.Combine(directory, key + ".mp4");
        string none = Path.Combine(directory, key + ".none");

        try
        {
            if (File.Exists(final) && new FileInfo(final).Length > 0)
                return new Derived(final, await ProbeAsync(runner, final, timeout, asset.Probe, ct).ConfigureAwait(false));
            if (File.Exists(none))
                return new Derived(null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("TimelineRender: the cached insert content could not be read; compositing the content unchanged.");
            return new Derived(null, null, Degraded: true);
        }

        VideoToolResult detect = await runner.RunFfmpegAsync(
            [
                "-nostdin", "-hide_banner", "-nostats", "-loglevel", "info",
                .. UserMediaInputFormats.InputOptions(), "-i", asset.LocalPath, "-an",
                "-vf", BlackDetectFilter,
                "-f", "null", "-"
            ],
            timeout, ct).ConfigureAwait(false);

        if (!detect.Succeeded)
        {
            if (UserMediaInputFormats.IsUnrecognisedContent(detect.StdErr) || UserMediaInputFormats.IsWhitelistRefusal(detect.StdErr))
                throw new InsertContentUnreadableException(UnreadableMessage);

            logger.LogWarning(
                "TimelineRender: dip detection on insert content failed (exitCode={ExitCode}); compositing the content unchanged.",
                detect.ExitCode);
            return new Derived(null, null, Degraded: true);
        }

        List<(double Start, double End)> dips = ScreenInsertResolver.ParseBlackDetect(detect.StdErr);
        double blackSec = dips.Sum(d => d.End - d.Start);
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("TimelineRender: the insert content cache directory could not be created; compositing the content unchanged.");
            return new Derived(null, null, Degraded: true);
        }

        if (dips.Count == 0 || (asset.Probe.DurationSec > 0 && blackSec >= asset.Probe.DurationSec * 0.9))
        {
            await WriteMarkerAsync(none, ct).ConfigureAwait(false);
            return new Derived(null, null);
        }

        int fpsNum = asset.Probe.FpsNum > 0 ? asset.Probe.FpsNum : 30;
        int fpsDen = asset.Probe.FpsDen > 0 ? asset.Probe.FpsDen : 1;
        string temporary = Path.Combine(directory, $"{key}.{Guid.NewGuid():N}.tmp.mp4");
        VideoToolResult encode = await runner.RunFfmpegAsync(
            [
                "-nostdin", "-hide_banner", "-y", "-loglevel", "error",
                .. UserMediaInputFormats.InputOptions(), "-i", asset.LocalPath, "-an",
                "-vf", ScreenInsertResolver.BuildInsertDipFilter(dips, mode, fpsNum, fpsDen, asset.Probe.DurationSec),
                "-c:v", "libx264", "-crf", "16", "-preset", "veryfast", "-pix_fmt", "yuv420p", temporary
            ],
            timeout, ct).ConfigureAwait(false);
        if (!encode.Succeeded)
        {
            TryDelete(temporary);
            logger.LogWarning(
                "TimelineRender: deriving insert content failed (exitCode={ExitCode}); compositing the content unchanged.",
                encode.ExitCode);
            return new Derived(null, null, Degraded: true);
        }

        try
        {
            File.Move(temporary, final, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            logger.LogWarning("TimelineRender: the derived insert content could not be stored; compositing the content unchanged.");
            return new Derived(null, null, Degraded: true);
        }

        return new Derived(final, await ProbeAsync(runner, final, timeout, asset.Probe, ct).ConfigureAwait(false));
    }

    private static async Task<MediaProbeResult> ProbeAsync(
        IVideoToolRunner runner, string path, TimeSpan timeout, MediaProbeResult fallback, CancellationToken ct)
    {
        try
        {
            VideoToolResult probe = await runner.RunFfprobeAsync(
                FfmpegArgvBuilder.BuildProbeArgs(path), timeout, ct).ConfigureAwait(false);
            if (probe.Succeeded && !string.IsNullOrWhiteSpace(probe.StdOut))
                return FfprobeOutputParser.Parse(probe.StdOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return fallback;
    }

    private static async Task WriteMarkerAsync(string path, CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(path, CacheVersion + "\n", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
