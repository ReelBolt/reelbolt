using System.Security.Cryptography;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.Engine.Local;

/// <summary>
/// Turns the segmentation masks a local timeline names into the verified local files the renderer reads. The
/// registry re-hashes every mask file for this render and refuses a tamper; the analysis artifact must hold the
/// track, the shared binding must accept the clip, and the mask must be its source's frame size. Anything else is
/// a named refusal: the render never falls back to the unmasked picture.
/// <para>
/// Each verified mask is then copied into the render's engine-owned scratch folder and the copy is hashed while it
/// is written; the renderer reads only that copy, so a file swapped in the project folder after verification is
/// never what ffprobe or ffmpeg reads.
/// </para>
/// </summary>
public static class LocalSegmentationMasks
{
    public sealed record Resolution(
        IReadOnlyDictionary<SegmentationMaskRef, LocalSegmentationMask> Masks,
        string? RefusalCode,
        string? Refusal);

    public static async Task<Resolution> ResolveAsync(
        EditTimeline flattenedDocument,
        Guid projectId,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        SegmentationRegistry registry,
        Func<string, CancellationToken, Task<MediaProbeResult>> probe,
        string snapshotDirectory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flattenedDocument);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotDirectory);

        Dictionary<SegmentationMaskRef, LocalSegmentationMask> resolved = [];
        var document = TimelineFlattener.Flatten(flattenedDocument);
        List<MediaClip> clips = TimelineAssetReferences.AllTracks(document)
            .SelectMany(track => track.Items ?? [])
            .OfType<MediaClip>()
            .Where(clip => (clip.Mask is { } own && own.IsSegmentationMask()) || RegionFilterGraphBuilder.EnabledRegionEffects(clip).Count > 0)
            .ToList();
        if (clips.Count == 0)
        {
            return new Resolution(resolved, null, null);
        }

        IReadOnlyList<Guid> wanted = TimelineAssetReferences.SegmentationMaskStepResultIds(document);
        SegmentationRenderResolution resolution = registry.ResolveForRender(projectId, wanted);
        double? fps = document.Settings is { Rate: { Den: > 0 } rate } ? (double)rate.Num / rate.Den : null;
        foreach (MediaClip clip in clips)
        {
            List<ShapeMask> masks = [];
            if (clip.Mask is { } own && own.IsSegmentationMask())
            {
                masks.Add(own);
            }

            masks.AddRange(RegionFilterGraphBuilder.EnabledRegionEffects(clip).Select(effect => effect.Mask));
            foreach (ShapeMask mask in masks)
            {
                if (!mask.IsSegmentationMask())
                {
                    return Refuse(clip, "a region effect needs a segmentation mask");
                }

                if (mask.AnalysisStepResultId is not { } analysisId)
                {
                    return Refuse(clip, UnverifiedReason(analysisId: null, resolution));
                }

                if (!resolution.Facts.TryGetValue(analysisId, out var factsById))
                {
                    return Refuse(clip, UnverifiedReason(analysisId, resolution));
                }

                if (clip.Stabilize)
                {
                    return Refuse(clip, "a segmentation mask cannot be combined with stabilisation");
                }

                if (!assets.TryGetValue(clip.AssetRef, out LocalAsset? source) || source.Probe is null)
                {
                    return Refuse(clip, "its source was not resolved");
                }

                IReadOnlyList<string> trackIds = mask.TrackIds ?? [];
                if (trackIds.Count == 0)
                {
                    return Refuse(clip, "the mask names no track");
                }

                foreach (string trackId in trackIds)
                {
                    SegmentationMaskRef reference = new(analysisId, trackId);
                    if (!factsById.TryGetValue(trackId, out SegmentationTrackFacts? facts)
                        || !resolution.Files.TryGetValue(analysisId, out var filesById)
                        || !filesById.TryGetValue(trackId, out VerifiedMaskFile? file))
                    {
                        return Refuse(clip, $"the analysis has no track {trackId}");
                    }

                    if (SegmentationMaskBinding.Check(clip, fps, facts, source.Probe.AltersPixelsOnDecode) is { } unbound)
                    {
                        return Refuse(clip, unbound);
                    }

                    if (!resolved.TryGetValue(reference, out LocalSegmentationMask? local))
                    {
                        local = await SnapshotAsync(file, $"{analysisId:N}-{trackId}", snapshotDirectory, ct).ConfigureAwait(false);
                        if (local is null)
                        {
                            return Refuse(clip, $"track {trackId} could not be copied and re-hashed from its verified bytes");
                        }

                        resolved[reference] = local;
                    }

                    MediaProbeResult maskProbe = await probe(local.LocalPath, ct).ConfigureAwait(false);
                    if (maskProbe.Width != source.Probe.Width || maskProbe.Height != source.Probe.Height)
                    {
                        return Refuse(
                            clip,
                            $"track {trackId} is {maskProbe.Width}x{maskProbe.Height} but its source is {source.Probe.Width}x{source.Probe.Height}");
                    }
                }
            }
        }

        return new Resolution(resolved, null, null);
    }

    /// <summary>
    /// Copies a verified mask into the engine's scratch folder and hashes the bytes as they are written. The copy is
    /// the only path the renderer ever reads, so a swap in the project folder after the registry verified the file
    /// cannot reach ffprobe or ffmpeg. A copy whose hash does not equal the recorded SHA-256 is deleted and refused.
    /// </summary>
    internal static async Task<LocalSegmentationMask?> SnapshotAsync(
        VerifiedMaskFile file, string name, string directory, CancellationToken ct)
    {
        var extension = Path.GetExtension(file.LocalPath);
        if (extension.Length is < 2 or > 16 || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
        {
            extension = ".mask";
        }

        var destination = Path.Combine(directory, Path.GetFileName(name) + extension);
        try
        {
            Directory.CreateDirectory(directory);
            using var source = RegularFile.OpenRead(file.LocalPath);
            if (source is null)
            {
                return null;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                await target.FlushAsync(ct).ConfigureAwait(false);
            }

            var actual = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new LocalSegmentationMask(destination, actual);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        DeleteQuietly(destination);
        return null;
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string UnverifiedReason(Guid? analysisId, SegmentationRenderResolution resolution)
    {
        if (analysisId is not { } id)
        {
            return "the segmentation mask names no video analysis";
        }

        if (resolution.Unverified.Contains(id))
        {
            return $"the mask files of analysis {id} do not match the recorded SHA-256 or are missing";
        }

        if (resolution.Refused is { } refused && refused.TryGetValue(id, out var reason))
        {
            return $"analysis {id} is not registered: {reason}";
        }

        return $"analysis {id} is not registered";
    }

    private static Resolution Refuse(MediaClip clip, string reason) =>
        new(
            new Dictionary<SegmentationMaskRef, LocalSegmentationMask>(),
            LocalErrorCodes.SegmentationMaskUnverified,
            $"Segmentation mask on clip {clip.Id} cannot be verified: {reason}. Refusing to render the clip unmasked.");
}
