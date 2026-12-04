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
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.CutPlanning;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The editor's read of speech-unit ends: the same derivation the cut planner uses, the honesty states of the stored
/// transcript, opaque and stable ids, the unit bound, and one access-service call per request.
/// </summary>
public sealed class SpeechUnitReaderTests
{
    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    private static readonly (string Text, double Start, double End)[] TwoSentences =
    [
        ("Ciao", 0.0, 0.4),
        ("a", 0.4, 0.5),
        ("tutti.", 0.5, 0.9),
        ("Come", 1.2, 1.5),
        ("stai?", 1.5, 1.8)
    ];

    private static readonly (double Start, double End)[] OneGap = [(0.9, 1.2)];

    [Fact]
    public async Task A_file_with_no_transcript_is_not_analysed_and_lists_no_units()
    {
        using World w = new();

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Lookup.Should().Be(SpeechUnitLookup.Ok);
        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusNotAnalysed);
        read.Answer.Units.Should().BeEmpty();
        read.Answer.Note.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_stored_transcript_is_ready_and_lists_both_phrase_ends()
    {
        using World w = new();
        w.SeedTranscript(TwoSentences, OneGap);

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusReady);
        read.Answer.Units.Select(u => u.EndSec).Should().Equal(0.9, 1.8);
    }

    [Fact]
    public async Task A_cut_short_transcript_is_degraded_and_still_lists_the_phrase_ends_it_has()
    {
        using World w = new();
        w.SeedTranscript(TwoSentences, OneGap, truncated: true);

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusDegraded);
        read.Answer.Units.Select(u => u.EndSec).Should().Equal(0.9, 1.8);
        read.Answer.Note.Should().Contain("cut short");
    }

    [Fact]
    public async Task A_transcript_that_cannot_be_read_is_degraded_with_no_units()
    {
        using World w = new();
        w.SeedRawTranscript("{not json");

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusDegraded);
        read.Answer.Units.Should().BeEmpty();
    }

    [Fact]
    public async Task A_transcript_without_a_words_member_is_degraded_with_no_units()
    {
        using World w = new();
        w.SeedRawTranscript("""{"language":"en","truncated":false}""");

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusDegraded);
        read.Answer.Units.Should().BeEmpty();
    }

    [Fact]
    public async Task Unit_ids_are_opaque_and_stable_across_calls()
    {
        using World w = new();
        w.SeedTranscript(TwoSentences, OneGap);

        SpeechUnitRead first = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);
        SpeechUnitRead second = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        first.Answer!.Units.Select(u => u.UnitId).Should().Equal(second.Answer!.Units.Select(u => u.UnitId));
        foreach (SpeechUnitEnd unit in first.Answer.Units)
        {
            unit.UnitId.Should().MatchRegex("^su-[0-9a-f]{16}$");
            unit.UnitId.Should().NotContain("Ciao").And.NotContain("tutti");
            unit.UnitId.Should().NotContain(unit.EndSec.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task No_answer_carries_a_storage_key_or_word_text()
    {
        using World w = new();
        w.SeedTranscript(TwoSentences, OneGap);

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        string serialized = JsonSerializer.Serialize(read.Answer, Json);
        serialized.Should().NotContain("projects/").And.NotContain("Ciao").And.NotContain("tutti");
    }

    [Fact]
    public async Task The_reader_lists_the_same_units_the_cut_planner_builds_for_the_file()
    {
        using World w = new();
        w.SeedTranscript(TwoSentences, OneGap);
        VideoAnalysisArtifact artifact = ArtifactOf(TwoSentences, OneGap, w.DurationSec);
        IReadOnlyList<SpeechUnit> plannerUnits = CutPlanner.Default
            .BuildSentenceUnits(artifact, [0], new HashSet<int>())[0];

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Units.Select(u => u.EndSec).Should().Equal(plannerUnits.Select(u => Math.Round(u.EndSec, 3)));
    }

    [Fact]
    public async Task More_stored_gaps_than_the_planner_cap_is_degraded_and_shows_no_phrase_ends()
    {
        using World w = new();
        (double Start, double End)[] manyGaps = [.. Enumerable.Range(0, SilenceTrimmer.MaxGapsPerSource + 1)
            .Select(i => (i * 0.1, i * 0.1 + 0.05))];
        w.SeedTranscript(TwoSentences, manyGaps);

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusDegraded);
        read.Answer.Units.Should().BeEmpty("the planner refuses the same over-cap pause list, so no ends may be drawn");
        read.Answer.Note.Should().Contain("20,000").And.NotContain("20,001");
    }

    [Fact]
    public async Task A_null_word_text_is_degraded_not_a_server_error()
    {
        using World w = new();
        w.SeedRawTranscript(
            """{"language":"en","truncated":false,"words":[{"text":null,"startSec":0.1,"endSec":0.4,"estimated":false}]}""");

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusDegraded);
        read.Answer.Units.Should().BeEmpty();
    }

    [Fact]
    public async Task A_null_words_element_is_degraded_not_a_server_error()
    {
        using World w = new();
        w.SeedRawTranscript("""{"language":"en","truncated":false,"words":[null]}""");

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusDegraded);
        read.Answer.Units.Should().BeEmpty();
    }

    [Fact]
    public async Task More_than_the_unit_cap_is_refused_by_name_and_never_truncated()
    {
        using World w = new();
        (string, double, double)[] many = [.. Enumerable.Range(0, SpeechUnitReader.MaxUnits + 1)
            .Select(i => ("word.", i * 0.1, i * 0.1 + 0.05))];
        w.SeedTranscript(many, []);

        SpeechUnitRead read = await SpeechUnitReader.ReadAsync(w.Db, w.ProjectId, w.MediaRef, default);

        read.Answer!.Status.Should().Be(SpeechUnitReader.StatusTooMany);
        read.Answer.Units.Should().BeEmpty("an over-cap list is refused, not truncated into a shorter, plausible one");
        read.Answer.Limit.Should().Be(SpeechUnitReader.MaxUnits);
        read.Answer.Note.Should().Contain("20,000").And.NotContain("20,001");
    }

    [Fact]
    public async Task Units_asks_the_access_service_exactly_once_and_returns_its_refusal()
    {
        using World w = new();
        Mock<IProjectAccessService> access = new();
        access.Setup(a => a.GetAsync(w.ProjectId, ProjectPermission.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectAccessResult(ProjectAccessOutcome.Forbidden, null));
        EditTimelineAnchorsController controller = new(w.Db, access.Object);

        IActionResult result = await controller.Units(w.ProjectId, w.MediaRef, default);

        result.Should().BeOfType<ForbidResult>();
        access.Verify(a => a.GetAsync(w.ProjectId, ProjectPermission.View, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static VideoAnalysisArtifact ArtifactOf(
        IReadOnlyList<(string Text, double Start, double End)> words,
        IReadOnlyList<(double Start, double End)> gaps,
        double durationSec) =>
        new(
            Version: 1,
            Media: new VideoAnalysisMedia(durationSec, 30, 1, 1920, 1080),
            Shots: [],
            SilenceSpans: [.. gaps.Select((g, i) => new VideoAnalysisSilenceSpan($"g{i}", g.Start, g.End))],
            Segments: [],
            Words: [.. words.Select((word, i) => new VideoAnalysisWord($"w{i}", word.Start, word.End, word.Text))],
            OfferedIds: [],
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Required, TranscriptionApplied: true, TranscriptionDegraded: false));

    private sealed class World : IDisposable
    {
        private readonly Guid _organizationId;

        public InferenceApiDbContext Db { get; }
        public Guid ProjectId { get; }
        public Guid OwnerId { get; }
        public string MediaRef { get; }
        public double DurationSec => 60;

        public World()
        {
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase($"speech-unit-reader-{Guid.NewGuid()}")
                .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            Db = new(options);
            OwnerId = Guid.NewGuid();
            _organizationId = TestTenancy.OrgOf(OwnerId);
            Project project = new()
            {
                Id = Guid.NewGuid(),
                Name = "P",
                OwnerId = OwnerId,
                OrganizationId = _organizationId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Db.Projects.Add(project);
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                OriginalFileName = "talk.mp4",
                MimeType = "video/mp4",
                StorageKey = $"projects/{project.Id}/userFiles/talk.mp4",
                StorageBucket = "b",
                SizeBytes = 10,
                CsamStatus = CsamScanStatus.Clean
            };
            Db.ProjectFiles.Add(file);
            Db.MediaDerivatives.Add(new MediaDerivative
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                SourceProjectFileId = file.Id,
                SourceKind = MediaSourceKind.ProjectFile,
                SourceStorageKey = file.StorageKey,
                CacheKey = Guid.NewGuid().ToString("N"),
                Kind = MediaDerivativeKind.Thumbnail,
                StorageKey = "x",
                StorageBucket = "b",
                SourceProbeJson = new MediaSourceProbe(DurationSec, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson()
            });
            Db.SaveChanges();
            ProjectId = project.Id;
            MediaRef = $"file:{file.Id}";
        }

        public void SeedTranscript(
            IEnumerable<(string Text, double Start, double End)> words,
            IReadOnlyList<(double Start, double End)> gaps,
            bool truncated = false)
        {
            string json = MediaAnalysisJson.Serialize(new AnalysisTranscriptResult(
                "en",
                words.Select(w => new AnalysisWord(w.Text, w.Start, w.End, false, null)).ToList(),
                truncated,
                gaps.Select(g => new AnalysisGap(g.Start, g.End)).ToList()));
            SeedRawTranscript(json);
        }

        public void SeedRawTranscript(string json)
        {
            MediaAnalysisResult result = new()
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                Digest = Guid.NewGuid().ToString("N"),
                Kind = MediaAnalysisKinds.Transcript,
                Language = "en",
                ResultJson = json,
                SummaryJson = "{}",
                CreatedAt = DateTime.UtcNow
            };
            Db.MediaAnalysisResults.Add(result);
            DateTime now = DateTime.UtcNow;
            Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = ProjectId,
                OrganizationId = _organizationId,
                MediaRef = MediaRef,
                Kind = MediaAnalysisKinds.Transcript,
                Language = "en",
                State = MediaAnalysisStates.Ready,
                ResultId = result.Id,
                CreatedAt = now,
                UpdatedAt = now
            });
            Db.SaveChanges();
        }

        public void Dispose() => Db.Dispose();
    }
}
