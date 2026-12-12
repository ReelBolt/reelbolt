using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class TimelineRangeSourceRendererTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid TimelineId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "tl-range-" + Guid.NewGuid().ToString("N"));
    private readonly string _database = Guid.NewGuid().ToString();
    private readonly Mock<IProjectFileWorkspace> _workspace = new();
    private readonly FakeEncoder _encoder = new();
    private readonly List<string> _uploads = [];
    private readonly List<string> _deleted = [];
    private readonly Dictionary<string, byte[]> _store = [];
    private bool _exists;

    public TimelineRangeSourceRendererTests()
    {
        Directory.CreateDirectory(_scratch);
        _workspace.Setup(w => w.ArtifactExistsAsync(ProjectId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string key, CancellationToken _) => _exists || _store.ContainsKey(key));
        _workspace.Setup(w => w.UploadArtifactAsync(ProjectId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid p, string local, string name, string _, CancellationToken _, string _) =>
            {
                _uploads.Add(name);
                string key = $"projects/{p:D}/agentFiles/{name}";
                _store[key] = File.ReadAllBytes(local);
                return key;
            });
        _workspace.Setup(w => w.DownloadStorageKeyToFileAsync(ProjectId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, string key, string local, CancellationToken _) =>
            {
                File.WriteAllBytes(local, _store.GetValueOrDefault(key, [0]));
                return Task.CompletedTask;
            });
        _workspace.Setup(w => w.DownloadStorageKeyToFileAsync(ProjectId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, string key, string local, long _, CancellationToken _) =>
            {
                File.WriteAllBytes(local, _store.GetValueOrDefault(key, [0]));
                return Task.CompletedTask;
            });
        _workspace.Setup(w => w.GetObjectVersionAsync(ProjectId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string key, CancellationToken _) =>
                _store.TryGetValue(key, out byte[]? bytes) ? Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)) : null);
        _workspace.Setup(w => w.DeleteArtifactAsync(ProjectId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, string key, CancellationToken _) =>
            {
                _store.Remove(key);
                _deleted.Add(key);
                return Task.CompletedTask;
            });
    }

    public void Dispose()
    {
        try { Directory.Delete(_scratch, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeEncoder : ITimelineRangeEncoder
    {
        public List<(EditTimeline Document, TimelineRenderStepConfig Config)> Calls { get; } = [];

        public List<TimelineRenderEnvironment> Environments { get; } = [];

        public async Task EncodeAsync(EditTimeline document, TimelineRenderStepConfig config, IReadOnlyDictionary<AssetRef, LocalAsset> assets,
            string outputPath, TimelineRenderEnvironment environment, CancellationToken ct)
        {
            Calls.Add((document, config));
            Environments.Add(environment);
            await File.WriteAllBytesAsync(outputPath, [1, 2, 3], ct);
        }
    }

    private static EditTimeline Document(long end = 90) =>
        new(2, TimelineId, ProjectId, "My cut",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
                [new Caption(Guid.NewGuid(), "cap", 0, end, "hello", "en", true, null, null, null)])],
            []);

    private TimelineRangeSourceRenderer Renderer()
    {
        ServiceCollection services = new();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(_database));
        return new TimelineRangeSourceRenderer(
            _workspace.Object,
            Mock.Of<IMediaProbe>(),
            Mock.Of<IVideoToolRunner>(),
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new VideoEditingOptions { ScratchPath = _scratch }),
            _encoder,
            NullLogger<TimelineRangeSourceRenderer>.Instance);
    }

    private async Task Seed(int revision, EditTimeline? head = null, params (int Revision, EditTimeline Document)[] snapshots)
    {
        ServiceCollection services = new();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(_database));
        using ServiceProvider provider = services.BuildServiceProvider();
        WorkflowEngineDbContext db = provider.GetRequiredService<WorkflowEngineDbContext>();
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = TimelineId,
            ProjectId = ProjectId,
            Name = "My cut",
            Revision = revision,
            DocumentJson = JsonSerializer.Serialize(head ?? Document(), EditTimelineJson.Options)
        });
        foreach ((int snapshotRevision, EditTimeline document) in snapshots)
            db.EditTimelineSnapshots.Add(new EditTimelineSnapshot
            {
                Id = Guid.NewGuid(),
                TimelineId = TimelineId,
                Revision = snapshotRevision,
                DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options)
            });
        await db.SaveChangesAsync();
    }

    private static TimelineRangeRenderRequest Request(int? revision = null, long? inFrame = null, long? outFrame = null, Guid? timeline = null) =>
        new(ProjectId, timeline ?? TimelineId, revision, inFrame, outFrame, Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, null, null);

    [Fact]
    public async Task A_run_named_document_under_a_stored_row_is_refused()
    {
        await Seed(1, Document() with { Name = RunTimelineDocumentNames.Shadow });

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(), CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Code.Should().Be(RunTimelineCensorGuard.RefusalCode);
    }

    [Fact]
    public async Task A_missing_timeline_is_refused_by_name()
    {
        await Seed(1);

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(timeline: Guid.NewGuid()), CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Code.Should().Be(AppsOnTimeline.TimelineNotFoundCode);
        _encoder.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_revision_with_no_stored_document_is_timeline_changed()
    {
        await Seed(3);

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(revision: 2), CancellationToken.None);

        result.Code.Should().Be(AppsOnTimeline.TimelineChangedCode);
        _encoder.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pinned_older_revision_renders_the_snapshot_not_the_head()
    {
        EditTimeline old = Document(60);
        await Seed(3, Document(90), (2, old));

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(revision: 2), CancellationToken.None);

        result.Succeeded.Should().BeTrue("{0}: {1}", result.Code, result.Message);
        result.Revision.Should().Be(2);
        result.TimeMap!.OutFrame.Should().Be(60);
        _encoder.Calls.Should().ContainSingle();
    }

    [Theory]
    [InlineData(10L, 10L)]
    [InlineData(50L, 20L)]
    [InlineData(80L, 200L)]
    [InlineData(200L, 300L)]
    public async Task A_bad_range_is_refused_by_name(long inFrame, long outFrame)
    {
        await Seed(1);

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(inFrame: inFrame, outFrame: outFrame), CancellationToken.None);

        result.Code.Should().Be(AppsOnTimeline.RangeInvalidCode);
        _encoder.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_range_renders_once_as_a_master_mezzanine_under_the_hashed_agent_files_key()
    {
        await Seed(1);

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(inFrame: 30, outFrame: 60), CancellationToken.None);

        result.Succeeded.Should().BeTrue("{0}: {1}", result.Code, result.Message);
        result.Reused.Should().BeFalse();
        TimelineRangeSourceRenderer.IsMezzanineKey(ProjectId, result.StorageKey!).Should().BeTrue();
        string mezzanineName = result.StorageKey!.Substring($"projects/{ProjectId:D}/agentFiles/".Length);
        _uploads.Should().Equal(mezzanineName, mezzanineName[..^".mkv".Length] + ".manifest.json");
        (TimelineRenderStepConfig config, TimelineTimeMap map) = (_encoder.Calls.Single().Config, result.TimeMap!);
        config.Preset.Should().Be(TimelineRenderPreset.Master);
        config.Range.Should().Be(new TimelineRenderRange(30, 60));
        config.RegisterProjectFile.Should().BeFalse();
        (map.InFrame, map.OutFrame).Should().Be((30L, 60L));
    }

    [Fact]
    public async Task An_existing_object_is_reused_without_rendering_or_uploading()
    {
        await Seed(1);
        await Renderer().RenderAsync(Request(), CancellationToken.None);
        _uploads.Clear();

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(), CancellationToken.None);

        result.Succeeded.Should().BeTrue("{0}: {1}", result.Code, result.Message);
        result.Reused.Should().BeTrue();
        _encoder.Calls.Should().HaveCount(1);
        _uploads.Should().BeEmpty();
        result.TimeMap!.OutFrame.Should().Be(90);
    }

    [Fact]
    public async Task An_object_planted_at_a_valid_key_is_never_served_and_is_replaced_by_a_fresh_render()
    {
        await Seed(1);
        string key = (await Renderer().RenderAsync(Request(), CancellationToken.None)).StorageKey!;
        _store[key] = [9, 9, 9, 9];
        _uploads.Clear();

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(), CancellationToken.None);

        result.Succeeded.Should().BeTrue("{0}: {1}", result.Code, result.Message);
        result.Reused.Should().BeFalse();
        _encoder.Calls.Should().HaveCount(2);
        _deleted.Should().Contain(key);
        _store[key].Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task An_object_with_no_manifest_is_not_reused()
    {
        await Seed(1);
        string key = (await Renderer().RenderAsync(Request(), CancellationToken.None)).StorageKey!;
        foreach (string manifest in _store.Keys.Where(k => k.EndsWith(".manifest.json", StringComparison.Ordinal)).ToList())
            _store.Remove(manifest);

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(), CancellationToken.None);

        result.Reused.Should().BeFalse();
        _encoder.Calls.Should().HaveCount(2);
        _store.Keys.Should().Contain(k => k.EndsWith(".manifest.json", StringComparison.Ordinal));
        _store.Should().ContainKey(key);
    }

    [Fact]
    public async Task A_store_with_no_object_version_is_checked_by_downloading_and_hashing()
    {
        _workspace.Setup(w => w.GetObjectVersionAsync(ProjectId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        await Seed(1);
        string key = (await Renderer().RenderAsync(Request(), CancellationToken.None)).StorageKey!;

        (await Renderer().RenderAsync(Request(), CancellationToken.None)).Reused.Should().BeTrue();
        _store[key] = [7, 7];
        TimelineRangeRenderResult planted = await Renderer().RenderAsync(Request(), CancellationToken.None);

        planted.Reused.Should().BeFalse();
        _store[key].Should().Equal(1, 2, 3);
    }

    private static EditTimeline InsertDocument() =>
        new(2, TimelineId, ProjectId, "My cut",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "clip", 0, 90, new AssetRef(AssetRefKind.ProjectFile, FileId, null), 0)]),
             new Track(Guid.NewGuid(), TrackKind.Video, "I", null, 64, false, true, false, false, null,
                [new InsertClip(Guid.NewGuid(), "screen", 10, 40, InsertIntent: new InsertIntent(
                    FileId.ToString("D"), "region-1", new InsertContentRef(InsertContentRef.ProjectFileKind, FileId)))])],
            []);

    [Fact]
    public async Task A_timeline_with_a_screen_insert_renders_with_the_insert_context_and_keeps_its_time_map()
    {
        await Seed(1, InsertDocument());
        await SeedFile($"projects/{ProjectId:D}/userFiles/a.mp4", null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        TimelineRangeRenderResult result = await Renderer().RenderAsync(Request(), CancellationToken.None);

        result.Code.Should().NotBe("RENDER_PART_UNSUPPORTED");
        result.Succeeded.Should().BeTrue("{0}: {1}", result.Code, result.Message);
        TimelineRenderEnvironment environment = _encoder.Environments.Single();
        environment.InsertIntents.Should().NotBeNull();
        environment.InsertResolver.Should().NotBeNull();
        result.TimeMap!.Segments.Should().ContainSingle().Which.RangeEndFrame.Should().Be(90);
    }

    private static readonly Guid FileId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    private static EditTimeline MediaDocument() =>
        new(2, TimelineId, ProjectId, "My cut",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "clip", 0, 90, new AssetRef(AssetRefKind.ProjectFile, FileId, null), 0)])],
            []);

    private async Task SeedFile(string storageKey, string? sourceKind, DateTime uploadedAt, bool quarantined = false)
    {
        ServiceCollection services = new();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(_database));
        using ServiceProvider provider = services.BuildServiceProvider();
        WorkflowEngineDbContext db = provider.GetRequiredService<WorkflowEngineDbContext>();
        ProjectFile? existing = await db.ProjectFiles.FindAsync(FileId);
        if (existing is not null)
            db.ProjectFiles.Remove(existing);
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = FileId,
            ProjectId = ProjectId,
            StorageKey = storageKey,
            OriginalFileName = "a.mp4",
            SourceKind = sourceKind,
            UploadedAt = uploadedAt,
            SizeBytes = 10,
            ModerationStatus = quarantined ? FileModerationStatus.Quarantined : FileModerationStatus.Unmoderated
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_hand_placed_voice_line_of_an_unknown_voice_is_refused_before_render_and_before_reuse()
    {
        await Seed(1, MediaDocument());
        await SeedFile($"projects/{ProjectId:D}/agentFiles/voice-lines/{Guid.NewGuid():D}/line.mp3", "voice_line", DateTime.UtcNow);

        _exists = false;
        TimelineRangeRenderResult fresh = await Renderer().RenderAsync(Request(), CancellationToken.None);
        _exists = true;
        TimelineRangeRenderResult reused = await Renderer().RenderAsync(Request(), CancellationToken.None);

        fresh.Code.Should().Be("VOICE_CONSENT_MISSING");
        reused.Code.Should().Be("VOICE_CONSENT_MISSING");
        _encoder.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_asset_or_a_changed_quarantine_state_gets_a_different_mezzanine_key()
    {
        await Seed(1, MediaDocument());
        string key = $"projects/{ProjectId:D}/userFiles/a.mp4";
        await SeedFile(key, null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        string first = (await Renderer().RenderAsync(Request(), CancellationToken.None)).StorageKey!;
        string again = (await Renderer().RenderAsync(Request(), CancellationToken.None)).StorageKey!;

        await SeedFile(key, null, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        string replaced = (await Renderer().RenderAsync(Request(), CancellationToken.None)).StorageKey!;

        again.Should().Be(first);
        replaced.Should().NotBe(first);
        TimelineRangeSourceRenderer.IsMezzanineKey(ProjectId, first).Should().BeTrue();
        TimelineRangeSourceRenderer.IsMezzanineKey(ProjectId, $"projects/{ProjectId:D}/agentFiles/timeline-range/../x.mkv").Should().BeFalse();
    }

    [Fact]
    public void The_workspace_may_delete_a_mezzanine_and_its_manifest_but_not_a_sibling_folder()
    {
        string hash = new('a', 64);
        string folder = $"projects/{ProjectId:D}/agentFiles/timeline-range";

        ProjectFileWorkspace.ValidateDeleteScope(ProjectId, $"{folder}/{hash}.mkv");
        ProjectFileWorkspace.ValidateDeleteScope(ProjectId, $"{folder}/{hash}.manifest.json");
        Action outside = () => ProjectFileWorkspace.ValidateDeleteScope(ProjectId, $"projects/{ProjectId:D}/agentFiles/other/{hash}.mkv");
        Action traversal = () => ProjectFileWorkspace.ValidateDeleteScope(ProjectId, $"{folder}/../{hash}.mkv");

        outside.Should().Throw<UnauthorizedAccessException>();
        traversal.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public void The_content_hash_covers_timeline_revision_and_range()
    {
        string baseline = TimelineRangeSourceRenderer.ContentHash(TimelineId, 1, 0, 90);

        TimelineRangeSourceRenderer.ContentHash(TimelineId, 1, 0, 90).Should().Be(baseline);
        TimelineRangeSourceRenderer.ContentHash(TimelineId, 2, 0, 90).Should().NotBe(baseline);
        TimelineRangeSourceRenderer.ContentHash(TimelineId, 1, 1, 90).Should().NotBe(baseline);
        TimelineRangeSourceRenderer.ContentHash(TimelineId, 1, 0, 89).Should().NotBe(baseline);
        TimelineRangeSourceRenderer.ContentHash(Guid.NewGuid(), 1, 0, 90).Should().NotBe(baseline);
    }
}
