#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.IntegrationEvents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class SilenceTrimTimelineTests
{
    private const int Fps = 30;

    [Fact]
    public async Task Remove_ripples_the_picture_and_returns_the_planner_report()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        Guid clipId = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, clipId, recordIn: 0, recordOut: 300, sourceIn: 0);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);

        SilenceTrimTimelineResponse response = await harness.TrimAsync(Policy(SilenceTrimMode.Remove));

        response.Applied.Should().BeTrue();
        response.Revision.Should().Be(2);
        response.Report.Source.Should().Be(SilenceGapSource.AnalysisFallback);
        response.Report.GapsTouched.Should().Be(1);
        response.Report.SecondsRemoved.Should().BeApproximately(1.0, 1e-6);
        response.Report.SecondsMuted.Should().Be(0);

        EditTimeline document = await harness.StoredDocumentAsync();
        IReadOnlyList<Item> items = document.Tracks[0].Items;
        items.Should().HaveCount(2);
        items[0].RecordIn.Should().Be(0);
        items[0].RecordOut.Should().Be(30);
        items[0].Id.Should().Be(clipId);
        items[1].RecordIn.Should().Be(30);
        items[1].RecordOut.Should().Be(270);
        ((MediaClip)items[1]).SourceIn.Should().Be(60);
    }

    [Fact]
    public async Task Cap_shortens_a_long_gap_split_evenly()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 300, 0);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);

        SilenceTrimTimelineResponse response = await harness.TrimAsync(Policy(SilenceTrimMode.Cap, maxGapMs: 400));

        response.Applied.Should().BeTrue();
        response.Report.GapsTouched.Should().Be(1);
        response.Report.SecondsRemoved.Should().BeApproximately(0.6, 1e-6);

        EditTimeline document = await harness.StoredDocumentAsync();
        IReadOnlyList<Item> items = document.Tracks[0].Items;
        items.Should().HaveCount(3);
        (items[^1].RecordOut - items[0].RecordIn).Should().Be(300 - 18);
    }

    [Fact]
    public async Task Pad_keeps_the_pad_either_side_of_the_speech()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 300, 0);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);

        SilenceTrimTimelineResponse response = await harness.TrimAsync(Policy(SilenceTrimMode.Pad, padMs: 200));

        response.Applied.Should().BeTrue();
        response.Report.SecondsRemoved.Should().BeApproximately(0.6, 1e-6);
        EditTimeline document = await harness.StoredDocumentAsync();
        document.Tracks[0].Items.Should().HaveCount(2);
        (document.Tracks[0].Items[^1].RecordOut - document.Tracks[0].Items[0].RecordIn).Should().Be(300 - 18);
    }

    [Fact]
    public async Task Mute_silences_the_audio_in_place_with_no_ripple()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 300, 0);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);

        SilenceTrimTimelineResponse response = await harness.TrimAsync(Policy(SilenceTrimMode.Mute));

        response.Applied.Should().BeTrue();
        response.Report.SecondsMuted.Should().BeApproximately(1.0, 1e-6);
        response.Report.SecondsRemoved.Should().Be(0);

        EditTimeline document = await harness.StoredDocumentAsync();
        IReadOnlyList<Item> items = document.Tracks[0].Items;
        items.Should().HaveCount(3);
        items[0].RecordIn.Should().Be(0);
        items[0].RecordOut.Should().Be(30);
        items[1].RecordIn.Should().Be(30);
        items[1].RecordOut.Should().Be(60);
        items[2].RecordIn.Should().Be(60);
        items[2].RecordOut.Should().Be(300);
        ((MediaClip)items[1]).GainDb!.Value.Should().Be(-60);
        ((MediaClip)items[0]).GainDb.Should().BeNull();
        ((MediaClip)items[2]).GainDb.Should().BeNull();
    }

    [Fact]
    public async Task Sides_after_leaves_leading_silence_alone_and_writes_nothing()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 300, 0);
        await harness.SeedSilenceAsync(file, 0.0, 0.8);
        await harness.SeedWordsAsync(file, (0.8, 1.5), (2.0, 2.5));

        SilenceTrimTimelineResponse after = await harness.TrimAsync(Policy(SilenceTrimMode.Remove, sides: SilenceSides.After));

        after.Applied.Should().BeFalse();
        after.Revision.Should().Be(1);
        after.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.SideNotSelected);
        (await harness.OpCountAsync()).Should().Be(0);

        SilenceTrimTimelineResponse before = await harness.TrimAsync(Policy(SilenceTrimMode.Remove, sides: SilenceSides.Before));

        before.Applied.Should().BeTrue();
        before.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Stale_revision_returns_409_and_writes_nothing()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 300, 0, revision: 3);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);

        ActionResult<SilenceTrimTimelineResponse> result = await harness.InvokeAsync(Policy(SilenceTrimMode.Remove), baseRevision: 1);

        ConflictObjectResult conflict = result.Result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.Value.Should().BeOfType<EditTimelineConflictResponse>().Subject.CurrentRevision.Should().Be(3);
        (await harness.OpCountAsync()).Should().Be(0);
        (await harness.RevisionAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Scope_narrows_the_trim_to_one_source()
    {
        Harness harness = await Harness.CreateAsync();
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        Guid secondClip = Guid.NewGuid();
        await harness.SeedFileAsync(first);
        await harness.SeedFileAsync(second);
        await harness.SeedTimelineAsync(first, Guid.NewGuid(), 0, 300, 0, trackIndex: 0);
        await harness.SeedTimelineAsync(second, secondClip, 0, 300, 0, trackIndex: 1, keepExisting: true);
        await harness.SeedSilenceAsync(first, 1.0, 2.0);
        await harness.SeedSilenceAsync(second, 1.0, 2.0);

        SilenceTrimTimelineResponse response = await harness.TrimAsync(
            Policy(SilenceTrimMode.Remove),
            scope: new SilenceTrimScopeRequest([$"file:{first}"]));

        response.Applied.Should().BeTrue();
        response.Report.GapsTouched.Should().Be(1);

        EditTimeline document = await harness.StoredDocumentAsync();
        document.Tracks[0].Items.Should().HaveCount(2);
        document.Tracks[1].Items.Should().ContainSingle().Which.Id.Should().Be(secondClip);
        document.Tracks[1].Items[0].RecordIn.Should().Be(0);
        document.Tracks[1].Items[0].RecordOut.Should().Be(300);
    }

    [Fact]
    public async Task Speech_is_never_clipped()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        Guid clip = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, clip, 0, 300, 0);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);
        await harness.SeedWordsAsync(file, (0.9, 1.2), (1.8, 2.1));

        SilenceTrimTimelineResponse response = await harness.TrimAsync(Policy(SilenceTrimMode.Remove));

        response.Applied.Should().BeFalse();
        response.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.WouldClipSpeech);
        EditTimeline document = await harness.StoredDocumentAsync();
        document.Tracks[0].Items.Should().ContainSingle().Which.Id.Should().Be(clip);
        (await harness.OpCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_trim_is_one_revision_and_one_op_program()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 300, 0);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);

        await harness.TrimAsync(Policy(SilenceTrimMode.Remove));

        (await harness.RevisionAsync()).Should().Be(2);
        (await harness.OpCountAsync()).Should().Be(1);
        string ops = await harness.OpsJsonAsync();
        using JsonDocument program = JsonDocument.Parse(ops);
        program.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        program.RootElement.GetArrayLength().Should().Be(1);
        program.RootElement[0].GetProperty("type").GetString().Should().Be("silenceTrim");
        program.RootElement[0].GetProperty("mode").GetString().Should().Be("Remove");
    }

    [Fact]
    public async Task A_held_project_serves_no_analysis_and_writes_nothing()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 300, 0);
        await harness.SeedSilenceAsync(file, 1.0, 2.0);
        await harness.SetHoldAsync(DateTime.UtcNow.AddHours(1));

        SilenceTrimTimelineResponse held = await harness.TrimAsync(Policy(SilenceTrimMode.Remove));

        held.Applied.Should().BeFalse();
        held.Report.Source.Should().Be(SilenceGapSource.None);
        held.Report.GapsConsidered.Should().Be(0);
        (await harness.OpCountAsync()).Should().Be(0);

        await harness.SetHoldAsync(null);
        SilenceTrimTimelineResponse released = await harness.TrimAsync(Policy(SilenceTrimMode.Remove));

        released.Applied.Should().BeTrue();
        (await harness.OpCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Gaps_over_the_per_source_cap_are_refused_before_any_work()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 60_000, 0);
        await harness.SeedSilenceRangesAsync(file, Enumerable.Range(0, 20_001).Select(index => (index * 1.0, index * 1.0 + 0.5)));

        ActionResult<SilenceTrimTimelineResponse> result = await harness.InvokeAsync(Policy(SilenceTrimMode.Remove));

        ObjectResult refused = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(422);
        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(refused.Value));
        body.RootElement.GetProperty("code").GetString().Should().Be("SILENCE_TRIM_TOO_MANY_GAPS");
        body.RootElement.GetProperty("limit").GetInt32().Should().Be(20_000);
        body.RootElement.GetProperty("count").GetInt32().Should().Be(20_001);
        (await harness.RevisionAsync()).Should().Be(1);
        (await harness.OpCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_capped_transcript_gap_catalogue_is_refused_as_more_than_the_cap()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 60_000, 0);
        await harness.SeedTranscriptGapsAsync(file, Enumerable.Range(0, 20_001).Select(index => (index * 1.0, index * 1.0 + 0.5)));

        ActionResult<SilenceTrimTimelineResponse> result = await harness.InvokeAsync(Policy(SilenceTrimMode.Remove));

        ObjectResult refused = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(422);
        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(refused.Value));
        body.RootElement.GetProperty("code").GetString().Should().Be("SILENCE_TRIM_TOO_MANY_GAPS");
        body.RootElement.GetProperty("message").GetString().Should().Contain("more than 20,000").And.NotContain("20,001");
        body.RootElement.GetProperty("count").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Gaps_at_the_per_source_cap_are_accepted()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 60_000, 0);
        await harness.SeedSilenceRangesAsync(file, Enumerable.Range(0, 20_000).Select(index => (index * 1.0, index * 1.0 + 0.1)));

        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        SilenceTrimTimelineResponse response = await harness.TrimAsync(Policy(SilenceTrimMode.Remove));
        stopwatch.Stop();

        response.Applied.Should().BeFalse();
        response.Report.GapsConsidered.Should().Be(20_000);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Gaps_over_the_per_request_cap_are_refused()
    {
        Harness harness = await Harness.CreateAsync();
        for (int track = 0; track < 3; track++)
        {
            Guid file = Guid.NewGuid();
            await harness.SeedFileAsync(file);
            await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 60_000, 0, trackIndex: track);
            await harness.SeedSilenceRangesAsync(file, Enumerable.Range(0, 17_000).Select(index => (index * 1.0, index * 1.0 + 0.5)));
        }

        ActionResult<SilenceTrimTimelineResponse> result = await harness.InvokeAsync(Policy(SilenceTrimMode.Remove));

        ObjectResult refused = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(422);
        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(refused.Value));
        body.RootElement.GetProperty("limit").GetInt32().Should().Be(50_000);
        body.RootElement.GetProperty("count").GetInt32().Should().Be(51_000);
    }

    [Fact]
    public async Task A_large_range_set_ripples_without_rescanning()
    {
        Harness harness = await Harness.CreateAsync();
        Guid file = Guid.NewGuid();
        await harness.SeedFileAsync(file);
        await harness.SeedTimelineAsync(file, Guid.NewGuid(), 0, 90_000, 0);
        await harness.SeedSilenceRangesAsync(file, Enumerable.Range(0, 3_000).Select(index => (index * 1.0, index * 1.0 + 0.5)));

        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        SilenceTrimTimelineResponse response = await harness.TrimAsync(Policy(SilenceTrimMode.Remove));
        stopwatch.Stop();

        response.Applied.Should().BeTrue();
        EditTimeline document = await harness.StoredDocumentAsync();
        document.Tracks[0].Items.Should().HaveCount(3_000);
        document.Tracks[0].Items[^1].RecordOut.Should().Be(45_000);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task An_unknown_mode_name_is_a_400_naming_policy_mode()
    {
        Harness harness = await Harness.CreateAsync();

        ActionResult<SilenceTrimTimelineResponse> result = await harness.InvokeAsync(
            new SilenceTrimPolicyRequest(Mode: JsonSerializer.SerializeToElement("Bogus")));

        BadRequestObjectResult bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.StatusCode.Should().Be(400);
        EditTimelineViolation violation = bad.Value.Should().BeAssignableTo<IEnumerable<EditTimelineViolation>>()
            .Subject.Single();
        violation.Path.Should().Be("policy.mode");
        (await harness.OpCountAsync()).Should().Be(0);
        (await harness.RevisionAsync()).Should().Be(1);
    }

    [Fact]
    public async Task An_integer_mode_is_a_400_naming_policy_mode()
    {
        Harness harness = await Harness.CreateAsync();

        ActionResult<SilenceTrimTimelineResponse> result = await harness.InvokeAsync(
            new SilenceTrimPolicyRequest(Mode: JsonSerializer.SerializeToElement(2)));

        BadRequestObjectResult bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.StatusCode.Should().Be(400);
        EditTimelineViolation violation = bad.Value.Should().BeAssignableTo<IEnumerable<EditTimelineViolation>>()
            .Subject.Single();
        violation.Path.Should().Be("policy.mode");
        (await harness.OpCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_unknown_sides_name_is_a_400_naming_policy_sides()
    {
        Harness harness = await Harness.CreateAsync();

        ActionResult<SilenceTrimTimelineResponse> result = await harness.InvokeAsync(
            new SilenceTrimPolicyRequest(Sides: JsonSerializer.SerializeToElement("Sideways")));

        BadRequestObjectResult bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        bad.StatusCode.Should().Be(400);
        EditTimelineViolation violation = bad.Value.Should().BeAssignableTo<IEnumerable<EditTimelineViolation>>()
            .Subject.Single();
        violation.Path.Should().Be("policy.sides");
        (await harness.OpCountAsync()).Should().Be(0);
    }

    private static SilenceTrimPolicyRequest Policy(
        SilenceTrimMode mode,
        int? padMs = null,
        int? maxGapMs = null,
        SilenceSides? sides = null) =>
        new(
            Mode: JsonSerializer.SerializeToElement(mode.ToString()),
            MinSilenceMs: 300,
            PadMs: padMs,
            MaxGapMs: maxGapMs,
            Sides: sides is { } value ? JsonSerializer.SerializeToElement(value.ToString()) : null);

    private sealed class Harness
    {
        private readonly InferenceApiDbContext _db;
        private readonly EditTimelinesController _controller;
        private readonly string _databaseName;
        private readonly Guid _projectId;
        private readonly Guid _timelineId;

        private Harness(InferenceApiDbContext db, EditTimelinesController controller, string databaseName, Guid projectId, Guid timelineId)
        {
            _db = db;
            _controller = controller;
            _databaseName = databaseName;
            _projectId = projectId;
            _timelineId = timelineId;
        }

        public static async Task<Harness> CreateAsync()
        {
            string databaseName = Guid.NewGuid().ToString();
            InferenceApiDbContext db = CreateContext(databaseName);
            Guid userId = Guid.NewGuid();
            Project project = new()
            {
                Id = Guid.NewGuid(),
                Name = "P",
                OwnerId = userId,
                OrganizationId = TestTenancy.OrgOf(userId),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Guid timelineId = Guid.NewGuid();
            db.Projects.Add(project);
            db.EditTimelines.Add(new EditTimelineEntity
            {
                Id = timelineId,
                ProjectId = project.Id,
                Name = "T",
                DocumentJson = JsonSerializer.Serialize(BlankDocument(project.Id, timelineId), DocumentJsonOptions),
                Revision = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            Mock<ICurrentUser> currentUser = new();
            currentUser.SetupGet(u => u.UserId).Returns(userId);
            currentUser.SetupGet(u => u.Email).Returns("test@example.com");
            currentUser.SetupGet(u => u.IsAuthenticated).Returns(true);
            currentUser.SetupGet(u => u.IsPlatformAdmin).Returns(false);
            currentUser.SetupGet(u => u.OrganizationId).Returns(TestTenancy.OrgOf(userId));
            currentUser.SetupGet(u => u.OrgRole).Returns(ReelBolt.Shared.Tenancy.OrganizationRole.Member);

            EditTimelinesController controller = new(
                db,
                currentUser.Object,
                TestTenancy.Access(db, currentUser.Object),
                new Mock<IFileStorageService>().Object,
                new Mock<IWorkflowExecutionService>().Object,
                logger: NullLogger<EditTimelinesController>.Instance);

            return new Harness(db, controller, databaseName, project.Id, timelineId);
        }

        public async Task SeedFileAsync(Guid fileId)
        {
            _db.ProjectFiles.Add(new ProjectFile
            {
                Id = fileId,
                ProjectId = _projectId,
                OriginalFileName = "clip.mp4",
                StorageKey = $"projects/{_projectId}/userFiles/{fileId}",
                MimeType = "video/mp4",
                SizeBytes = 1,
                UploadedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }

        public async Task SeedTimelineAsync(
            Guid fileId, Guid clipId, long recordIn, long recordOut, long sourceIn, int? revision = null, int trackIndex = 0, bool keepExisting = false)
        {
            EditTimelineEntity timeline = await _db.EditTimelines.SingleAsync(t => t.Id == _timelineId);
            EditTimeline document = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, DocumentJsonOptions)!;

            Track track = document.Tracks[trackIndex];
            List<Item> items = keepExisting ? track.Items.ToList() : [];
            items.Add(new MediaClip(
                clipId,
                "clip",
                recordIn,
                recordOut,
                new AssetRef(AssetRefKind.ProjectFile, fileId),
                SourceIn: sourceIn));
            List<Track> tracks = document.Tracks.ToList();
            tracks[trackIndex] = track with { Items = items };

            timeline.DocumentJson = JsonSerializer.Serialize(document with { Tracks = tracks }, DocumentJsonOptions);
            if (revision is { } value) timeline.Revision = value;
            await _db.SaveChangesAsync();
        }

        public async Task SeedSilenceAsync(Guid fileId, double startSec, double endSec)
        {
            await SeedAnalysisAsync(fileId, MediaAnalysisKinds.Silence,
                JsonSerializer.Serialize(new AnalysisSilenceResult(endSec - startSec, [new AnalysisRange(startSec, endSec)], false), MediaAnalysisJson.Options));
        }

        public async Task SeedSilenceRangesAsync(Guid fileId, IEnumerable<(double Start, double End)> ranges)
        {
            List<AnalysisRange> stored = ranges.Select(range => new AnalysisRange(range.Start, range.End)).ToList();
            await SeedAnalysisAsync(fileId, MediaAnalysisKinds.Silence,
                JsonSerializer.Serialize(new AnalysisSilenceResult(null, stored, false), MediaAnalysisJson.Options));
        }

        public async Task SeedTranscriptGapsAsync(Guid fileId, IEnumerable<(double Start, double End)> gaps)
        {
            List<AnalysisGap> stored = gaps.Select(gap => new AnalysisGap(gap.Start, gap.End)).ToList();
            await SeedAnalysisAsync(fileId, MediaAnalysisKinds.Transcript,
                JsonSerializer.Serialize(new AnalysisTranscriptResult("en", [], false, stored), MediaAnalysisJson.Options));
        }

        public async Task SetHoldAsync(DateTime? marker)
        {
            Project project = await _db.Projects.SingleAsync(p => p.Id == _projectId);
            project.CsamOutputHoldAt = marker;
            await _db.SaveChangesAsync();
        }

        public async Task SeedWordsAsync(Guid fileId, params (double Start, double End)[] words)
        {
            List<AnalysisWord> stored = words.Select(word => new AnalysisWord("word", word.Start, word.End, false)).ToList();
            await SeedAnalysisAsync(fileId, MediaAnalysisKinds.Transcript,
                JsonSerializer.Serialize(new AnalysisTranscriptResult("en", stored, false), MediaAnalysisJson.Options));
        }

        private async Task SeedAnalysisAsync(Guid fileId, string kind, string resultJson)
        {
            Project project = await _db.Projects.SingleAsync(p => p.Id == _projectId);
            Guid resultId = Guid.NewGuid();
            _db.MediaAnalysisResults.Add(new MediaAnalysisResult
            {
                Id = resultId,
                OrganizationId = project.OrganizationId,
                Kind = kind,
                ResultJson = resultJson
            });
            _db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = _projectId,
                OrganizationId = project.OrganizationId,
                MediaRef = $"file:{fileId}",
                Kind = kind,
                State = MediaAnalysisStates.Ready,
                ResultId = resultId,
                UpdatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }

        public Task<ActionResult<SilenceTrimTimelineResponse>> InvokeAsync(
            SilenceTrimPolicyRequest policy,
            int baseRevision = 1,
            SilenceTrimScopeRequest? scope = null) =>
            _controller.TrimSilence(_projectId, _timelineId, new SilenceTrimTimelineRequest(baseRevision, policy, scope), CancellationToken.None);

        public async Task<SilenceTrimTimelineResponse> TrimAsync(
            SilenceTrimPolicyRequest policy,
            int baseRevision = 1,
            SilenceTrimScopeRequest? scope = null)
        {
            ActionResult<SilenceTrimTimelineResponse> result = await InvokeAsync(policy, baseRevision, scope);
            return result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
                .Should().BeOfType<SilenceTrimTimelineResponse>().Subject;
        }

        public async Task<EditTimeline> StoredDocumentAsync()
        {
            using InferenceApiDbContext fresh = CreateContext(_databaseName);
            EditTimelineEntity timeline = await fresh.EditTimelines.SingleAsync(t => t.Id == _timelineId);
            return JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, DocumentJsonOptions)!;
        }

        public async Task<int> RevisionAsync()
        {
            using InferenceApiDbContext fresh = CreateContext(_databaseName);
            return (await fresh.EditTimelines.SingleAsync(t => t.Id == _timelineId)).Revision;
        }

        public async Task<int> OpCountAsync()
        {
            using InferenceApiDbContext fresh = CreateContext(_databaseName);
            return await fresh.EditTimelineOps.CountAsync(op => op.TimelineId == _timelineId);
        }

        public async Task<string> OpsJsonAsync()
        {
            using InferenceApiDbContext fresh = CreateContext(_databaseName);
            return (await fresh.EditTimelineOps.SingleAsync(op => op.TimelineId == _timelineId)).OpsJson;
        }
    }

    private static readonly JsonSerializerOptions DocumentJsonOptions = EditTimelineJson.Options;

    private static InferenceApiDbContext CreateContext(string databaseName) =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static EditTimeline BlankDocument(Guid projectId, Guid timelineId) =>
        new(
            id: timelineId,
            projectId: projectId,
            name: "T",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks:
            [
                new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, Array.Empty<Item>()),
                new Track(EditTimelineSeeder.TrackId("V2"), TrackKind.Video, "Video 2", null, 100, false, true, false, false, null, Array.Empty<Item>()),
                new Track(EditTimelineSeeder.TrackId("V3"), TrackKind.Video, "Video 3", null, 100, false, true, false, false, null, Array.Empty<Item>())
            ],
            markers: Array.Empty<Marker>());
}
