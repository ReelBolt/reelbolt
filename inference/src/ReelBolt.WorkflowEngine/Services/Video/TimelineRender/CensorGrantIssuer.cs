using System.Security.Cryptography;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The one hosted place that issues a run-timeline clearance grant: it builds the same canonical grant the engine
/// verifies (<see cref="CensorGrantEncoding"/>) and signs it with the P-256 key whose public half is pinned in the
/// engine. Null when no signing key is configured (the engine switch is off, or the deployment does not sign).
/// </summary>
public interface ICensorGrantIssuer
{
    bool CanSign { get; }

    CensorGrantIssued? Issue(
        EditTimeline document,
        long revision,
        CensorClearance clearance,
        bool textScreened,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        DateTimeOffset now);
}

/// <summary>
/// Signs grants with <c>ENGINE_GRANT_PRIVATE_KEY</c> (a base64 PKCS#8 P-256 private key). The same key pair's public
/// half is given to the engine as <c>ENGINE_GRANT_PUBLIC_KEY</c>; nothing about the key travels on the wire.
/// </summary>
public sealed class CensorGrantIssuer : ICensorGrantIssuer, IDisposable
{
    public const string PrivateKeyEnvironmentVariable = "ENGINE_GRANT_PRIVATE_KEY";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ECDsa? key;

    public CensorGrantIssuer()
        : this(Environment.GetEnvironmentVariable(PrivateKeyEnvironmentVariable))
    {
    }

    internal CensorGrantIssuer(string? base64PrivateKey)
    {
        if (string.IsNullOrWhiteSpace(base64PrivateKey))
        {
            return;
        }

        ECDsa candidate = ECDsa.Create();
        try
        {
            candidate.ImportPkcs8PrivateKey(Convert.FromBase64String(base64PrivateKey), out _);
            if (candidate.KeySize != 256)
            {
                throw new CryptographicException("not P-256");
            }

            key = candidate;
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            candidate.Dispose();
            throw new InvalidOperationException(
                $"{PrivateKeyEnvironmentVariable} must be a base64 PKCS#8 P-256 private key", e);
        }
    }

    public bool CanSign => key is not null;

    public CensorGrantIssued? Issue(
        EditTimeline document,
        long revision,
        CensorClearance clearance,
        bool textScreened,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(clearance);
        ArgumentNullException.ThrowIfNull(assets);
        if (key is null)
        {
            return null;
        }

        IReadOnlyList<CensorWindow> windows = clearance.Windows;
        IReadOnlyList<CensorRegion> regions = clearance.Regions;
        var grant = new CensorGrant(
            CensorGrantEncoding.Version,
            document.Id,
            CensorGrantEncoding.DocumentDigest(document),
            revision,
            clearance.CanvasWidth > 0 ? clearance.CanvasWidth : document.Settings.Width,
            clearance.CanvasHeight > 0 ? clearance.CanvasHeight : document.Settings.Height,
            windows,
            CensorGrantEncoding.WindowsDigest(windows),
            regions,
            CensorGrantEncoding.RegionsDigest(regions),
            assets.ToDictionary(
                asset => CensorGrantEncoding.AssetKey(asset.Key),
                asset => CensorGrantEncoding.FileDigest(asset.Value.LocalPath)),
            textScreened,
            now.AddSeconds(-30),
            now + Lifetime,
            Guid.NewGuid().ToString("N"),
            CensorGrantEncoding.RenderScope);
        string signature;
        lock (key)
        {
            signature = Convert.ToBase64String(
                key.SignData(CensorGrantEncoding.Encode(grant), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }

        return new CensorGrantIssued(grant, signature);
    }

    public void Dispose() => key?.Dispose();
}
