using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class CensorClearanceMintingTests
{
    private static readonly string[] Minters =
    [
        "ReelBolt.Engine.Core/Workflows/RunTimeline/CensorGrant.cs",
        "ReelBolt.Shared/Workflows/RunTimeline/RunTimelineCensorGuard.cs",
    ];

    private static readonly string[] FixtureMinters =
    [
        "../tests/ReelBolt.WorkflowEngine.Tests/CensorGrantIssuerTests.cs",
    ];

    private static readonly Regex Construction = new(@"new\s+CensorClearance\s*\(|\bIssue\s*\.\s*For\b|CensorClearance\s*\.\s*Issue\b", RegexOptions.Compiled);

    [Theory]
    [InlineData("new CensorClearance(id, 0, [])", true)]
    [InlineData("return Issue.For(document.Id, 0, []);", true)]
    [InlineData("Func<Guid, long, IReadOnlyList<CensorWindow>, CensorClearance> mint = CensorClearance.Issue.For;", true)]
    [InlineData("var mint = Issue . For;", true)]
    [InlineData("var other = Issue.Forward;", false)]
    [InlineData("var other = Reissue.Format;", false)]
    public void The_scan_pattern_flags_every_way_to_reach_the_factory(string source, bool flagged)
    {
        Construction.IsMatch(source).Should().Be(flagged);
    }

    private static string InferenceDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "inference", "ReelBolt.sln")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("the test runs inside the repository");
        return Path.Combine(dir!, "inference");
    }

    private static IEnumerable<string> SourceFiles() =>
        new[] { "src", "tests" }
            .SelectMany(root => Directory.EnumerateFiles(Path.Combine(InferenceDir(), root), "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                && !path.EndsWith(nameof(CensorClearanceMintingTests) + ".cs", StringComparison.Ordinal));

    private static string WithoutComments(string source) =>
        string.Join('\n', source.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static int CallCount(string source) =>
        Regex.Matches(source, @"\bIssue\s*\.\s*For\s*\(", RegexOptions.Compiled).Count;

    private static string Relative(string path) =>
        Path.GetRelativePath(Path.Combine(InferenceDir(), "src"), path).Replace('\\', '/');

    [Fact]
    public void Only_the_guard_and_the_grant_verifier_make_a_clearance()
    {
        List<string> offenders = [];
        List<string> minters = [];
        List<string> fixtures = [];
        Dictionary<string, int> calls = new(StringComparer.Ordinal);
        foreach (string path in SourceFiles())
        {
            string source = WithoutComments(File.ReadAllText(path));
            if (!Construction.IsMatch(source))
                continue;
            string relative = Relative(path);
            if (Minters.Contains(relative, StringComparer.Ordinal))
            {
                minters.Add(relative);
                calls[relative] = CallCount(source);
            }
            else if (FixtureMinters.Contains(relative, StringComparer.Ordinal))
            {
                fixtures.Add(relative);
            }
            else
            {
                offenders.Add(relative);
            }
        }

        offenders.Should().BeEmpty("only the guard and the verified grant may make a clearance in production");
        fixtures.Should().BeEquivalentTo(FixtureMinters, "the listed test fixtures build a clearance directly");
        minters.Should().BeEquivalentTo(Minters, "the scan must actually find the three legitimate minting sites");
        calls.Should().HaveCount(Minters.Length);
        calls["ReelBolt.Engine.Core/Workflows/RunTimeline/CensorGrant.cs"].Should().Be(1, "the grant verifier mints exactly once");
        calls["ReelBolt.Shared/Workflows/RunTimeline/RunTimelineCensorGuard.cs"].Should().Be(4, "the guard mints once on each of its four decision branches");
    }

    [Fact]
    public void The_constructor_is_private_and_the_factory_is_internal()
    {
        ConstructorInfo[] constructors = typeof(CensorClearance).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        constructors.Should().NotBeEmpty();
        constructors.Should().OnlyContain(c => c.IsPrivate);
        Type issue = typeof(CensorClearance).GetNestedType("Issue", BindingFlags.NonPublic)!;
        issue.Should().NotBeNull();
        issue.IsNestedAssembly.Should().BeTrue();
    }
    [Fact]
    public void The_verified_grant_mints_the_hosted_clearance()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Guid projectId = Guid.NewGuid();
        EditTimeline document = new(
            Guid.NewGuid(),
            projectId,
            "doc",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [],
            []);
        string directory = Directory.CreateTempSubdirectory("grant-parity-").FullName;
        try
        {
            string path = Path.Combine(directory, "clip.mp4");
            File.WriteAllBytes(path, [9, 8, 7, 6]);
            var reference = new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
            var assets = new Dictionary<AssetRef, LocalAsset>
            {
                [reference] = new(path, "clip|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
            };
            IReadOnlyList<CensorWindow> windows = [new(0, 0.2, 0.9)];
            IReadOnlyList<CensorRegion> regions =
                [new(0, 0.2, 0.9, "blur", 0.1, 30, 1, [new CensorBox(0.5, 0.1, 0.1, 0.4, 0.1, 0.1, 0.4, 0.4, 0.4)])];
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var grant = new CensorGrant(
                CensorGrantEncoding.Version,
                document.Id,
                CensorGrantEncoding.DocumentDigest(document),
                0,
                document.Settings.Width,
                document.Settings.Height,
                windows,
                CensorGrantEncoding.WindowsDigest(windows),
                regions,
                CensorGrantEncoding.RegionsDigest(regions),
                new Dictionary<string, string> { [CensorGrantEncoding.AssetKey(reference)] = CensorGrantEncoding.FileDigest(path) },
                TextScreened: true,
                now.AddMinutes(-1),
                now.AddMinutes(5),
                Guid.NewGuid().ToString("N"),
                CensorGrantEncoding.RenderScope);
            string signature = Convert.ToBase64String(
                key.SignData(CensorGrantEncoding.Encode(grant), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

            CensorClearance verified = CensorGrantVerifier.Verify(
                grant, signature, key.ExportSubjectPublicKeyInfo(), document, 0, assets, new CensorGrantNonceCache(), now);
            CensorClearance hosted = CensorClearance.Issue.For(
                document.Id, 0, windows, regions, document.Settings.Width, document.Settings.Height);

            verified.DocumentId.Should().Be(hosted.DocumentId);
            verified.Revision.Should().Be(hosted.Revision);
            verified.Windows.Should().BeEquivalentTo(hosted.Windows);
            verified.Regions.Should().BeEquivalentTo(hosted.Regions);
            verified.CanvasWidth.Should().Be(hosted.CanvasWidth);
            verified.CanvasHeight.Should().Be(hosted.CanvasHeight);
            verified.Censored.Should().Be(hosted.Censored);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
