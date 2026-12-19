#nullable enable
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Outputs;

public sealed class CutpointsCloudReaderTests : IDisposable
{
    private readonly InferenceApiDbContext _db;
    private readonly Guid _org;
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Project _project;
    private readonly ProjectFile _file;
    private readonly IProjectAccessService _access;

    public CutpointsCloudReaderTests()
    {
        _db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase("cutpoints-reader-" + Guid.NewGuid())
            .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        _org = TestTenancy.OrgOf(_owner);
        _project = new() { Id = Guid.NewGuid(), Name = "P", OwnerId = _owner, OrganizationId = _org, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.Projects.Add(_project);
        _file = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = _project.Id,
            OriginalFileName = "talk.mp4",
            MimeType = "video/mp4",
            StorageKey = $"projects/{_project.Id}/userFiles/talk.mp4",
            StorageBucket = "b",
            SizeBytes = 10,
            CsamStatus = CsamScanStatus.Clean,
        };
        _db.ProjectFiles.Add(_file);
        _db.MediaDerivatives.Add(new MediaDerivative
        {
            Id = Guid.NewGuid(),
            ProjectId = _project.Id,
            SourceProjectFileId = _file.Id,
            SourceKind = MediaSourceKind.ProjectFile,
            SourceStorageKey = _file.StorageKey,
            CacheKey = Guid.NewGuid().ToString("N"),
            Kind = MediaDerivativeKind.Thumbnail,
            StorageKey = "x",
            StorageBucket = "b",
            SourceProbeJson = new MediaSourceProbe(10, 25, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson(),
        });
        _db.SaveChanges();
        Mock<ICurrentUser> user = new();
        user.SetupGet(u => u.UserId).Returns(_owner);
        user.SetupGet(u => u.OrganizationId).Returns(_org);
        user.SetupGet(u => u.OrgRole).Returns(OrganizationRole.Owner);
        user.SetupGet(u => u.Email).Returns("owner@example.com");
        user.SetupGet(u => u.IsAuthenticated).Returns(true);
        user.SetupGet(u => u.EmailVerified).Returns(true);
        _access = TestTenancy.Access(_db, user.Object);
    }

    public void Dispose() => _db.Dispose();

    private static string Stored() => JsonSerializer.Serialize(
        new CutPointResult(
            CutPointFormat.Version,
            "0123456789abcdef",
            10,
            25,
            [new CutPointInputState("acoustics", "ready"), new CutPointInputState("transcript", "notMeasured", "speech was not measured")],
            [
                new CutPointCandidate("c1", 2.5, 62, 0.912, "clean", "both", new CutPointReasons(WidthMs: 420, DipDb: 21.5, SentenceEnd: true), ["word:0123456789abcdef:w3"]),
                new CutPointCandidate("c2", 6, 150, 0.31, "usable", "picture", new CutPointReasons(ShotBoundary: true, TransitionType: "cut"), []),
                new CutPointCandidate("c3", 8, 200, 0.2, "risky", "audio", new CutPointReasons(BeatOffsetMs: 40), []),
            ],
            [new CutPointNoCut(1, 2.2, "word", "audio", 0.9, 3), new CutPointNoCut(5, 5.8, "transition:dissolve", "picture", 0.8)],
            new CutPointCounts(1, 1, 1, 2, 1.9, 0.19, 0),
            ["transcript notMeasured: speech was not measured"]),
        CutPointFormat.Json);

    private const string GoldenWindow =
        "[{\"entry\":\"inputs\",\"mediaKey\":\"0123456789abcdef\",\"durationSec\":10,\"fps\":25,\"inputs\":[{\"name\":\"acoustics\",\"state\":\"ready\"},{\"name\":\"transcript\",\"state\":\"notMeasured\",\"note\":\"speech was not measured\"}],\"counts\":{\"clean\":1,\"usable\":1,\"risky\":1,\"noCutRanges\":2,\"noCutSec\":1.9,\"noCutShare\":0.19,\"suppressedInsideNoCut\":0},\"notes\":[\"transcript notMeasured: speech was not measured\"]},"
        + "{\"entry\":\"noCut\",\"startSec\":5,\"endSec\":5.8,\"reason\":\"transition:dissolve\",\"scope\":\"picture\",\"sure\":0.8},"
        + "{\"entry\":\"cut\",\"id\":\"c2\",\"timeSec\":6,\"frame\":150,\"score\":0.31,\"grade\":\"usable\",\"sides\":\"picture\",\"reasons\":{\"shotBoundary\":true,\"transitionType\":\"cut\"},\"anchors\":[]}]";


    private string MediaRef => $"file:{_file.Id}";

    private MediaAnalysisReader Reader(bool enabled = true) =>
        new(_db, _access, Options.Create(new ScreeningOptions { Enabled = enabled }));

    private void SeedReady(string json)
    {
        MediaAnalysisResult result = new()
        {
            Id = Guid.NewGuid(),
            OrganizationId = _org,
            Digest = Guid.NewGuid().ToString("N"),
            Kind = MediaAnalysisKinds.Cutpoints,
            ResultJson = json,
            SummaryJson = "{}",
            CreatedAt = DateTime.UtcNow,
        };
        _db.MediaAnalysisResults.Add(result);
        _db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = _project.Id,
            OrganizationId = _org,
            MediaRef = MediaRef,
            Kind = MediaAnalysisKinds.Cutpoints,
            State = MediaAnalysisStates.Ready,
            ResultId = result.Id,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        _db.SaveChanges();
    }

    [Fact]
    public async Task The_hosted_reader_pages_the_same_golden_items_as_the_local_reader()
    {
        SeedReady(Stored());

        MediaAnalysisAnswer answer = await Reader().GetMediaAnalysisAsync(_project.Id, new(MediaRef, "cutpoints", 5.0, 7.0, Limit: 5));

        answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        JsonSerializer.Serialize(answer.Items).Should().Be(GoldenWindow);
    }

    [Fact]
    public async Task A_page_is_bounded_and_continues_by_cursor()
    {
        SeedReady(Stored());

        MediaAnalysisAnswer first = await Reader().GetMediaAnalysisAsync(_project.Id, new(MediaRef, "cutpoints", Limit: 2));
        MediaAnalysisAnswer second = await Reader().GetMediaAnalysisAsync(_project.Id, new(MediaRef, "cutpoints", Cursor: first.NextCursor, Limit: 2));

        first.Items!.Count.Should().Be(2);
        first.Truncated.Should().BeTrue();
        second.Items!.Select(i => i.GetProperty("entry").GetString()).Should().Equal("cut", "noCut");
    }

    [Fact]
    public async Task A_file_with_no_stored_result_is_not_analysed_and_a_foreign_project_is_not_found()
    {
        (await Reader().GetMediaAnalysisAsync(_project.Id, new(MediaRef, "cutpoints"))).Status.Should().Be(AnalysisAnswerStatus.NotAnalysed);
        (await Reader().GetMediaAnalysisAsync(Guid.NewGuid(), new(MediaRef, "cutpoints"))).Status.Should().NotBe(AnalysisAnswerStatus.Ready);
    }

    [Fact]
    public async Task A_stored_result_that_cannot_be_read_is_degraded_and_the_switch_off_is_refused_by_name()
    {
        SeedReady("{not json");

        (await Reader().GetMediaAnalysisAsync(_project.Id, new(MediaRef, "cutpoints"))).Status.Should().Be(AnalysisAnswerStatus.Degraded);
        (await Reader(false).GetMediaAnalysisAsync(_project.Id, new(MediaRef, "cutpoints"))).Code.Should().Be(ScreeningCodes.Disabled);
        ScreeningKindReaders.Find("cutpoints").Should().BeOfType<CutpointsScreeningKindReader>();
    }
}
