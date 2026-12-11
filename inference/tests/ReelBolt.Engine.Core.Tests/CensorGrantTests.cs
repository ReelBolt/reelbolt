using System.Security.Cryptography;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.Engine.Core.Tests;

/// <summary>
/// The signed clearance grant: one canonical encoding, strict P-256 verification, and the minting path that
/// produces exactly the clearance the hosted guard would. A refusal names its reason; nothing is skipped.
/// </summary>
public sealed class CensorGrantTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class Key : IDisposable
    {
        public ECDsa Ecdsa { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public byte[] PublicKey => Ecdsa.ExportSubjectPublicKeyInfo();

        public string Sign(byte[] data) =>
            Convert.ToBase64String(Ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        public void Dispose() => Ecdsa.Dispose();
    }

    private static EditTimeline Document() => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "doc",
        new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
        [],
        []);

    private static (IReadOnlyDictionary<AssetRef, LocalAsset> Assets, string Directory) Assets()
    {
        string directory = Directory.CreateTempSubdirectory("censor-grant-").FullName;
        string path = Path.Combine(directory, "clip.mp4");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);
        var reference = new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        return (new Dictionary<AssetRef, LocalAsset>
        {
            [reference] = new(path, "clip|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
        }, directory);
    }

    private static IReadOnlyList<CensorWindow> Windows() => [new(0, 0.2, 0.9)];

    private static IReadOnlyList<CensorRegion> Regions() =>
        [new(0, 0.2, 0.9, "blur", 0.1, 30, 1, [new CensorBox(0.5, 0.1, 0.1, 0.4, 0.1, 0.1, 0.4, 0.4, 0.4)])];

    private static CensorGrant Grant(
        EditTimeline document,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? expiresAt = null,
        IReadOnlyList<CensorWindow>? windows = null,
        IReadOnlyList<CensorRegion>? regions = null)
    {
        IReadOnlyList<CensorWindow> windowList = windows ?? Windows();
        IReadOnlyList<CensorRegion> regionList = regions ?? Regions();
        return new CensorGrant(
            CensorGrantEncoding.Version,
            document.Id,
            CensorGrantEncoding.DocumentDigest(document),
            0,
            document.Settings.Width,
            document.Settings.Height,
            windowList,
            CensorGrantEncoding.WindowsDigest(windowList),
            regionList,
            CensorGrantEncoding.RegionsDigest(regionList),
            assets.ToDictionary(
                a => CensorGrantEncoding.AssetKey(a.Key),
                a => CensorGrantEncoding.FileDigest(a.Value.LocalPath)),
            TextScreened: false,
            notBefore ?? Now.AddMinutes(-1),
            expiresAt ?? Now.AddMinutes(5),
            $"nonce-{Guid.NewGuid():D}",
            CensorGrantEncoding.RenderScope);
    }

    private static CensorClearance Verify(
        CensorGrant grant,
        string signature,
        byte[] publicKey,
        EditTimeline document,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        ICensorGrantNonceCache? nonces = null,
        DateTimeOffset? now = null) =>
        CensorGrantVerifier.Verify(
            grant, signature, publicKey, document, 0, assets, nonces ?? new CensorGrantNonceCache(), now ?? Now);

    private static string Refusal(CensorGrant grant, string signature, byte[] publicKey, EditTimeline document, IReadOnlyDictionary<AssetRef, LocalAsset> assets, ICensorGrantNonceCache? nonces = null, DateTimeOffset? now = null)
    {
        Func<CensorClearance> act = () => Verify(grant, signature, publicKey, document, assets, nonces, now);
        return act.Should().Throw<CensorGrantException>().Which.Reason;
    }

    [Fact]
    public void A_valid_grant_mints_the_clearance_it_carries()
    {
        using var key = new Key();
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant grant = Grant(document, assets);
            CensorClearance clearance = Verify(grant, key.Sign(CensorGrantEncoding.Encode(grant)), key.PublicKey, document, assets);

            clearance.DocumentId.Should().Be(document.Id);
            clearance.Revision.Should().Be(0);
            clearance.Windows.Should().BeEquivalentTo(Windows());
            clearance.Regions.Should().BeEquivalentTo(Regions());
            clearance.CanvasWidth.Should().Be(320);
            clearance.CanvasHeight.Should().Be(180);
            clearance.Censored.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void The_encoding_is_deterministic_and_every_field_changes_it()
    {
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant grant = Grant(document, assets);
            CensorGrantEncoding.Encode(grant).Should().Equal(CensorGrantEncoding.Encode(grant));
            CensorGrantEncoding.Encode(grant).Should().NotEqual(CensorGrantEncoding.Encode(grant with { Nonce = grant.Nonce + "x" }));
            CensorGrantEncoding.Encode(grant).Should().NotEqual(CensorGrantEncoding.Encode(grant with { Revision = 1 }));
            CensorGrantEncoding.Encode(grant).Should().NotEqual(CensorGrantEncoding.Encode(grant with { TextScreened = true }));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A_forged_signature_or_the_wrong_key_is_refused()
    {
        using var key = new Key();
        using var other = new Key();
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant grant = Grant(document, assets);
            Refusal(grant, Convert.ToBase64String([1, 2, 3]), key.PublicKey, document, assets).Should().Be("signature");
            Refusal(grant, key.Sign(CensorGrantEncoding.Encode(grant)), other.PublicKey, document, assets).Should().Be("signature");
            Refusal(grant, "not base64", key.PublicKey, document, assets).Should().Be("signature");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Expiry_and_validity_window_are_enforced()
    {
        using var key = new Key();
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant expired = Grant(document, assets, notBefore: Now.AddMinutes(-10), expiresAt: Now.AddMinutes(-1));
            Refusal(expired, key.Sign(CensorGrantEncoding.Encode(expired)), key.PublicKey, document, assets).Should().Be("expired");

            CensorGrant early = Grant(document, assets, notBefore: Now.AddMinutes(5), expiresAt: Now.AddMinutes(10));
            Refusal(early, key.Sign(CensorGrantEncoding.Encode(early)), key.PublicKey, document, assets).Should().Be("not_yet_valid");

            CensorGrant longLived = Grant(document, assets, notBefore: Now, expiresAt: Now.AddMinutes(11));
            Refusal(longLived, key.Sign(CensorGrantEncoding.Encode(longLived)), key.PublicKey, document, assets).Should().Be("window");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Every_binding_digest_and_field_is_checked()
    {
        using var key = new Key();
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant grant = Grant(document, assets);

            CensorGrant wrongDocument = grant with { DocumentDigest = new string('a', 64) };
            Refusal(wrongDocument, key.Sign(CensorGrantEncoding.Encode(wrongDocument)), key.PublicKey, document, assets).Should().Be("document_digest");

            CensorGrant wrongWindows = grant with { WindowsDigest = new string('b', 64) };
            Refusal(wrongWindows, key.Sign(CensorGrantEncoding.Encode(wrongWindows)), key.PublicKey, document, assets).Should().Be("window_digest");

            CensorGrant wrongRegions = grant with { RegionsDigest = new string('c', 64) };
            Refusal(wrongRegions, key.Sign(CensorGrantEncoding.Encode(wrongRegions)), key.PublicKey, document, assets).Should().Be("region_digest");

            CensorGrant tinyCanvas = grant with { CanvasWidth = 15 };
            Refusal(tinyCanvas, key.Sign(CensorGrantEncoding.Encode(tinyCanvas)), key.PublicKey, document, assets).Should().Be("format");

            CensorGrant hugeCanvas = grant with { CanvasHeight = 8193 };
            Refusal(hugeCanvas, key.Sign(CensorGrantEncoding.Encode(hugeCanvas)), key.PublicKey, document, assets).Should().Be("format");

            CensorGrant planCanvas = grant with { CanvasWidth = 1920, CanvasHeight = 1080 };
            CensorClearance planCleared = Verify(
                planCanvas, key.Sign(CensorGrantEncoding.Encode(planCanvas)), key.PublicKey, document, assets);
            planCleared.CanvasWidth.Should().Be(1920, "the grant's canvas is the censor plan canvas, signed but not forced to the document's settings");

            CensorGrant wrongId = grant with { DocumentId = Guid.NewGuid() };
            Refusal(wrongId, key.Sign(CensorGrantEncoding.Encode(wrongId)), key.PublicKey, document, assets).Should().Be("document_id");

            CensorGrant wrongRevision = grant with { Revision = 7 };
            Refusal(wrongRevision, key.Sign(CensorGrantEncoding.Encode(wrongRevision)), key.PublicKey, document, assets).Should().Be("revision");

            CensorGrant wrongVersion = grant with { Version = 2 };
            Refusal(wrongVersion, key.Sign(CensorGrantEncoding.Encode(wrongVersion)), key.PublicKey, document, assets).Should().Be("version");

            CensorGrant wrongScope = grant with { Scope = "other" };
            Refusal(wrongScope, key.Sign(CensorGrantEncoding.Encode(wrongScope)), key.PublicKey, document, assets).Should().Be("scope");

            var assetKey = CensorGrantEncoding.AssetKey(assets.Keys.Single());
            CensorGrant wrongAsset = grant with
            {
                AssetDigests = new Dictionary<string, string> { [assetKey] = new string('d', 64) },
            };
            Refusal(wrongAsset, key.Sign(CensorGrantEncoding.Encode(wrongAsset)), key.PublicKey, document, assets).Should().Be("asset_digest");

            CensorGrant missingAsset = grant with { AssetDigests = new Dictionary<string, string>() };
            Refusal(missingAsset, key.Sign(CensorGrantEncoding.Encode(missingAsset)), key.PublicKey, document, assets).Should().Be("asset_digest");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A_grant_missing_a_required_field_is_a_format_refusal()
    {
        using var key = new Key();
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant grant = Grant(document, assets) with { Windows = null! };
            Refusal(grant, "x", key.PublicKey, document, assets).Should().Be("format");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A_grant_with_a_null_nested_value_is_a_format_refusal()
    {
        using var key = new Key();
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant windows = Grant(document, assets) with { Windows = [null!] };
            Refusal(windows, "x", key.PublicKey, document, assets).Should().Be("format");

            var assetKey = CensorGrantEncoding.AssetKey(assets.Keys.Single());
            CensorRegion styleless = Regions()[0] with { Style = null! };
            CensorGrant style = Grant(document, assets) with { Regions = [styleless] };
            Refusal(style, "x", key.PublicKey, document, assets).Should().Be("format");

            CensorGrant asset = Grant(document, assets) with
            {
                AssetDigests = new Dictionary<string, string> { [assetKey] = null! },
            };
            Refusal(asset, "x", key.PublicKey, document, assets).Should().Be("format");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A_grant_is_honoured_once()
    {
        using var key = new Key();
        EditTimeline document = Document();
        (var assets, string directory) = Assets();
        try
        {
            CensorGrant grant = Grant(document, assets);
            string signature = key.Sign(CensorGrantEncoding.Encode(grant));
            var nonces = new CensorGrantNonceCache();
            Verify(grant, signature, key.PublicKey, document, assets, nonces);
            Refusal(grant, signature, key.PublicKey, document, assets, nonces).Should().Be("replay");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
