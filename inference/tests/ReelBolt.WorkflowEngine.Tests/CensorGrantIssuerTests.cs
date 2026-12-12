using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The one hosted signer: it builds the canonical grant from the guard's clearance and signs it with the P-256 key
/// whose public half the engine pins, and the engine's verifier mints the same clearance back.
/// </summary>
public sealed class CensorGrantIssuerTests
{
    [Fact]
    public void The_hosted_issuer_signs_a_grant_the_engine_verifies()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issuer = new CensorGrantIssuer(Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        issuer.CanSign.Should().BeTrue();

        Guid projectId = Guid.NewGuid();
        EditTimeline document = new(
            Guid.NewGuid(),
            projectId,
            "doc",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [],
            []);
        string directory = Directory.CreateTempSubdirectory("grant-issuer-").FullName;
        try
        {
            string path = Path.Combine(directory, "clip.mp4");
            File.WriteAllBytes(path, [4, 3, 2, 1]);
            var reference = new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
            var assets = new Dictionary<AssetRef, LocalAsset>
            {
                [reference] = new(path, "clip|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
            };
            IReadOnlyList<CensorWindow> windows = [new(0, 0.2, 0.9)];
            IReadOnlyList<CensorRegion> regions =
                [new(0, 0.2, 0.9, "blur", 0.1, 30, 1, [new CensorBox(0.5, 0.1, 0.1, 0.4, 0.1, 0.1, 0.4, 0.4, 0.4)])];
            CensorClearance clearance = CensorClearance.Issue.For(document.Id, 3, windows, regions, 320, 180);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            CensorGrantIssued issued = issuer.Issue(document, 3, clearance, textScreened: true, assets, now)!;

            issued.Grant.DocumentId.Should().Be(document.Id);
            issued.Grant.Revision.Should().Be(3);
            issued.Grant.Windows.Should().BeEquivalentTo(windows);
            issued.Grant.Regions.Should().BeEquivalentTo(regions);
            issued.Grant.TextScreened.Should().BeTrue();
            CensorClearance verified = CensorGrantVerifier.Verify(
                issued.Grant, issued.Signature, key.ExportSubjectPublicKeyInfo(), document, 3, assets, new CensorGrantNonceCache(), now);
            verified.DocumentId.Should().Be(clearance.DocumentId);
            verified.Windows.Should().BeEquivalentTo(clearance.Windows);
            verified.Regions.Should().BeEquivalentTo(clearance.Regions);
            verified.CanvasWidth.Should().Be(clearance.CanvasWidth);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void An_issuer_without_a_key_signs_nothing()
    {
        var issuer = new CensorGrantIssuer(null);
        issuer.CanSign.Should().BeFalse();
    }

    [Fact]
    public void An_uncensored_clearance_gets_an_empty_grant()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issuer = new CensorGrantIssuer(Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        EditTimeline document = new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "doc",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [],
            []);
        var assets = new Dictionary<AssetRef, LocalAsset>();
        CensorClearance clearance = CensorClearance.Issue.For(document.Id, 0, [], [], 0, 0);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        CensorGrantIssued issued = issuer.Issue(document, 0, clearance, textScreened: false, assets, now)!;

        issued.Grant.Windows.Should().BeEmpty();
        issued.Grant.Regions.Should().BeEmpty();
        CensorClearance verified = CensorGrantVerifier.Verify(
            issued.Grant, issued.Signature, key.ExportSubjectPublicKeyInfo(), document, 0, assets, new CensorGrantNonceCache(), now);
        verified.Censored.Should().BeFalse();
    }


    [Fact]
    public void A_plan_canvas_that_differs_from_the_document_still_verifies()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issuer = new CensorGrantIssuer(Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        EditTimeline document = new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "doc",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [],
            []);
        var assets = new Dictionary<AssetRef, LocalAsset>();
        CensorClearance clearance = CensorClearance.Issue.For(document.Id, 0, [], [], 1920, 1080);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        CensorGrantIssued issued = issuer.Issue(document, 0, clearance, textScreened: false, assets, now)!;
        CensorClearance verified = CensorGrantVerifier.Verify(
            issued.Grant, issued.Signature, key.ExportSubjectPublicKeyInfo(), document, 0, assets, new CensorGrantNonceCache(), now);

        verified.CanvasWidth.Should().Be(1920, "the plan canvas is signed and minted as it was measured");
        verified.CanvasHeight.Should().Be(1080);
    }

}
