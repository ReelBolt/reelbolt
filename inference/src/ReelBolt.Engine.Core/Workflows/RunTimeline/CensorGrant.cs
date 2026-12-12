using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The host's signed statement that it settled censoring for one run timeline before the engine renders
/// it (docs/engine-binary.md, "Censoring a run timeline"). It names the document, its revision and canvas,
/// the censor windows and regions (and their digests), every asset's content hash, the text-screening
/// claim, and a bounded validity window and nonce. It is signed with ECDSA P-256 over
/// <see cref="CensorGrantEncoding.Encode"/>; the engine verifies it and then asks the one clearance
/// factory to mint.
/// </summary>
public sealed record CensorGrant(
    int Version,
    Guid DocumentId,
    string DocumentDigest,
    long Revision,
    int CanvasWidth,
    int CanvasHeight,
    IReadOnlyList<CensorWindow> Windows,
    string WindowsDigest,
    IReadOnlyList<CensorRegion> Regions,
    string RegionsDigest,
    IReadOnlyDictionary<string, string> AssetDigests,
    bool TextScreened,
    DateTimeOffset NotBefore,
    DateTimeOffset ExpiresAt,
    string Nonce,
    string Scope);

/// <summary>A grant with the signature that travels with it: the hosted issuer's output and the engine wire's input.</summary>
public sealed record CensorGrantIssued(CensorGrant Grant, string Signature);

/// <summary>
/// The canonical grant encoding and its digests. Every field is length-prefixed in a fixed order; no JSON is
/// signed. The grant's canvas is the CENSOR PLAN canvas the carried region boxes are measured on; it is signed
/// and bounded, but it need not equal the document's settings (a run's encode canvas can differ from its head
/// document). The document itself is bound by its digest.
/// </summary>
public static class CensorGrantEncoding
{
    public const string Domain = "reelbolt-censor-grant-v1";
    public const string RenderScope = "render";
    public const int Version = 1;
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(10);

    public static byte[] Encode(CensorGrant grant)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            WriteString(writer, Domain);
            writer.Write(grant.Version);
            writer.Write(grant.DocumentId.ToByteArray());
            WriteString(writer, grant.DocumentDigest);
            writer.Write(grant.Revision);
            writer.Write(grant.CanvasWidth);
            writer.Write(grant.CanvasHeight);
            writer.Write(grant.TextScreened);
            writer.Write(grant.NotBefore.ToUnixTimeMilliseconds());
            writer.Write(grant.ExpiresAt.ToUnixTimeMilliseconds());
            WriteString(writer, grant.Nonce);
            WriteString(writer, grant.Scope);
            WriteWindows(writer, grant.Windows);
            WriteString(writer, grant.WindowsDigest);
            WriteRegions(writer, grant.Regions);
            WriteString(writer, grant.RegionsDigest);
            writer.Write(grant.AssetDigests.Count);
            foreach (var (key, digest) in grant.AssetDigests.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                WriteString(writer, key);
                WriteString(writer, digest);
            }
        }

        return stream.ToArray();
    }

    public static string DocumentDigest(EditTimeline document) =>
        Hex(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(document, EditTimelineJson.Options)));

    public static string WindowsDigest(IReadOnlyList<CensorWindow> windows)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            WriteWindows(writer, windows);
        }

        return Hex(SHA256.HashData(stream.ToArray()));
    }

    public static string RegionsDigest(IReadOnlyList<CensorRegion> regions)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            WriteRegions(writer, regions);
        }

        return Hex(SHA256.HashData(stream.ToArray()));
    }

    public static string FileDigest(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Hex(SHA256.HashData(stream));
    }

    public static string AssetKey(AssetRef asset) => asset.Kind switch
    {
        AssetRefKind.ProjectFile when asset.ProjectFileId is { } id => $"projectFile:{id:D}",
        AssetRefKind.StepResult when asset.StepResultId is { } id => $"stepResult:{id:D}",
        _ => throw new ArgumentOutOfRangeException(nameof(asset), "an asset ref needs a project file id or a step result id"),
    };

    private static void WriteWindows(BinaryWriter writer, IReadOnlyList<CensorWindow> windows)
    {
        writer.Write(windows.Count);
        foreach (CensorWindow window in windows)
        {
            writer.Write(window.SourceIndex);
            writer.Write(window.StartSec);
            writer.Write(window.EndSec);
        }
    }

    private static void WriteRegions(BinaryWriter writer, IReadOnlyList<CensorRegion> regions)
    {
        writer.Write(regions.Count);
        foreach (CensorRegion region in regions)
        {
            writer.Write(region.SourceIndex);
            writer.Write(region.StartSec);
            writer.Write(region.EndSec);
            WriteString(writer, region.Style);
            writer.Write(region.Padding);
            writer.Write(region.FpsNum);
            writer.Write(region.FpsDen);
            writer.Write(region.Boxes.Count);
            foreach (CensorBox box in region.Boxes)
            {
                writer.Write(box.TimeSec);
                writer.Write(box.X0);
                writer.Write(box.Y0);
                writer.Write(box.X1);
                writer.Write(box.Y1);
                writer.Write(box.X2);
                writer.Write(box.Y2);
                writer.Write(box.X3);
                writer.Write(box.Y3);
            }
        }
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}

/// <summary>Why a grant was refused. <see cref="Reason"/> is the short machine word; <see cref="Message"/> is the plain sentence.</summary>
public sealed class CensorGrantException(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>One nonce is honoured once. The engine keeps one for its life; a replay is refused.</summary>
public interface ICensorGrantNonceCache
{
    bool TryRedeem(string nonce, DateTimeOffset expiresAt, DateTimeOffset now);
}

/// <summary>An in-memory <see cref="ICensorGrantNonceCache"/>; entries are dropped once their grant has expired.</summary>
public sealed class CensorGrantNonceCache : ICensorGrantNonceCache
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> used = new(StringComparer.Ordinal);

    public bool TryRedeem(string nonce, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        foreach (var (key, expiry) in used)
        {
            if (expiry <= now)
            {
                used.TryRemove(key, out _);
            }
        }

        return used.TryAdd(nonce, expiresAt);
    }
}

/// <summary>
/// Verifies a grant (ECDSA P-256 over SHA-256, a fixed 64-byte P1363 signature) and, only when it is valid,
/// asks the one clearance factory to mint. This is one of the TWO allowed callers of
/// <see cref="CensorClearance.Issue.For"/> (pinned by path in the minting test), not a second minting site:
/// the guard still owns the decision, the grant only lets the engine believe it.
/// </summary>
public static class CensorGrantVerifier
{
    public static CensorClearance Verify(
        CensorGrant grant,
        string signatureBase64,
        ReadOnlySpan<byte> publicKey,
        EditTimeline document,
        long revision,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        ICensorGrantNonceCache nonces,
        DateTimeOffset now,
        TimeSpan? allowedSkew = null)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.DocumentDigest is null || grant.WindowsDigest is null || grant.RegionsDigest is null
            || grant.Windows is null || grant.Regions is null || grant.AssetDigests is null
            || grant.Nonce is null || grant.Scope is null
            || grant.Windows.Any(window => window is null)
            || grant.Regions.Any(region => region is null || region.Style is null || region.Boxes is null || region.Boxes.Any(box => box is null))
            || grant.AssetDigests.Any(asset => asset.Key is null || asset.Value is null))
        {
            throw new CensorGrantException("format", "the grant is missing a required field");
        }

        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(nonces);

        using ECDsa ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        }
        catch (CryptographicException)
        {
            throw new CensorGrantException("key", "the engine's pinned grant key is not a P-256 public key");
        }

        if (ecdsa.KeySize != 256)
        {
            throw new CensorGrantException("key", "the engine's pinned grant key is not P-256");
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureBase64);
        }
        catch (FormatException)
        {
            throw new CensorGrantException("signature", "the grant signature is not base64");
        }

        if (!ecdsa.VerifyData(
                CensorGrantEncoding.Encode(grant), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        {
            throw new CensorGrantException("signature", "the grant signature does not match its content");
        }

        if (grant.Version != CensorGrantEncoding.Version)
        {
            throw new CensorGrantException("version", $"the grant speaks version {grant.Version}; this engine speaks {CensorGrantEncoding.Version}");
        }

        if (!string.Equals(grant.Scope, CensorGrantEncoding.RenderScope, StringComparison.Ordinal))
        {
            throw new CensorGrantException("scope", "the grant was not made for a render");
        }

        TimeSpan skew = allowedSkew ?? TimeSpan.FromSeconds(60);
        if (grant.NotBefore > now + skew)
        {
            throw new CensorGrantException("not_yet_valid", "the grant is not valid yet");
        }

        if (grant.ExpiresAt <= now)
        {
            throw new CensorGrantException("expired", "the grant has expired");
        }

        if (grant.ExpiresAt - grant.NotBefore > CensorGrantEncoding.MaxLifetime)
        {
            throw new CensorGrantException("window", "the grant's validity window is longer than ten minutes");
        }

        if (grant.DocumentId != document.Id)
        {
            throw new CensorGrantException("document_id", "the grant was made for another document");
        }

        if (!string.Equals(grant.DocumentDigest, CensorGrantEncoding.DocumentDigest(document), StringComparison.Ordinal))
        {
            throw new CensorGrantException("document_digest", "the document is not the one the grant cleared");
        }

        if (grant.Revision != revision)
        {
            throw new CensorGrantException("revision", "the grant was made for another revision");
        }

        if (grant.CanvasWidth is < 16 or > 8192 || grant.CanvasHeight is < 16 or > 8192)
        {
            throw new CensorGrantException("format", "the grant's censor plan canvas must be between 16 and 8192 pixels a side");
        }

        if (!string.Equals(grant.WindowsDigest, CensorGrantEncoding.WindowsDigest(grant.Windows), StringComparison.Ordinal))
        {
            throw new CensorGrantException("window_digest", "the grant's censor windows do not match their digest");
        }

        if (!string.Equals(grant.RegionsDigest, CensorGrantEncoding.RegionsDigest(grant.Regions), StringComparison.Ordinal))
        {
            throw new CensorGrantException("region_digest", "the grant's censor regions do not match their digest");
        }

        foreach (var (asset, local) in assets)
        {
            string key = CensorGrantEncoding.AssetKey(asset);
            if (!grant.AssetDigests.TryGetValue(key, out string? expected))
            {
                throw new CensorGrantException("asset_digest", $"the grant does not carry the digest of {key}");
            }

            if (!string.Equals(expected, CensorGrantEncoding.FileDigest(local.LocalPath), StringComparison.Ordinal))
            {
                throw new CensorGrantException("asset_digest", $"the file behind {key} is not the one the grant cleared");
            }
        }

        if (!nonces.TryRedeem(grant.Nonce, grant.ExpiresAt, now))
        {
            throw new CensorGrantException("replay", "the grant was already used");
        }

        return CensorClearance.Issue.For(
            grant.DocumentId, grant.Revision, grant.Windows, grant.Regions, grant.CanvasWidth, grant.CanvasHeight);
    }
}
