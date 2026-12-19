using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Engine.Local;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AudioLocalReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-audio-local-" + Guid.NewGuid().ToString("N"));

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static AudioTimelineInput Input(AudioTimelineTempo? tempo) => new(
        Enumerable.Range(0, 300).Select(i => new AudioTimelineBin(i < 40 ? -96.0 : -20.0, 0.0)).ToList(),
        Enumerable.Range(0, 30).Select(_ => 0.0).ToList(),
        Enumerable.Range(0, 30).Select(_ => 0.0).ToList(),
        new[] { (7.0, 0.8) },
        30,
        30,
        false,
        -50.45,
        tempo);

    private static string RowJson() => JsonSerializer.Serialize(AudioTimelineAnalysis.Build(Input(new AudioTimelineTempo(true, 120, 0.9, true, "medium", null))), WebJson);

    [Fact]
    public void The_local_reader_is_registered_for_the_audio_kind()
    {
        ILocalScreeningKindReader? reader = LocalScreeningKindReaders.Find("audio");
        reader.Should().NotBeNull();
        reader!.Kind.Should().Be(MediaAnalysisKinds.Audio);
    }

    [Fact]
    public void A_file_with_no_stored_row_answers_not_analysed()
    {
        LocalStore store = new(_root);
        ProjectRecord project = Project(store);
        Guid fileId = Guid.NewGuid();
        store.InsertFile(File(project.Id, fileId, FileKinds.Video));

        AnalysisAnswer answer = LocalScreeningKindReaders.Find("audio")!.Read(
            new LocalScreeningReadContext(store, project.Id, new AnalysisRequest("file:" + fileId, MediaAnalysisKinds.Audio)));

        answer.Status.Should().Be(AnalysisStatus.NotAnalysed);
        answer.NextStep!.Kind.Should().Be(MediaAnalysisKinds.Audio);
        answer.NextStep.Cost.Should().Be("free");
    }

    [Fact]
    public void A_missing_reference_answers_not_found_and_a_non_video_answers_unavailable()
    {
        LocalStore store = new(_root);
        ProjectRecord project = Project(store);
        store.InsertFile(File(project.Id, Guid.NewGuid(), FileKinds.Image));

        AnalysisAnswer missing = LocalScreeningKindReaders.Find("audio")!.Read(
            new LocalScreeningReadContext(store, project.Id, new AnalysisRequest("file:" + Guid.NewGuid(), MediaAnalysisKinds.Audio)));
        missing.Status.Should().Be(AnalysisStatus.NotFound);

        Guid imageId = store.ListFiles(project.Id).Single().Id;
        AnalysisAnswer unavailable = LocalScreeningKindReaders.Find("audio")!.Read(
            new LocalScreeningReadContext(store, project.Id, new AnalysisRequest("file:" + imageId, MediaAnalysisKinds.Audio)));
        unavailable.Status.Should().Be(AnalysisStatus.Unavailable);
    }

    [Fact]
    public void A_stored_row_answers_ready_and_pages_like_the_hosted_spelling()
    {
        LocalStore store = new(_root);
        ProjectRecord project = Project(store);
        FileRecord file = File(project.Id, Guid.NewGuid(), FileKinds.Video);
        store.InsertFile(file);
        store.SaveAnalysis(new AnalysisRecord(file.Sha256, MediaAnalysisKinds.Audio, "v1", RowJson(), null, DateTimeOffset.UtcNow));

        ILocalScreeningKindReader reader = LocalScreeningKindReaders.Find("audio")!;
        AnalysisAnswer ready = reader.Read(new LocalScreeningReadContext(
            store, project.Id, new AnalysisRequest("file:" + file.Id, MediaAnalysisKinds.Audio, FromSec: 0, ToSec: 30, Limit: 200)));

        ready.Status.Should().Be(AnalysisStatus.Ready);
        ready.Note.Should().BeNull();
        ready.Items.Should().HaveCount(60 + 2 + 2 + 1);
        ready.Items[^1].GetProperty("measured").GetBoolean().Should().BeTrue();

        AnalysisAnswer paged = reader.Read(new LocalScreeningReadContext(
            store, project.Id, new AnalysisRequest("file:" + file.Id, MediaAnalysisKinds.Audio, FromSec: 0, ToSec: 30, Limit: 3, Cursor: "10")));
        paged.Items.Should().HaveCount(3);
        paged.Truncated.Should().BeTrue();
        paged.NextCursor.Should().Be("13");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"spans\":[null],\"events\":[null],\"tempo\":{},\"binDbfs\":[],\"seconds\":[]}")]
    public void A_wrong_shape_stored_row_is_degraded_with_the_named_code_never_a_crash(string json)
    {
        LocalStore store = new(_root);
        ProjectRecord project = Project(store);
        FileRecord file = File(project.Id, Guid.NewGuid(), FileKinds.Video);
        store.InsertFile(file);
        store.SaveAnalysis(new AnalysisRecord(file.Sha256, MediaAnalysisKinds.Audio, "v1", json, null, DateTimeOffset.UtcNow));

        AnalysisAnswer answer = LocalScreeningKindReaders.Find("audio")!.Read(
            new LocalScreeningReadContext(store, project.Id, new AnalysisRequest("file:" + file.Id, MediaAnalysisKinds.Audio)));

        answer.Status.Should().Be(AnalysisStatus.Degraded);
        answer.Code.Should().Be("audio_result_unreadable");
    }

    [Fact]
    public void A_failed_or_not_applicable_or_stale_row_is_answered_honestly()
    {
        LocalStore store = new(_root);
        ProjectRecord project = Project(store);
        FileRecord failed = File(project.Id, Guid.NewGuid(), FileKinds.Video);
        FileRecord notApplicable = File(project.Id, Guid.NewGuid(), FileKinds.Video);
        FileRecord stale = File(project.Id, Guid.NewGuid(), FileKinds.Video);
        store.InsertFile(failed);
        store.InsertFile(notApplicable);
        store.InsertFile(stale);
        store.SaveAnalysis(new AnalysisRecord(failed.Sha256, MediaAnalysisKinds.Audio, "v1", "{}", FootageErrorCodes.PassFailed, DateTimeOffset.UtcNow));
        store.SaveAnalysis(new AnalysisRecord(notApplicable.Sha256, MediaAnalysisKinds.Audio, "v1", "{}", FootageErrorCodes.NotApplicable, DateTimeOffset.UtcNow));
        AudioTimelineResult current = AudioTimelineAnalysis.Build(Input(new AudioTimelineTempo(true, 120, 0.9, true, "medium", null)));
        store.SaveAnalysis(new AnalysisRecord(stale.Sha256, MediaAnalysisKinds.Audio, "v1", JsonSerializer.Serialize(current with { Version = 0 }, WebJson), null, DateTimeOffset.UtcNow));

        ILocalScreeningKindReader reader = LocalScreeningKindReaders.Find("audio")!;
        reader.Read(new LocalScreeningReadContext(store, project.Id, new AnalysisRequest("file:" + failed.Id, MediaAnalysisKinds.Audio)))
            .Status.Should().Be(AnalysisStatus.Failed);
        reader.Read(new LocalScreeningReadContext(store, project.Id, new AnalysisRequest("file:" + notApplicable.Id, MediaAnalysisKinds.Audio)))
            .Status.Should().Be(AnalysisStatus.NotApplicable);
        AnalysisAnswer degraded = reader.Read(new LocalScreeningReadContext(store, project.Id, new AnalysisRequest("file:" + stale.Id, MediaAnalysisKinds.Audio)));
        degraded.Status.Should().Be(AnalysisStatus.Degraded);
        degraded.Note.Should().Contain("older detector");
    }

    [Fact]
    public async Task The_hosted_and_local_readers_answer_the_same_json_for_the_same_stored_row()
    {
        string rowJson = RowJson();

        LocalStore store = new(_root);
        ProjectRecord project = Project(store);
        FileRecord file = File(project.Id, Guid.NewGuid(), FileKinds.Video);
        store.InsertFile(file);
        store.SaveAnalysis(new AnalysisRecord(file.Sha256, MediaAnalysisKinds.Audio, "v1", rowJson, null, DateTimeOffset.UtcNow));

        AnalysisAnswer local = LocalScreeningKindReaders.Find("audio")!.Read(new LocalScreeningReadContext(
            store, project.Id, new AnalysisRequest("file:" + file.Id, MediaAnalysisKinds.Audio, FromSec: 0, ToSec: 30, Limit: 200)));

        await using SqliteConnection connection = new("DataSource=:memory:");
        connection.Open();
        await using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        Guid ownerId = Guid.NewGuid();
        Guid organizationId = Guid.NewGuid();
        Guid hostedProjectId = Guid.NewGuid();
        Guid hostedFileId = Guid.NewGuid();
        db.ApplicationUsers.Add(new ApplicationUser { Id = ownerId, Email = "owner@example.com", DisplayName = "owner" });
        db.Organizations.Add(new Organization { Id = organizationId, Name = "org", Slug = "org-" + organizationId.ToString("N"), Kind = OrganizationKind.Personal });
        db.Projects.Add(new Project { Id = hostedProjectId, Name = "P", OwnerId = ownerId, OrganizationId = organizationId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = hostedFileId,
            ProjectId = hostedProjectId,
            OriginalFileName = "clip.mp4",
            MimeType = "video/mp4",
            StorageKey = $"projects/{hostedProjectId}/userFiles/clip.mp4",
            StorageBucket = "b",
            SizeBytes = 10,
            CsamStatus = CsamScanStatus.Clean
        });
        db.MediaDerivatives.Add(new MediaDerivative
        {
            Id = Guid.NewGuid(),
            ProjectId = hostedProjectId,
            SourceProjectFileId = hostedFileId,
            SourceKind = MediaSourceKind.ProjectFile,
            SourceStorageKey = $"projects/{hostedProjectId}/userFiles/clip.mp4",
            CacheKey = Guid.NewGuid().ToString("N"),
            Kind = MediaDerivativeKind.Thumbnail,
            StorageKey = "x",
            StorageBucket = "b",
            SourceProbeJson = new MediaSourceProbe(30, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson()
        });
        MediaAnalysisResult result = new()
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            Digest = Guid.NewGuid().ToString("N"),
            Kind = MediaAnalysisKinds.Audio,
            Language = string.Empty,
            ResultJson = rowJson,
            SummaryJson = "{}",
            CreatedAt = DateTime.UtcNow
        };
        db.MediaAnalysisResults.Add(result);
        DateTime now = DateTime.UtcNow;
        db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = hostedProjectId,
            OrganizationId = organizationId,
            MediaRef = "file:" + hostedFileId,
            Kind = MediaAnalysisKinds.Audio,
            Language = string.Empty,
            State = MediaAnalysisStates.Ready,
            ResultId = result.Id,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        MediaAnalysisReader hosted = new(db, new ProjectAccessService(db, new UserStub(ownerId, organizationId)), Options.Create(new ScreeningOptions { Enabled = true }));
        MediaAnalysisAnswer hostedAnswer = await hosted.GetMediaAnalysisAsync(
            hostedProjectId, new MediaAnalysisQuery("file:" + hostedFileId, MediaAnalysisKinds.Audio, 0, 30, null, 200));

        hostedAnswer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        string localItems = JsonSerializer.Serialize(local.Items);
        string hostedItems = JsonSerializer.Serialize(hostedAnswer.Items!);
        hostedItems.Should().Be(localItems);
        local.Note.Should().Be(hostedAnswer.Note);
    }

    private sealed class UserStub(Guid userId, Guid organizationId) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email { get; } = "owner@example.com";
        public bool IsAuthenticated { get; } = true;
        public Guid? OrganizationId { get; } = organizationId;
        public OrganizationRole? OrgRole { get; } = OrganizationRole.Owner;
        public bool IsPlatformAdmin { get; } = false;
    }

    private FileRecord File(Guid projectId, Guid id, string kind) => new(
        id, projectId, kind + "/" + id.ToString("N"), 10, DateTime.UtcNow.Ticks,
        id.ToString("N"), kind, null, "indexed", DateTimeOffset.UtcNow);

    private ProjectRecord Project(LocalStore store) =>
        store.UpsertProject("p", Path.Combine(_root, "p-" + Guid.NewGuid().ToString("N")));
}
