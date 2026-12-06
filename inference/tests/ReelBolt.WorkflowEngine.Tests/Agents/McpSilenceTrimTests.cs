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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows;
using Moq;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>The ApplySilenceTrim MCP tool: each policy mode, the shared limits, scope and sides, and one staged set whose undo restores.</summary>
public sealed class McpSilenceTrimTests
{
    internal sealed class FakeAccess(Dictionary<Guid, ProjectPermission> grants) : IProjectAccessService
    {
        public Task<ProjectAccessResult> GetAsync(Guid projectId, ProjectPermission permission, CancellationToken ct)
        {
            bool ok = grants.TryGetValue(projectId, out ProjectPermission have) && (have == ProjectPermission.Edit || permission == ProjectPermission.View);
            return Task.FromResult(new ProjectAccessResult(ok ? ProjectAccessOutcome.Found : ProjectAccessOutcome.NotFound, ok ? new Project { Id = projectId } : null));
        }

        public ProjectAccessResult Get(Guid projectId, ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ProjectAccessOutcome AuthorizeOrganization(ProjectPermission permission) => ProjectAccessOutcome.Found;
    }

    internal static readonly Guid SourceA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid SourceB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid SourceC = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

    internal static InferenceApiDbContext Db() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    internal static McpTimelineToolFactory Factory(InferenceApiDbContext db, params Guid[] projects) =>
        new(db, new FakeAccess(projects.ToDictionary(p => p, _ => ProjectPermission.Edit)), new McpTimelineSessions(),
            NullLogger<McpTimelineToolFactory>.Instance, new Mock<IFileStorageService>().Object);

    internal sealed record Seeded(Guid TimelineId, Guid ProjectId, Guid OrganizationId, string DocumentJson);

    internal static async Task<Seeded> SeedAsync(InferenceApiDbContext db, params Guid[] files)
    {
        Guid projectId = Guid.NewGuid();
        Guid organizationId = Guid.NewGuid();
        Project project = new() { Id = projectId, Name = "P", OrganizationId = organizationId };
        db.Projects.Add(project);

        Guid[] used = files.Length == 0 ? [SourceA] : files;
        List<Item> items = [];
        for (int index = 0; index < used.Length; index++)
        {
            db.ProjectFiles.Add(new ProjectFile
            {
                Id = used[index],
                ProjectId = projectId,
                Project = project,
                OriginalFileName = $"clip{index}.mp4",
                StorageKey = $"projects/{projectId}/clip{index}.mp4",
                MimeType = "video/mp4",
                SizeBytes = 1,
                UploadedAt = DateTime.UtcNow,
            });
            items.Add(new MediaClip(Guid.NewGuid(), $"clip{index}", index * 300, (index + 1) * 300,
                new AssetRef(AssetRefKind.ProjectFile, used[index]), SourceIn: 0));
        }

        EditTimeline document = new(
            id: Guid.NewGuid(),
            projectId: projectId,
            name: "Cut",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, items)],
            markers: []);
        string json = JsonSerializer.Serialize(document, EditTimelineJson.Options);
        db.EditTimelines.Add(new EditTimelineEntity { Id = document.Id, ProjectId = projectId, Name = "Cut", DocumentJson = json, Revision = 1 });
        await db.SaveChangesAsync();
        return new Seeded(document.Id, projectId, organizationId, json);
    }

    internal static async Task SeedSilenceAsync(InferenceApiDbContext db, Seeded seeded, Guid fileId, params (double Start, double End)[] ranges)
    {
        List<AnalysisRange> stored = [.. ranges.Select(range => new AnalysisRange(range.Start, range.End))];
        await SeedAnalysisAsync(db, seeded, fileId, MediaAnalysisKinds.Silence,
            JsonSerializer.Serialize(new AnalysisSilenceResult(null, stored, false), MediaAnalysisJson.Options));
    }

    internal static async Task SeedTranscriptAsync(
        InferenceApiDbContext db, Seeded seeded, Guid fileId, IReadOnlyList<(double Start, double End)> gaps,
        IReadOnlyList<(double Start, double End)>? words = null)
    {
        List<AnalysisGap> storedGaps = [.. gaps.Select(gap => new AnalysisGap(gap.Start, gap.End))];
        List<AnalysisWord> storedWords = [.. (words ?? []).Select(word => new AnalysisWord("w", word.Start, word.End, false))];
        await SeedAnalysisAsync(db, seeded, fileId, MediaAnalysisKinds.Transcript,
            JsonSerializer.Serialize(new AnalysisTranscriptResult("en", storedWords, false, storedGaps), MediaAnalysisJson.Options));
    }

    internal static async Task SeedAnalysisAsync(InferenceApiDbContext db, Seeded seeded, Guid fileId, string kind, string resultJson)
    {
        Guid resultId = Guid.NewGuid();
        db.MediaAnalysisResults.Add(new MediaAnalysisResult
        {
            Id = resultId,
            OrganizationId = seeded.OrganizationId,
            Kind = kind,
            ResultJson = resultJson,
        });
        db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = seeded.ProjectId,
            OrganizationId = seeded.OrganizationId,
            MediaRef = $"file:{fileId}",
            Kind = kind,
            State = MediaAnalysisStates.Ready,
            ResultId = resultId,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    internal static JsonObject RemovePolicy() => new() { ["mode"] = "Remove", ["minSilenceMs"] = 300 };

    private static JsonObject Policy(string mode, int? minSilenceMs = 300, int? padMs = null, int? maxGapMs = null, string? sides = null)
    {
        JsonObject policy = new() { ["mode"] = mode };
        if (minSilenceMs is { } min) policy["minSilenceMs"] = min;
        if (padMs is { } pad) policy["padMs"] = pad;
        if (maxGapMs is { } max) policy["maxGapMs"] = max;
        if (sides is { } side) policy["sides"] = side;
        return policy;
    }

    private static async Task<JsonObject> CallAsync(McpTimelineToolFactory factory, Guid user, Guid project, string tool, Dictionary<string, object?> args)
    {
        AIFunction fn = factory.Create(new AssistantToolContext(user, project, Initiator: ExecutionInitiator.Mcp))
            .Single(f => f.Name == tool);
        object? raw = await fn.InvokeAsync(new AIFunctionArguments(args));
        string text = raw switch
        {
            string s => s,
            JsonElement e when e.ValueKind == JsonValueKind.String => e.GetString()!,
            JsonElement e => e.GetRawText(),
            _ => raw?.ToString() ?? "",
        };
        return JsonNode.Parse(text)!.AsObject();
    }

    private static Task<JsonObject> TrimAsync(McpTimelineToolFactory factory, Guid user, Seeded seeded, JsonObject policy, JsonObject? scope = null, int baseRevision = 1, Guid? timelineId = null)
    {
        Dictionary<string, object?> args = new()
        {
            ["editTimelineId"] = (timelineId ?? seeded.TimelineId).ToString(),
            ["baseRevision"] = baseRevision,
            ["policy"] = policy,
        };
        if (scope is not null) args["scope"] = scope;
        return CallAsync(factory, user, seeded.ProjectId, McpTimelineCatalog.ApplySilenceTrim, args);
    }

    private static Task<int> PendingSetsAsync(InferenceApiDbContext db, Guid timelineId) =>
        db.EditTimelineChangeSets.CountAsync(c => c.TimelineId == timelineId);

    private static async Task<int> ChangeSetsAsync(InferenceApiDbContext db, Guid timelineId) =>
        await PendingSetsAsync(db, timelineId);

    [Fact]
    public void ApplySilenceTrim_is_published_destructive_in_the_catalogue()
    {
        McpTimelineCatalog.All.Should().HaveCount(31);
        McpTimelineCatalog.Contains(McpTimelineCatalog.ApplySilenceTrim).Should().BeTrue();
        McpTimelineCatalog.WriteTools.Should().Contain(McpTimelineCatalog.ApplySilenceTrim);
        McpTimelineCatalog.IsRead(McpTimelineCatalog.ApplySilenceTrim).Should().BeFalse();
        AssistantToolAnnotation annotation = McpTimelineCatalog.Annotation(McpTimelineCatalog.ApplySilenceTrim)!;
        annotation.DestructiveHint.Should().BeTrue();
        annotation.ReadOnlyHint.Should().BeFalse();
        annotation.Title.Should().Be("Trim silence");
        McpTimelineCatalog.Cost(McpTimelineCatalog.ApplySilenceTrim)!.Kind.Should().Be(AssistantToolCostKind.Free);
    }

    [Fact]
    public async Task Remove_stages_one_set_accept_lands_revision_two_and_the_undo_restores()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));
        Guid user = Guid.NewGuid();

        JsonObject staged = await TrimAsync(Factory(db, seeded.ProjectId), user, seeded, RemovePolicy());

        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        staged["applied"]!.GetValue<bool>().Should().BeTrue();
        staged["revision"]!.GetValue<int>().Should().Be(1, "staging never moves the document revision");
        staged["landsAtRevision"]!.GetValue<int>().Should().Be(2, "accepting the staged set lands revision 2");
        staged["staged"]!.GetValue<int>().Should().Be(2, "one changed track is a removeTrack and an addTrack");
        JsonObject report = staged["report"]!.AsObject();
        report["gapsTouched"]!.GetValue<int>().Should().Be(1);
        report["gapsConsidered"]!.GetValue<int>().Should().Be(1);
        report["secondsRemoved"]!.GetValue<double>().Should().BeApproximately(1.0, 1e-6);
        report["leftAlone"]!.AsArray().Should().BeEmpty();
        Guid changeSetId = Guid.Parse(staged["changeSetId"]!.GetValue<string>());

        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == seeded.TimelineId);
        row.Revision.Should().Be(1);
        row.DocumentJson.Should().Be(seeded.DocumentJson, "nothing is committed by the trim call");

        EditTimelineChangeSet set = await db.EditTimelineChangeSets.AsNoTracking().SingleAsync(c => c.Id == changeSetId);
        set.Status.Should().Be(EditChangeSetStatus.Pending);
        McpTimelineToolFactory.StagedUndoOf(set.OutcomeJson).Should().NotBeEmpty();

        JsonObject accepted = await CallAsync(Factory(db, seeded.ProjectId), user, seeded.ProjectId, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        accepted["ok"]!.GetValue<bool>().Should().BeTrue(accepted.ToJsonString());
        accepted["revision"]!.GetValue<int>().Should().Be(2);

        EditTimeline trimmed = await StoredDocumentAsync(db, seeded.TimelineId);
        IReadOnlyList<Item> items = trimmed.Tracks[0].Items;
        items.Should().HaveCount(2);
        items[0].RecordIn.Should().Be(0);
        items[0].RecordOut.Should().Be(30);
        items[1].RecordIn.Should().Be(30);
        items[1].RecordOut.Should().Be(270);

        JsonObject undone = await CallAsync(Factory(db, seeded.ProjectId), user, seeded.ProjectId, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 2, ["changeSetId"] = changeSetId.ToString(), ["undo"] = true });
        undone["ok"]!.GetValue<bool>().Should().BeTrue(undone.ToJsonString());
        undone["revision"]!.GetValue<int>().Should().Be(3);
        JsonNode.DeepEquals(JsonNode.Parse(seeded.DocumentJson)!, (await StoredDocumentJsonAsync(db, seeded.TimelineId)))
            .Should().BeTrue("the stored undo restores the document the trim started from");
    }

    [Fact]
    public async Task Cap_shortens_a_long_gap_to_the_maximum()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));

        JsonObject staged = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, Policy("Cap", maxGapMs: 400));

        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        JsonObject report = staged["report"]!.AsObject();
        report["source"]!.GetValue<string>().Should().Be("AnalysisFallback");
        report["gapsTouched"]!.GetValue<int>().Should().Be(1);
        report["secondsRemoved"]!.GetValue<double>().Should().BeApproximately(0.6, 1e-6);
        report["secondsMuted"]!.GetValue<double>().Should().Be(0);
    }

    [Fact]
    public async Task Pad_keeps_the_pad_either_side_of_speech()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));

        JsonObject staged = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, Policy("Pad", padMs: 200));

        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        staged["report"]!["secondsRemoved"]!.GetValue<double>().Should().BeApproximately(0.6, 1e-6);
    }

    [Fact]
    public async Task Mute_silences_in_place_and_reports_muted_seconds()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));

        JsonObject staged = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, Policy("Mute"));

        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        JsonObject report = staged["report"]!.AsObject();
        report["secondsMuted"]!.GetValue<double>().Should().BeApproximately(1.0, 1e-6);
        report["secondsRemoved"]!.GetValue<double>().Should().Be(0);
        staged["staged"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public async Task More_than_twenty_thousand_gaps_on_one_source_is_refused_before_work()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        List<(double Start, double End)> gaps = [.. Enumerable.Range(0, 20_001).Select(i => (i * 0.01, i * 0.01 + 0.005))];
        await SeedTranscriptAsync(db, seeded, SourceA, gaps);

        JsonObject answer = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, RemovePolicy());

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("TOO_MANY_GAPS");
        answer["status"]!.GetValue<int>().Should().Be(422);
        answer["limit"]!.GetValue<int>().Should().Be(20_000);
        answer["count"]!.GetValue<int>().Should().Be(20_001);
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0, "a refused trim stages nothing");
    }

    [Fact]
    public async Task More_than_fifty_thousand_gaps_across_the_request_is_refused_before_work()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db, SourceA, SourceB, SourceC);
        List<(double Start, double End)> gaps = [.. Enumerable.Range(0, 17_000).Select(i => (i * 0.01, i * 0.01 + 0.005))];
        await SeedTranscriptAsync(db, seeded, SourceA, gaps);
        await SeedTranscriptAsync(db, seeded, SourceB, gaps);
        await SeedTranscriptAsync(db, seeded, SourceC, gaps);

        JsonObject answer = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, RemovePolicy());

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("TOO_MANY_GAPS");
        answer["status"]!.GetValue<int>().Should().Be(422);
        answer["limit"]!.GetValue<int>().Should().Be(50_000);
        answer["count"]!.GetValue<int>().Should().Be(51_000);
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0, "a refused trim stages nothing");
    }

    [Fact]
    public async Task Sides_after_leaves_a_leading_silence_alone_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (0.0, 0.8));
        await SeedTranscriptAsync(db, seeded, SourceA, [], [(0.8, 1.5), (2.0, 2.5)]);

        JsonObject answer = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, Policy("Remove", sides: "After"));

        answer["ok"]!.GetValue<bool>().Should().BeTrue(answer.ToJsonString());
        answer["applied"]!.GetValue<bool>().Should().BeFalse();
        JsonArray leftAlone = answer["report"]!["leftAlone"]!.AsArray();
        leftAlone.Should().ContainSingle();
        leftAlone[0]!["reason"]!.GetValue<string>().Should().Be("SideNotSelected");
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0);
    }

    [Fact]
    public async Task Scope_narrows_the_trim_to_the_named_source()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db, SourceA, SourceB);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));
        await SeedSilenceAsync(db, seeded, SourceB, (1.0, 2.0));
        Guid user = Guid.NewGuid();

        JsonObject staged = await TrimAsync(Factory(db, seeded.ProjectId), user, seeded, RemovePolicy(),
            new JsonObject { ["mediaRefs"] = new JsonArray($"file:{SourceB:D}") });

        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        staged["report"]!["gapsTouched"]!.GetValue<int>().Should().Be(1, "only the scoped source was planned");

        JsonObject accepted = await CallAsync(Factory(db, seeded.ProjectId), user, seeded.ProjectId, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        accepted["ok"]!.GetValue<bool>().Should().BeTrue(accepted.ToJsonString());

        EditTimeline trimmed = await StoredDocumentAsync(db, seeded.TimelineId);
        List<Item> items = [.. trimmed.Tracks[0].Items];
        items.Count(item => item is MediaClip clip && clip.AssetRef.ProjectFileId == SourceA).Should().Be(1, "the unscoped source is untouched");
        items.Count(item => item is MediaClip clip && clip.AssetRef.ProjectFileId == SourceB).Should().Be(2, "the scoped source ripple-split");
    }

    [Fact]
    public async Task A_foreign_media_ref_matches_no_source()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));

        JsonObject answer = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, RemovePolicy(),
            new JsonObject { ["mediaRefs"] = new JsonArray($"file:{Guid.NewGuid():D}") });

        answer["ok"]!.GetValue<bool>().Should().BeTrue(answer.ToJsonString());
        answer["applied"]!.GetValue<bool>().Should().BeFalse();
        answer["report"]!["source"]!.GetValue<string>().Should().Be("None");
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0);
    }

    [Fact]
    public async Task A_stale_base_revision_is_refused_with_the_current_one()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));

        JsonObject answer = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, RemovePolicy(), baseRevision: 2);

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("STALE_REVISION");
        answer["status"]!.GetValue<int>().Should().Be(409);
        answer["currentRevision"]!.GetValue<int>().Should().Be(1);
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0);
    }

    [Fact]
    public async Task A_timeline_of_another_project_is_absent()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));
        Guid otherProject = Guid.NewGuid();

        JsonObject answer = await TrimAsync(Factory(db, otherProject), Guid.NewGuid(), seeded, RemovePolicy(), timelineId: seeded.TimelineId);

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.GetValue<string>().Should().Be("not_found");
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0);
    }

    [Fact]
    public async Task An_invalid_policy_mode_names_the_field_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));

        JsonObject answer = await TrimAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded, Policy("Wobble"));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("POLICY_INVALID");
        answer["path"]!.GetValue<string>().Should().Be("policy.mode");
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0);
    }

    [Fact]
    public async Task A_missing_base_revision_is_refused()
    {
        using InferenceApiDbContext db = Db();
        Seeded seeded = await SeedAsync(db);
        await SeedSilenceAsync(db, seeded, SourceA, (1.0, 2.0));

        JsonObject answer = await CallAsync(Factory(db, seeded.ProjectId), Guid.NewGuid(), seeded.ProjectId, McpTimelineCatalog.ApplySilenceTrim,
            new() { ["editTimelineId"] = seeded.TimelineId.ToString(), ["policy"] = RemovePolicy() });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("BASE_REVISION_REQUIRED");
        (await ChangeSetsAsync(db, seeded.TimelineId)).Should().Be(0);
    }

    private static async Task<EditTimeline> StoredDocumentAsync(InferenceApiDbContext db, Guid timelineId)
    {
        string json = await db.EditTimelines.AsNoTracking().Where(t => t.Id == timelineId).Select(t => t.DocumentJson).SingleAsync();
        return JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options)!;
    }

    private static async Task<JsonNode> StoredDocumentJsonAsync(InferenceApiDbContext db, Guid timelineId)
    {
        string json = await db.EditTimelines.AsNoTracking().Where(t => t.Id == timelineId).Select(t => t.DocumentJson).SingleAsync();
        return JsonNode.Parse(json)!;
    }
}
