#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using ReelBolt.WorkflowEngine.Tests;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Editing;

/// <summary>
/// T-048/T-049/T-050: a clip's own audio word, the placement rule in one server service (agent links and mutes,
/// human links and leaves mix, an existing or unknown source is untouched) and the render honouring both.
/// </summary>
public class TimelineAudioFieldTests
{
    private const string MediaPath = "media/footage.mp4";
    private static readonly Guid TestProjectId = Guid.NewGuid();
    private static readonly AssetRef Asset = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    [Theory]
    [InlineData(null, true)]
    [InlineData("mix", true)]
    [InlineData("muted", true)]
    [InlineData("silent", false)]
    public void The_validator_owns_the_audio_word(string? word, bool valid)
    {
        EditTimeline document = Document(Video(word));
        ValidationResult result = EditTimelineValidator.Validate(document, Context());

        result.IsValid.Should().Be(valid, string.Join("; ", result.Violations.Select(v => $"{v.Path}: {v.Message}")));
        if (!valid) result.Violations.Should().Contain(v => v.Path == "tracks[0].items[0].audio");
    }

    [Fact]
    public async Task The_fixture_probe_is_visible()
    {
        await using Fixture f = await Fixture.CreateAsync(hasAudio: true);
        (await StoredMediaProbes.LoadAsync(f.Db, f.ProjectId, [MediaPath], default)).Should().ContainKey(MediaPath);
    }

    [Fact]
    public void An_absent_word_serializes_no_field()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(Video(null), EditTimelineJson.Options);
        json.Should().NotContain("\"audio\"");
    }

    [Fact]
    public async Task The_editor_patch_persists_audio_and_adds_the_companion()
    {
        MediaClip picture = Video(null);
        await using Fixture f = await Fixture.CreateAsync(hasAudio: true);
        EditTimeline document = Document(picture, f.TimelineId);
        await f.StoreAsync(document);

        JsonElement ops = JsonSerializer.SerializeToElement(new[]
        {
            new { type = "insert", trackId = document.Tracks[0].Id.ToString(), index = 0, item = new { type = "mediaClip", id = picture.Id.ToString() } },
        });

        ActionResult<EditTimelineResponse> result = await f.PatchAsync(document, ops);

        EditTimeline saved = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<EditTimelineResponse>().Subject.Document;
        saved.Tracks.Skip(1).SelectMany(t => t.Items).OfType<MediaClip>().Should().ContainSingle();
    }

    [Fact]
    public async Task That_patch_keeps_the_field_on_a_round_trip()
    {
        MediaClip picture = Video("muted", Guid.Parse("33333333-3333-4333-8333-333333333333"));
        await using Fixture f = await Fixture.CreateAsync(hasAudio: false);
        EditTimeline document = Document(picture, f.TimelineId);
        await f.StoreAsync(document);

        ActionResult<EditTimelineResponse> result = await f.PatchAsync(document, JsonSerializer.SerializeToElement(Array.Empty<object>()));

        EditTimeline saved = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<EditTimelineResponse>().Subject.Document;
        saved.Tracks[0].Items.OfType<MediaClip>().Single().Audio.Should().Be("muted");
    }

    [Fact]
    public async Task An_unknown_audio_word_is_refused_by_the_patch()
    {
        MediaClip picture = Video("silent", Guid.Parse("44444444-4444-4444-8444-444444444444"));
        await using Fixture f = await Fixture.CreateAsync(hasAudio: false);
        EditTimeline document = Document(picture, f.TimelineId);
        await f.StoreAsync(document);

        ActionResult<EditTimelineResponse> result = await f.PatchAsync(document, JsonSerializer.SerializeToElement(Array.Empty<object>()));

        List<EditTimelineViolation> violations = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject.Value.Should().BeOfType<List<EditTimelineViolation>>().Subject;
        violations.Should().Contain(v => v.Path == "tracks[0].items[0].audio");
    }

    [Fact]
    public async Task An_agent_placement_links_the_companion_and_mutes_the_picture()
    {
        await using Fixture f = await Fixture.CreateAsync(hasAudio: true);
        MediaClip picture = Video(null);
        EditTimeline document = Document(picture);

        TimelineAudioCompanion.Result result = await TimelineAudioCompanion.EnsureAsync(
            f.Db, f.ProjectId, document, [picture.Id], TimelineEditOrigin.Agent, default);

        MediaClip linked = result.Document.Tracks[0].Items.OfType<MediaClip>().Single();
        linked.Audio.Should().Be("muted");
        linked.LinkId.Should().NotBeNullOrEmpty();
        MediaClip companion = result.Document.Tracks[1].Items.OfType<MediaClip>().Single();
        companion.LinkId.Should().Be(linked.LinkId);
        companion.RecordIn.Should().Be(picture.RecordIn);
        companion.RecordOut.Should().Be(picture.RecordOut);
        result.Ops.Should().Contain(o => o["key"]!.GetValue<string>() == "audio");
        result.UndoProgram.Should().NotBeEmpty("the companion belongs to the same undo as the placement");
    }

    [Fact]
    public async Task A_human_placement_links_the_companion_and_leaves_mix()
    {
        await using Fixture f = await Fixture.CreateAsync(hasAudio: true);
        MediaClip picture = Video(null);

        TimelineAudioCompanion.Result result = await TimelineAudioCompanion.EnsureAsync(
            f.Db, f.ProjectId, Document(picture), [picture.Id], TimelineEditOrigin.Human, default);

        result.Document.Tracks[0].Items.OfType<MediaClip>().Single().Audio.Should().BeNull();
        result.Document.Tracks[1].Items.OfType<MediaClip>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_clip_the_timeline_already_had_is_not_a_placement_when_an_undo_puts_it_back()
    {
        await using Fixture f = await Fixture.CreateAsync(hasAudio: true);
        MediaClip known = Video(null);
        MediaClip fresh = Video(null, Guid.NewGuid());
        f.Db.EditTimelineOps.Add(new EditTimelineOp
        {
            Id = Guid.NewGuid(),
            TimelineId = f.TimelineId,
            Revision = 2,
            OpsJson = $"[{{\"type\":\"extract\",\"itemId\":\"{known.Id}\"}}]",
        });
        await f.Db.SaveChangesAsync();

        IReadOnlyCollection<Guid> placed = await TimelineAudioCompanion.WithoutKnownClipsAsync(
            f.Db, f.TimelineId, [known.Id, fresh.Id], default);

        placed.Should().BeEquivalentTo(new[] { fresh.Id });
    }

    [Fact]
    public void A_replace_op_names_the_clip_it_puts_a_new_source_into_so_the_history_filter_cannot_hide_it()
    {
        Guid replaced = Guid.NewGuid();
        Guid inserted = Guid.NewGuid();
        System.Text.Json.JsonElement ops = System.Text.Json.JsonDocument.Parse(
            $"[{{\"type\":\"replace\",\"item\":{{\"type\":\"mediaClip\",\"id\":\"{replaced}\"}}}},{{\"type\":\"insert\",\"item\":{{\"type\":\"mediaClip\",\"id\":\"{inserted}\"}}}}]").RootElement;

        TimelineAudioCompanion.ReplacedClipIds(ops).Should().BeEquivalentTo(new[] { replaced });
    }

    [Fact]
    public async Task An_existing_clip_is_never_touched()
    {
        await using Fixture f = await Fixture.CreateAsync(hasAudio: true);
        MediaClip picture = Video(null);
        EditTimeline document = Document(picture);

        TimelineAudioCompanion.Result result = await TimelineAudioCompanion.EnsureAsync(
            f.Db, f.ProjectId, document, [], TimelineEditOrigin.Agent, default);

        result.Document.Should().BeSameAs(document);
        result.Ops.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_probe_gets_no_companion()
    {
        await using Fixture f = await Fixture.CreateAsync(hasAudio: null);
        MediaClip picture = Video(null);

        TimelineAudioCompanion.Result result = await TimelineAudioCompanion.EnsureAsync(
            f.Db, f.ProjectId, Document(picture), [picture.Id], TimelineEditOrigin.Agent, default);

        result.Document.Tracks[0].Items.OfType<MediaClip>().Single().Audio.Should().BeNull();
        result.Document.Tracks.Skip(1).SelectMany(t => t.Items).Should().BeEmpty();
    }

    [Fact]
    public async Task A_silent_source_gets_no_companion()
    {
        await using Fixture f = await Fixture.CreateAsync(hasAudio: false);
        MediaClip picture = Video(null);

        TimelineAudioCompanion.Result result = await TimelineAudioCompanion.EnsureAsync(
            f.Db, f.ProjectId, Document(picture), [picture.Id], TimelineEditOrigin.Agent, default);

        result.Document.Tracks.Skip(1).SelectMany(t => t.Items).Should().BeEmpty();
    }

    [Fact]
    public void Separate_audio_plays_the_companion_while_the_picture_stays_silent()
    {
        MediaClip picture = Video("muted", Guid.Parse("11111111-1111-4111-8111-111111111111"));
        MediaClip companion = Companion(picture, "a");
        EditTimeline document = new(Guid.NewGuid(), Guid.NewGuid(), "doc", Settings,
        [
            new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [picture]),
            new Track(Guid.NewGuid(), TrackKind.Audio, "A1", null, 64, false, true, false, false, null, [companion]),
        ], [], null, null);

        RenderPlan plan = SegmentPlanner.Plan(document, null);

        plan.AudioClips.Select(c => c.Clip.Id).Should().Contain(companion.Id, "the companion is the audio and plays at mix");
    }

    [Fact]
    public void A_muted_audio_clip_contributes_nothing()
    {
        MediaClip picture = Video(null, Guid.Parse("22222222-2222-4222-8222-222222222222"));
        MediaClip companion = WithAudio(Companion(picture, "b"), "muted");
        EditTimeline document = new(Guid.NewGuid(), Guid.NewGuid(), "doc", Settings,
        [
            new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [picture]),
            new Track(Guid.NewGuid(), TrackKind.Audio, "A1", null, 64, false, true, false, false, null, [companion]),
        ], [], null, null);

        SegmentPlanner.Plan(document, null).AudioClips.Select(c => c.Clip.Id).Should().NotContain(companion.Id);
    }

    [Fact]
    public async Task The_patch_refuses_a_document_that_only_crosses_the_limit_after_the_companion()
    {
        MediaClip picture = Video(null);
        await using Fixture f = await Fixture.CreateAsync(hasAudio: true);
        EditTimeline basis = Document(picture, f.TimelineId);
        int baseLength = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(basis, EditTimelineJson.Options));
        EditTimeline document = basis with { Name = new string('x', EditTimelinesController.MaxDocumentBytes - baseLength - 50) };
        await f.StoreAsync(document);

        JsonElement ops = JsonSerializer.SerializeToElement(new[]
        {
            new { type = "insert", trackId = document.Tracks[0].Id.ToString(), index = 0, item = new { type = "mediaClip", id = picture.Id.ToString() } },
        });

        ActionResult<EditTimelineResponse> result = await f.PatchAsync(document, ops);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(413);
    }

    [Fact]
    public void A_scalar_item_or_track_in_a_raw_op_is_skipped_not_a_500()
    {
        JsonElement ops = JsonSerializer.SerializeToElement(new object[]
        {
            new { type = "insert", item = 42 },
            new { type = "addTrack", track = "not-an-object" },
            new { type = "placeOnTop", item = new { type = "mediaClip", id = "22222222-2222-4222-8222-222222222222" } },
            new { type = "append", item = new { type = "mediaClip", id = "11111111-1111-4111-8111-111111111111" } },
        });

        TimelineAudioCompanion.PlacedClipIds(ops).Should().BeEquivalentTo(
            [Guid.Parse("11111111-1111-4111-8111-111111111111"), Guid.Parse("22222222-2222-4222-8222-222222222222")]);
    }

    [Fact]
    public void A_muted_clip_stays_muted_through_a_speed_ramp()
    {
        MediaClip clip = new(Guid.NewGuid(), "ramped", 0, 60, Asset, SpeedRamp: new SpeedRamp(1, 2), Audio: "muted");
        EditTimeline document = new(Guid.NewGuid(), Guid.NewGuid(), "doc", Settings,
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])], [], null, null);

        List<MediaClip> pieces = [.. SpeedRampExpander.Expand(document).Tracks.SelectMany(t => t.Items).OfType<MediaClip>()];

        pieces.Should().NotBeEmpty().And.OnlyContain(c => c.Audio == "muted");
    }

    [Fact]
    public void A_muted_clip_stays_muted_through_a_lineage_fade_and_profile()
    {
        MediaClip clip = Video("muted");

        LineageSeeder.WithFades(clip, 3, 4).Audio.Should().Be("muted");
        LineageSeeder.WithInputProfile(clip, "sonySLog3").Audio.Should().Be("muted");
    }

    [Fact]
    public void A_muted_clip_stays_muted_through_a_silence_trim()
    {
        MediaClip clip = new(
            Guid.NewGuid(), "trimmed", 0, 60, Asset, Audio: "muted",
            FadeOutSec: 0.4,
            ReframeZoompan: new ReframeZoompanTrack(0, 1, [new ReframeZoompanKey(0, 1, 0.5, 0.5, "linear")]),
            SpeedRamp: new SpeedRamp(1, 2),
            Border: new ClipBorder(4),
            Overlay: new MediaOverlay("pip"),
            Whips: [new ClipWhip("in", 3, 0, 3, 0.1, "linear")]);

        MediaClip trimmed = SilenceTrimService.Respan(clip, Guid.NewGuid(), 10, 40, 5, null).Should().BeOfType<MediaClip>().Subject;

        trimmed.Audio.Should().Be("muted");
        trimmed.FadeOutSec.Should().Be(0.4);
        trimmed.ReframeZoompan.Should().NotBeNull();
        trimmed.SpeedRamp.Should().NotBeNull();
        trimmed.Border.Should().NotBeNull();
        trimmed.Overlay.Should().NotBeNull();
        trimmed.Whips.Should().NotBeNull();
    }

    [Fact]
    public void The_full_clone_carries_every_public_member()
    {
        MediaClip clip = new(
            Guid.NewGuid(), "every", 0, 60, Asset, SourceIn: 2, PlaybackRate: 1.5,
            Reverse: true, FadeInFrames: 2, FadeOutFrames: 3, ChannelMap: "mono", LinkId: "link",
            InputProfile: "sonySLog3", SourceRotation: 90, BlendMode: "screen", SpeedRamp: new SpeedRamp(1, 2),
            Purpose: "cutaway", FadeOutSec: 0.5, Audio: "muted");

        MediaClip clone = SpeedRampExpander.Clone(clip, null);

        foreach (System.Reflection.PropertyInfo property in typeof(MediaClip).GetProperties().Where(p => p.GetIndexParameters().Length == 0))
            property.GetValue(clone).Should().Be(property.GetValue(clip), $"the full clone must carry {property.Name}");
    }

    [Fact]
    public void The_silence_trim_respan_carries_every_other_public_member()
    {
        MediaClip clip = new(
            Guid.NewGuid(), "every", 0, 60, Asset, SourceIn: 2, PlaybackRate: 1.5,
            Reverse: true, FadeInFrames: 2, FadeOutFrames: 3, ChannelMap: "mono", LinkId: "link",
            InputProfile: "sonySLog3", SourceRotation: 90, BlendMode: "screen", SpeedRamp: new SpeedRamp(1, 2),
            Border: new ClipBorder(4), Purpose: "cutaway", Overlay: new MediaOverlay("pip"), FadeOutSec: 0.5,
            Whips: [new ClipWhip("in", 3, 0, 3, 0.1, "linear")], Audio: "muted");

        MediaClip trimmed = SilenceTrimService.Respan(clip, Guid.NewGuid(), 10, 40, 5, null).Should().BeOfType<MediaClip>().Subject;

        string[] changesByDesign = ["Id", "RecordIn", "RecordOut", "SourceIn", "GainDb"];
        foreach (System.Reflection.PropertyInfo property in typeof(MediaClip).GetProperties().Where(p => p.GetIndexParameters().Length == 0 && !changesByDesign.Contains(p.Name)))
            property.GetValue(trimmed).Should().Be(property.GetValue(clip), $"the silence trim must carry {property.Name}");
    }

    private static MediaClip WithAudio(MediaClip clip, string audio) => new(
        clip.Id, clip.Name, clip.RecordIn, clip.RecordOut, clip.AssetRef, clip.SourceIn, clip.PlaybackRate, clip.Enabled,
        clip.Provenance, clip.GainDb, clip.Transform, clip.Crop, clip.Reverse, clip.Hold, clip.FadeInFrames, clip.FadeOutFrames,
        clip.Grade, clip.Mask, clip.Keyer, clip.Effects, clip.Stabilize, clip.Reframe, clip.RetimeQuality, clip.CornerPin,
        clip.ChannelMap, clip.LinkId, clip.RegionEffects, clip.InputProfile, clip.SourceRotation, clip.BlendMode, clip.SpeedRamp,
        clip.Border, clip.Purpose, clip.Overlay, clip.FadeOutSec, clip.ReframeZoompan, clip.Whips, audio);

    private static MediaClip Video(string? audio, Guid? id = null) => new(
        id ?? Guid.Parse("11111111-1111-4111-8111-111111111111"),
        "Footage", 0, 30, Asset, LinkId: (id ?? Guid.Parse("11111111-1111-4111-8111-111111111111")).ToString("N"), Audio: audio);

    private static MediaClip Companion(MediaClip picture, string suffix) => new(
        TimelineFlattener.DeriveId(picture.Id, "audio-" + suffix), picture.Name, picture.RecordIn, picture.RecordOut,
        picture.AssetRef, picture.SourceIn, LinkId: picture.LinkId);

    private static EditTimeline Document(MediaClip picture, Guid? id = null) => new(
        id ?? Guid.NewGuid(), TestProjectId, "doc", Settings,
        [
            new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [picture]),
            new Track(Guid.NewGuid(), TrackKind.Audio, "A1", null, 64, false, true, false, false, null, []),
        ], [], null, null);

    private static EditTimelineValidationContext Context() => new(
        TestProjectId,
        new Dictionary<AssetRef, long>(),
        new Dictionary<Guid, Guid> { [Asset.ProjectFileId!.Value] = TestProjectId },
        new Dictionary<Guid, Guid>(),
        30);

    private sealed class Fixture : IAsyncDisposable
    {
        public required InferenceApiDbContext Db { get; init; }
        public Guid ProjectId { get; init; }
        public Guid OwnerId { get; init; } = Guid.NewGuid();
        public Guid TimelineId { get; init; } = Guid.NewGuid();

        public async Task StoreAsync(EditTimeline document)
        {
            Db.EditTimelines.Add(new EditTimelineEntity
            {
                Id = TimelineId,
                ProjectId = ProjectId,
                Name = document.Name,
                Revision = 1,
                DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await Db.SaveChangesAsync();
        }

        public Task<ActionResult<EditTimelineResponse>> PatchAsync(EditTimeline document, JsonElement ops)
        {
            Mock<ICurrentUser> user = new();
            user.SetupGet(u => u.UserId).Returns(OwnerId);
            user.SetupGet(u => u.Email).Returns("t@example.com");
            user.SetupGet(u => u.IsAuthenticated).Returns(true);
            user.SetupGet(u => u.OrganizationId).Returns(TestTenancy.OrgOf(OwnerId));
            user.SetupGet(u => u.OrgRole).Returns(OrganizationRole.Member);
            EditTimelinesController controller = new(
                Db, user.Object, TestTenancy.Access(Db, user.Object), new Mock<IFileStorageService>().Object,
                new Mock<ReelBolt.Inference.Api.Services.Workflows.IWorkflowExecutionService>().Object);
            return controller.PatchEditTimeline(ProjectId, TimelineId, new PatchEditTimelineRequest(1, ops, document), default);
        }

        public static async Task<Fixture> CreateAsync(bool? hasAudio)
        {
            InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase($"audfield-{Guid.NewGuid()}")
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options);
            Guid projectId = TestProjectId;
            Guid ownerId = Guid.NewGuid();
            db.Projects.Add(new Project { Id = projectId, Name = "P", OwnerId = ownerId, OrganizationId = TestTenancy.OrgOf(ownerId), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            ProjectFile file = new() { Id = Asset.ProjectFileId!.Value, ProjectId = projectId, StorageKey = MediaPath, OriginalFileName = "footage.mp4" };
            db.ProjectFiles.Add(file);
            if (hasAudio is { } audio)
            {
                db.MediaDerivatives.Add(new MediaDerivative
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    SourceProjectFileId = file.Id,
                    SourceStorageKey = MediaPath,
                    Kind = MediaDerivativeKind.Proxy,
                    StorageKey = "d/proxy.mp4",
                    CacheKey = "k",
                    SourceProbeJson = new MediaSourceProbe(1, 30, 1, 1920, 1080, "h264", audio ? "aac" : null, "mp4", 2, 48000, null, audio).ToJson(),
                });
            }

            await db.SaveChangesAsync();
            return new Fixture { Db = db, ProjectId = projectId, OwnerId = ownerId };
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
