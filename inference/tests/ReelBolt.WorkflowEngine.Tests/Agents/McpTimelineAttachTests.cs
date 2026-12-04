#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>Attaching by catalogue anchor id: each family, the derived unplaced flag, no silent move and project scope.</summary>
public class McpTimelineAttachTests
{
    [Fact]
    public async Task Each_anchor_family_resolves_to_its_namespaced_id_and_resolved_frame()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedEvents();
        h.SeedShots((10, 12));
        h.SeedSilence((0.5, 1.2));
        h.SeedBeats(4, 0, [1, 2, 3, 4]);
        h.SeedTranscript(("Hello", 0.1, 0.5));
        await h.Db.SaveChangesAsync();
        Guid marker = Guid.NewGuid();
        EditTimeline document = h.Document([h.Clip(0, 900, 0)], [new Marker(marker, 150, "Chapter", null, null, null)]);

        (string Id, string Kind, long Frame)[] family =
        [
            (h.Id("event", "e1"), TimelineAnchorKinds.Event, 30),
            (h.Id("shot", "s1"), TimelineAnchorKinds.Shot, 300),
            (h.Id("silence", "g1"), TimelineAnchorKinds.Silence, 15),
            (h.Id("beat", "1"), TimelineAnchorKinds.Beat, 30),
            (h.Id("word", "w1"), TimelineAnchorKinds.Word, 3),
            ($"marker:{marker}", TimelineAnchorKinds.Marker, 150)
        ];

        foreach ((string id, string kind, long frame) in family)
        {
            TimelineAnchorAttachment.Resolution resolution =
                await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, document, id, default);
            resolution.IsPlaced.Should().BeTrue(id);
            resolution.AnchorId.Should().Be(id);
            resolution.Kind.Should().Be(kind);
            resolution.RecordFrame.Should().Be(frame, id);
        }
    }

    [Fact]
    public async Task An_engine_id_resolves_to_the_one_namespaced_catalogue_id()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((10, 12));
        await h.Db.SaveChangesAsync();
        EditTimeline document = h.Document([h.Clip(0, 900, 0)], []);

        TimelineAnchorAttachment.Resolution resolution =
            await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, document, "s1", default);

        resolution.IsPlaced.Should().BeTrue();
        resolution.AnchorId.Should().Be(h.Id("shot", "s1"));
    }

    [Fact]
    public async Task An_anchor_beyond_the_first_catalogue_page_still_resolves()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots([.. Enumerable.Range(1, 520).Select(i => ((double)i * 0.5, (double)i * 0.5 + 0.25))]);
        await h.Db.SaveChangesAsync();
        EditTimeline document = h.Document([h.Clip(0, 15000, 0)], []);
        string last = h.Id("shot", "s520");

        TimelineAnchorAttachment.Resolution byName =
            await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, document, last, default);
        TimelineAnchorAttachment.Resolution byEngine =
            await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, document, "s520", default);

        byName.IsPlaced.Should().BeTrue();
        byName.AnchorId.Should().Be(last);
        byEngine.IsPlaced.Should().BeTrue();
        byEngine.AnchorId.Should().Be(last);
    }

    [Fact]
    public async Task An_edit_that_cuts_the_anchor_away_reports_it_unplaced_at_the_same_frame()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((10, 12));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        MediaClip attached = h.Clip(60, 90, 0) with { Intent = new ItemIntent("title", anchorId, "before") };

        EditTimeline placed = h.Document([h.Clip(0, 900, 0), attached], []);
        (await TimelineAnchorAttachment.UnplacedAsync(h.Db, h.ProjectId, placed, default)).Should().BeEmpty();

        EditTimeline cutAway = h.Document([h.Clip(0, 900, 450), attached], []);
        IReadOnlyList<TimelineAnchorAttachment.UnplacedAnchor> unplaced =
            await TimelineAnchorAttachment.UnplacedAsync(h.Db, h.ProjectId, cutAway, default);

        unplaced.Should().ContainSingle();
        unplaced[0].ItemId.Should().Be(attached.Id);
        unplaced[0].AnchorId.Should().Be(anchorId);
        unplaced[0].Reason.Should().Be(TimelineAnchorAttachment.AnchorCutAway);
        Item stayed = cutAway.Tracks.SelectMany(t => t.Items).Single(i => i.Id == attached.Id);
        stayed.RecordIn.Should().Be(60);
        stayed.RecordOut.Should().Be(90);
        stayed.Intent!.AnchorId.Should().Be(anchorId);
    }

    [Fact]
    public async Task A_re_cut_that_brings_the_anchor_back_places_it_again_with_the_same_stored_anchor_id()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((10, 12));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        MediaClip attached = h.Clip(60, 90, 0) with { Intent = new ItemIntent("title", anchorId, null) };

        EditTimeline cutAway = h.Document([h.Clip(0, 900, 450), attached], []);
        (await TimelineAnchorAttachment.UnplacedAsync(h.Db, h.ProjectId, cutAway, default)).Should().ContainSingle();

        EditTimeline restored = h.Document([h.Clip(0, 900, 0), attached], []);
        (await TimelineAnchorAttachment.UnplacedAsync(h.Db, h.ProjectId, restored, default)).Should().BeEmpty();
        restored.Tracks.SelectMany(t => t.Items).Single(i => i.Id == attached.Id).Intent!.AnchorId.Should().Be(anchorId);
    }

    [Fact]
    public async Task No_silent_move_same_output_time_keeps_the_frame()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 4));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        MediaClip attached = h.Clip(60, 90, 0) with { Intent = new ItemIntent("title", anchorId, null) };

        EditTimeline first = h.Document([h.Clip(0, 150, 0), attached], []);
        TimelineAnchorAttachment.Resolution before =
            await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, first, anchorId, default);
        before.RecordFrame.Should().Be(60);

        EditTimeline later = h.Document([h.Clip(0, 150, 0), h.Clip(150, 180, 150), attached], []);
        TimelineAnchorAttachment.Resolution after =
            await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, later, anchorId, default);
        after.RecordFrame.Should().Be(60);

        EditTimeline reconciled = await TimelineAnchorAttachment.ReconcileAsync(h.Db, h.ProjectId, later, default);
        Item stayed = reconciled.Tracks.SelectMany(t => t.Items).Single(i => i.Id == attached.Id);
        stayed.RecordIn.Should().Be(60);
        stayed.RecordOut.Should().Be(90);
        stayed.Intent!.AnchorId.Should().Be(anchorId);
    }

    [Fact]
    public async Task No_silent_move_moved_anchor_follows_to_the_new_frame()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 4));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        MediaClip attached = h.Clip(60, 90, 0) with { Intent = new ItemIntent("title", anchorId, null) };

        EditTimeline shifted = h.Document([h.Clip(0, 90, 30), h.Clip(90, 240, 0), attached], []);
        TimelineAnchorAttachment.Resolution after =
            await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, shifted, anchorId, default);
        after.RecordFrame.Should().Be(30);

        EditTimeline reconciled = await TimelineAnchorAttachment.ReconcileAsync(h.Db, h.ProjectId, shifted, default);
        Item followed = reconciled.Tracks.SelectMany(t => t.Items).Single(i => i.Id == attached.Id);
        followed.RecordIn.Should().Be(30);
        followed.RecordOut.Should().Be(60);
        followed.Intent!.AnchorId.Should().Be(anchorId);
    }

    [Fact]
    public async Task No_silent_move_lost_anchor_stays_and_is_flagged()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((10, 12));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        MediaClip attached = h.Clip(60, 90, 0) with { Intent = new ItemIntent("title", anchorId, null) };

        EditTimeline cutAway = h.Document([h.Clip(0, 900, 450), attached], []);
        EditTimeline reconciled = await TimelineAnchorAttachment.ReconcileAsync(h.Db, h.ProjectId, cutAway, default);
        Item stayed = reconciled.Tracks.SelectMany(t => t.Items).Single(i => i.Id == attached.Id);
        stayed.RecordIn.Should().Be(60);
        stayed.RecordOut.Should().Be(90);
        stayed.Intent!.AnchorId.Should().Be(anchorId);

        IReadOnlyList<TimelineAnchorAttachment.UnplacedAnchor> unplaced =
            await TimelineAnchorAttachment.UnplacedAsync(h.Db, h.ProjectId, reconciled, default);
        unplaced.Should().ContainSingle();
        unplaced[0].ItemId.Should().Be(attached.Id);
        unplaced[0].AnchorId.Should().Be(anchorId);
        unplaced[0].Reason.Should().Be(TimelineAnchorAttachment.AnchorCutAway);
    }

    [Fact]
    public async Task A_nested_attached_item_follows_a_moved_anchor_and_is_flagged_when_lost()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 4));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        MediaClip nested = h.Clip(60, 90, 0) with { Intent = new ItemIntent("title", anchorId, null) };

        EditTimeline shifted = h.DocumentWithNested([h.Clip(0, 90, 30), h.Clip(90, 240, 0)], nested);
        EditTimeline reconciled = await TimelineAnchorAttachment.ReconcileAsync(h.Db, h.ProjectId, shifted, default);
        Item followed = reconciled.Sequences!.SelectMany(s => s.Tracks).SelectMany(t => t.Items).Single(i => i.Id == nested.Id);
        followed.RecordIn.Should().Be(30);
        followed.RecordOut.Should().Be(60);
        followed.Intent!.AnchorId.Should().Be(anchorId);

        EditTimeline cutAway = h.DocumentWithNested([h.Clip(0, 900, 450)], nested);
        EditTimeline reconciledLost = await TimelineAnchorAttachment.ReconcileAsync(h.Db, h.ProjectId, cutAway, default);
        Item stayed = reconciledLost.Sequences!.SelectMany(s => s.Tracks).SelectMany(t => t.Items).Single(i => i.Id == nested.Id);
        stayed.RecordIn.Should().Be(60);
        stayed.RecordOut.Should().Be(90);

        IReadOnlyList<TimelineAnchorAttachment.UnplacedAnchor> unplaced =
            await TimelineAnchorAttachment.UnplacedAsync(h.Db, h.ProjectId, reconciledLost, default);
        unplaced.Should().ContainSingle();
        unplaced[0].ItemId.Should().Be(nested.Id);
        unplaced[0].AnchorId.Should().Be(anchorId);
        unplaced[0].Reason.Should().Be(TimelineAnchorAttachment.AnchorCutAway);
    }

    [Fact]
    public async Task An_unknown_namespaced_id_is_a_typed_refusal()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((10, 12));
        await h.Db.SaveChangesAsync();
        EditTimeline document = h.Document([h.Clip(0, 900, 0)], []);

        TimelineAnchorAttachment.Resolution unknown = await TimelineAnchorAttachment.ResolveAsync(
            h.Db, h.ProjectId, document, "shot:0000000000000000:s9", default);

        unknown.IsPlaced.Should().BeFalse();
        unknown.State.Should().Be(TimelineAnchorAttachment.UnknownState);
        unknown.Reason.Should().Be(TimelineAnchorAttachment.UnknownAnchor);
        TimelineAnchorAttachment.Validate("shot:0000000000000000:s9").Should().BeNull();
        TimelineAnchorAttachment.Validate("shot::").Should().Be("anchor_id_invalid");
    }

    [Fact]
    public async Task A_foreign_project_document_is_absent()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((10, 12));
        await h.Db.SaveChangesAsync();
        EditTimeline foreign = h.Document([h.Clip(0, 900, 0)], []) with { ProjectId = Guid.NewGuid() };
        MediaClip attached = h.Clip(0, 30, 0) with { Intent = new ItemIntent("title", h.Id("shot", "s1"), null) };
        foreign = foreign with { Tracks = [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null, [attached])] };

        TimelineAnchorAttachment.Resolution resolution =
            await TimelineAnchorAttachment.ResolveAsync(h.Db, h.ProjectId, foreign, h.Id("shot", "s1"), default);

        resolution.IsPlaced.Should().BeFalse();
        resolution.Reason.Should().Be(TimelineAnchorAttachment.ForeignProject);
        (await TimelineAnchorAttachment.UnplacedAsync(h.Db, h.ProjectId, foreign, default)).Should().BeEmpty();
    }

    [Fact]
    public void The_validator_accepts_the_namespaced_shape_and_rejects_junk()
    {
        Guid projectId = Guid.NewGuid();
        string namespaced = "shot:1a2b3c4d5e6f7a8b:s3";
        EditTimeline valid = new(
            Guid.NewGuid(), projectId, "T",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "clip", 0, 30, new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid()), 0) { Intent = new ItemIntent("title", namespaced, null) }])],
            []);
        EditTimelineValidationContext context = new(projectId, new Dictionary<AssetRef, long>(),
            new Dictionary<Guid, Guid>(), new Dictionary<Guid, Guid>());

        EditTimelineValidator.Validate(valid, context).Violations.Should().NotContain(v => v.Path.EndsWith(".anchorId", StringComparison.Ordinal));

        EditTimeline junk = valid with
        {
            Tracks = [valid.Tracks[0] with
            {
                Items = [valid.Tracks[0].Items[0] with { Intent = new ItemIntent("title", "shot:not:a:namespaced:id", null) }]
            }]
        };
        EditTimelineValidator.Validate(junk, context).Violations.Should().Contain(v => v.Path.EndsWith(".anchorId", StringComparison.Ordinal));

        EditTimeline upper = valid with
        {
            Tracks = [valid.Tracks[0] with
            {
                Items = [valid.Tracks[0].Items[0] with { Intent = new ItemIntent("title", "shot:1A2B3C4D5E6F7A8B:s3", null) }]
            }]
        };
        EditTimelineValidator.Validate(upper, context).Violations.Should().Contain(v => v.Path.EndsWith(".anchorId", StringComparison.Ordinal));
    }

    private sealed class FakeAccess(Guid project) : IProjectAccessService
    {
        public Task<ProjectAccessResult> GetAsync(Guid projectId, ProjectPermission permission, CancellationToken ct) =>
            Task.FromResult(projectId == project
                ? new ProjectAccessResult(ProjectAccessOutcome.Found, new Project { Id = projectId, OrganizationId = Guid.Empty })
                : new ProjectAccessResult(ProjectAccessOutcome.NotFound, null));

        public ProjectAccessResult Get(Guid projectId, ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ProjectAccessOutcome AuthorizeOrganization(ProjectPermission permission) => ProjectAccessOutcome.Found;
    }

    [Fact]
    public async Task Mcp_anchor_arguments_resolve_to_a_moment_or_withdraw_a_typed_refusal()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 4));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        EditTimeline document = h.Document([h.Clip(0, 150, 0)], []);
        EditProposalView view = EditProposalView.Build(document, null, [], 30);
        McpTimelineToolFactory factory = new(
            h.Db, new FakeAccess(h.ProjectId), new McpTimelineSessions(),
            NullLogger<McpTimelineToolFactory>.Instance, new Mock<IFileStorageService>().Object);

        (EditProposalView rewritten, AIFunctionArguments forwarded, Dictionary<string, string> map, string? refusal) =
            await factory.ResolveAnchorArgumentsAsync("AddTitle",
                new AIFunctionArguments { ["anchor"] = anchorId, ["text"] = "Hi", ["kind"] = "Title", ["reason"] = "why" },
                h.ProjectId, document, view, 30, default);

        refusal.Should().BeNull();
        map.Should().ContainKey("q1").WhoseValue.Should().Be(anchorId);
        rewritten.MomentRefs["q1"].Frame.Should().Be(60);
        forwarded["anchor"].Should().Be("q1");

        (_, _, _, string? unknown) = await factory.ResolveAnchorArgumentsAsync("AddTitle",
            new AIFunctionArguments { ["anchor"] = "shot:0000000000000000:s9", ["text"] = "Hi", ["kind"] = "Title" },
            h.ProjectId, document, view, 30, default);
        unknown.Should().NotBeNull();
        JsonNode.Parse(unknown!)!["error"]!.ToString().Should().Be("unknown_anchor");
    }

    [Fact]
    public async Task Anchor_words_and_intents_carry_the_namespaced_id_to_apply()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 4));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        Guid clipId = Guid.NewGuid();
        Guid titleId = Guid.NewGuid();
        Dictionary<string, string> map = new(StringComparer.Ordinal) { ["q1"] = anchorId };

        TimelineAction action = new(TimelineActionKind.AddTitle, TimelineLane.Captions, ["q1"],
            new Dictionary<string, string>(StringComparer.Ordinal), "Hi", string.Empty, "Claude", Guid.NewGuid());
        List<TimelineAction> withWords = McpTimelineToolFactory.WithAnchorWords([action], 0, map);
        withWords[0].Words[McpTimelineToolFactory.AnchorWord].Should().Be(anchorId);
        withWords[0].Words[McpTimelineToolFactory.AnchorKindWord].Should().Be("title");

        JsonArray ops =
        [
            new JsonObject
            {
                ["type"] = "placeOnTop",
                ["trackId"] = Guid.NewGuid().ToString(),
                ["item"] = new JsonObject { ["id"] = titleId.ToString(), ["recordIn"] = 60, ["recordOut"] = 90 }
            }
        ];
        List<EditProposalGroupResponse> groups =
        [
            new EditProposalGroupResponse("Title", JsonSerializer.SerializeToElement(ops), [clipId, titleId], false, null)
        ];
        EditProposalView view = EditProposalView.Build(h.Document([h.Clip(0, 150, 0)], []), null, [], 30) with
        {
            Moments = new Dictionary<string, ViewMoment>(StringComparer.Ordinal)
            {
                ["q1"] = new ViewMoment("q1", clipId, "i1", 60, "anchor", "shot")
            }
        };

        McpTimelineToolFactory.StampAnchorIntents(groups, [action], view, map);

        JsonObject placed = groups[0].Ops.EnumerateArray().Single(op => op.GetProperty("type").GetString() == "placeOnTop")
            .GetProperty("item").Deserialize<JsonObject>()!;
        placed["intent"]!["anchorId"]!.ToString().Should().Be(anchorId);
        placed["intent"]!["kind"]!.ToString().Should().Be("title");
    }

    [Fact]
    public async Task Prepare_anchor_view_rebuilds_the_moment_and_skips_a_lost_anchor()
    {
        using Harness h = await Harness.CreateAsync();
        h.SeedShots((2, 4));
        await h.Db.SaveChangesAsync();
        string anchorId = h.Id("shot", "s1");
        EditTimeline document = h.Document([h.Clip(0, 150, 0)], []);
        EditProposalView view = EditProposalView.Build(document, null, [], 30);
        TimelineAction action = new(TimelineActionKind.AddTitle, TimelineLane.Captions, ["q1"],
            new Dictionary<string, string>(StringComparer.Ordinal) { [McpTimelineToolFactory.AnchorWord] = anchorId },
            "Hi", string.Empty, "Claude", Guid.NewGuid());

        (EditProposalView prepared, Dictionary<string, string> rebuilt) =
            await McpTimelineToolFactory.PrepareAnchorViewAsync(h.Db, h.ProjectId, document, view, [action], default);
        rebuilt["q1"].Should().Be(anchorId);
        prepared.MomentRefs["q1"].Frame.Should().Be(60);

        EditTimeline lost = h.Document([h.Clip(0, 900, 450)], []);
        (_, Dictionary<string, string> lostMap) =
            await McpTimelineToolFactory.PrepareAnchorViewAsync(h.Db, h.ProjectId, lost, view, [action], default);
        lostMap.Should().BeEmpty();
    }

    [Fact]
    public async Task An_anchor_no_clip_plays_is_a_typed_refusal_naming_the_anchor_and_frame_and_stages_nothing()
    {
        using Harness h = await Harness.CreateAsync();
        Guid marker = Guid.NewGuid();
        EditTimeline document = h.Document([h.Clip(0, 60, 0)], [new Marker(marker, 300, "Chapter", null, null, null)]);
        h.Db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = document.Id,
            ProjectId = h.ProjectId,
            Name = "Cut",
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
            Revision = 1
        });
        await h.Db.SaveChangesAsync();
        string anchorId = $"marker:{marker}";
        McpTimelineToolFactory factory = new(
            h.Db, new FakeAccess(h.ProjectId), new McpTimelineSessions(),
            NullLogger<McpTimelineToolFactory>.Instance, new Mock<IFileStorageService>().Object);
        AIFunction fn = factory.Create(new AssistantToolContext(Guid.NewGuid(), h.ProjectId, Initiator: ExecutionInitiator.Mcp))
            .Single(f => f.Name == "AddTitle");

        object? raw = await fn.InvokeAsync(new AIFunctionArguments
        {
            ["anchor"] = anchorId,
            ["text"] = "Hi",
            ["kind"] = "title",
            ["reason"] = "why"
        });
        string text = raw switch { string s => s, JsonElement e when e.ValueKind == JsonValueKind.String => e.GetString()!, JsonElement e => e.GetRawText(), _ => raw?.ToString() ?? "" };
        JsonObject answer = JsonNode.Parse(text)!.AsObject();

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.ToString().Should().Be("ANCHOR_NOT_PLAYED");
        string anchorField = answer["anchorId"]!.ToString();
        anchorField.Should().Contain(marker.ToString("D"), "the refusal names the anchor it could not place");
        string detail = answer["detail"]!.ToString();
        detail.Should().Contain(marker.ToString("D"), "the refusal names the anchor it could not place");
        detail.Should().Contain("frame 300", "the refusal names the frame at which the anchor resolved");
        (await h.Db.EditTimelineChangeSets.CountAsync()).Should().Be(0, "nothing is staged");
    }

    private sealed class Harness : IDisposable
    {
        public required InferenceApiDbContext Db { get; init; }
        public required Project Project { get; init; }
        public required ProjectFile File { get; init; }
        public Guid ProjectId => Project.Id;
        public string MediaRef => $"file:{File.Id}";
        public string Digest { get; } = Guid.NewGuid().ToString("N");
        public string Key => Digest[..TimelineAnchorCatalogue.MediaKeyHexLength];
        public string Id(string kind, string localId) => $"{kind}:{Key}:{localId}";

        public static async Task<Harness> CreateAsync()
        {
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase($"attach-{Guid.NewGuid()}")
                .Options;
            InferenceApiDbContext db = new(options);
            Guid ownerId = Guid.NewGuid();
            Project project = new()
            {
                Id = Guid.NewGuid(),
                Name = "P",
                OwnerId = ownerId,
                OrganizationId = TestTenancy.OrgOf(ownerId),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                OriginalFileName = "talk.mp4",
                MimeType = "video/mp4",
                StorageKey = $"projects/{project.Id}/userFiles/talk.mp4",
                StorageBucket = "bucket-secret",
                SizeBytes = 10,
                CsamStatus = CsamScanStatus.Clean
            };
            db.Projects.Add(project);
            db.ProjectFiles.Add(file);
            await db.SaveChangesAsync();
            return new Harness { Db = db, Project = project, File = file };
        }

        public MediaClip Clip(long recordIn, long recordOut, long sourceIn) => new(
            Guid.NewGuid(), "clip", recordIn, recordOut,
            new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: File.Id), sourceIn);

        public EditTimeline Document(IReadOnlyList<MediaClip> clips, IReadOnlyList<Marker> markers) => new(
            Guid.NewGuid(), ProjectId, "T",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null, clips)],
            markers);

        public EditTimeline DocumentWithNested(IReadOnlyList<MediaClip> root, Item nested) => new(
            Guid.NewGuid(), ProjectId, "T",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null, root)],
            [],
            sequences:
            [
                new EditSequence(Guid.NewGuid(), "Compound",
                    [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 60, false, true, false, false, null, [nested])])
            ]);

        public void SeedEvents()
        {
            List<AnalysisEvent> list = [new("e1", "appear", 30, 1, 0.5, null, 0.9)];
            string json = JsonSerializer.Serialize(
                new AnalysisEventsResult(30, 300, list, 0, false, MediaAnalysisJson.EventsVersion, false), MediaAnalysisJson.Options);
            AddResult(MediaAnalysisKinds.Events, json);
        }

        public void SeedShots(params (double Start, double End)[] shots) => AddResult(
            MediaAnalysisKinds.Shots,
            JsonSerializer.Serialize(new AnalysisShotsResult(
                shots.Select(s => new AnalysisRange(s.Start, s.End)).ToList(), false), MediaAnalysisJson.Options));

        public void SeedSilence(params (double Start, double End)[] ranges) => AddResult(
            MediaAnalysisKinds.Silence,
            JsonSerializer.Serialize(new AnalysisSilenceResult(
                90, ranges.Select(r => new AnalysisRange(r.Start, r.End)).ToList(), false), MediaAnalysisJson.Options));

        public void SeedBeats(int beatsPerBar, int firstDownbeat, double[] beatTimes) => AddResult(
            MediaAnalysisKinds.Beats,
            JsonSerializer.Serialize(new AnalysisBeatsResult(
                120, 0.5, 0, 0, beatsPerBar, beatTimes, firstDownbeat, 90, 90, null, null, 0.8, true, "steady", 0, 0, false),
                MediaAnalysisJson.Options));

        public void SeedTranscript(params (string Text, double Start, double End)[] words) => AddResult(
            MediaAnalysisKinds.Transcript,
            JsonSerializer.Serialize(new AnalysisTranscriptResult("en",
                words.Select(w => new AnalysisWord(w.Text, w.Start, w.End, false)).ToList(), false), MediaAnalysisJson.Options));

        private void AddResult(string kind, string resultJson)
        {
            Guid resultId = Guid.NewGuid();
            Db.MediaAnalysisResults.Add(new MediaAnalysisResult
            {
                Id = resultId,
                OrganizationId = Project.OrganizationId,
                Digest = Digest,
                Kind = kind,
                Language = string.Empty,
                ResultJson = resultJson,
                SummaryJson = "{}",
                CreatedAt = DateTime.UtcNow
            });
            Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = ProjectId,
                OrganizationId = Project.OrganizationId,
                MediaRef = MediaRef,
                Kind = kind,
                Language = string.Empty,
                State = MediaAnalysisStates.Ready,
                ResultId = resultId,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                UpdatedAt = DateTime.UtcNow.AddMinutes(-1)
            });
        }

        public void Dispose() => Db.Dispose();
    }
}
