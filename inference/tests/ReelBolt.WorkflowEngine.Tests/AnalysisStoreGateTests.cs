using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.IntegrationEvents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The gate at the store: every reader of stored analysis refuses a held or quarantined project's rows.</summary>
public class AnalysisStoreGateTests
{
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid File = Guid.Parse("dddddddd-dddd-4ddd-8ddd-dddddddddddd");

    private static InferenceApiDbContext NewDb() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    private static MediaAnalysisRequest StoreShots(InferenceApiDbContext db, DateTime? holdMarker, DateTime? resultCreatedAt = null)
    {
        Guid org = Guid.NewGuid();
        if (holdMarker is not null) db.Projects.Add(new Project { Id = ProjectId, CsamOutputHoldAt = holdMarker });
        Guid resultId = Guid.NewGuid();
        db.MediaAnalysisResults.Add(new MediaAnalysisResult
        {
            Id = resultId,
            OrganizationId = org,
            Digest = "d" + resultId.ToString("N"),
            Kind = MediaAnalysisKinds.Shots,
            ResultJson = JsonSerializer.Serialize(new AnalysisShotsResult([new AnalysisRange(0, 2), new AnalysisRange(2, 5)], false), MediaAnalysisJson.Options),
            CreatedAt = resultCreatedAt ?? DateTime.UtcNow
        });
        MediaAnalysisRequest row = new()
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = ProjectId,
            OrganizationId = org,
            MediaRef = $"file:{File}",
            Kind = MediaAnalysisKinds.Shots,
            State = MediaAnalysisStates.Ready,
            ResultId = resultId
        };
        db.MediaAnalysisRequests.Add(row);
        db.SaveChanges();
        return row;
    }

    private static Task<Dictionary<Guid, SourceFacts>> Load(InferenceApiDbContext db) =>
        ProposalFactsLoader.LoadAsync(db, new Mock<IFileStorageService>().Object, NullLogger.Instance, ProjectId, [File], CancellationToken.None);

    [Fact]
    public async Task A_project_with_no_marker_serves_its_analysis_to_the_loader_and_the_gate()
    {
        using InferenceApiDbContext db = NewDb();
        MediaAnalysisRequest row = StoreShots(db, null);
        (await Load(db)).Should().ContainKey(File);
        (await MediaAnalysisAccess.MayServeAsync(db, ProjectId, row.MediaRef, row, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_held_project_gives_the_loader_nothing_and_the_gate_refuses()
    {
        using InferenceApiDbContext db = NewDb();
        MediaAnalysisRequest row = StoreShots(db, DateTime.UtcNow);
        (await Load(db)).Should().NotContainKey(File, "a row that may predate the marker is not read");
        (await MediaAnalysisAccess.MayServeAsync(db, ProjectId, row.MediaRef, row, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_marker_older_than_the_analysis_plus_the_margin_still_serves_it()
    {
        using InferenceApiDbContext db = NewDb();
        MediaAnalysisRequest row = StoreShots(db, DateTime.UtcNow.AddHours(-2));
        (await Load(db)).Should().ContainKey(File);
        (await MediaAnalysisAccess.MayServeAsync(db, ProjectId, row.MediaRef, row, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_new_request_row_cannot_serve_a_cached_result_made_before_the_marker()
    {
        using InferenceApiDbContext db = NewDb();
        // The marker is an hour old; the organization's cached result is three hours old; the request row is new.
        MediaAnalysisRequest row = StoreShots(db, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(-3));

        (await Load(db)).Should().NotContainKey(File, "the result's own date predates the marker");
        (await MediaAnalysisAccess.MayServeAsync(db, ProjectId, row.MediaRef, row, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public void A_result_with_no_known_date_is_not_served_under_a_marker()
    {
        MediaAnalysisRequest row = new() { CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        MediaAnalysisAccess.MayServe(false, ProjectOutputHoldState.At(DateTime.UtcNow.AddHours(-1)), row, null).Should().BeFalse();
        MediaAnalysisAccess.MayServe(false, ProjectOutputHoldState.None, row, null).Should().BeTrue("no marker, nothing predates it");
    }

    [Fact]
    public void A_refused_read_answers_no_analysis_without_saying_why()
    {
        NoAnalysisAnswer.Json([MediaAnalysisKinds.Beats]).Should().Be("""{"ok":false,"reason":"no_analysis","kinds":["beats"]}""");
    }
}
