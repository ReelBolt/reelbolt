#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Follow;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class InsertRegionsControllerTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly string Artifact = """
        {"version":1,
         "media":{"durationSec":10,"fpsNum":30,"fpsDen":1,"width":1920,"height":1080},
         "sources":[{"sourceIndex":0,"storageKey":"projects/p/userFiles/v.mp4",
                     "media":{"durationSec":10,"fpsNum":30,"fpsDen":1,"width":1920,"height":1080},
                     "projectFileId":"__FILE__"}],
         "insertRegions":[
           {"id":"r2","startSec":5,"endSec":6,"sourceIndex":0,"colorName":"green",
            "keyframes":[{"timeSec":5,"x0":0.2,"y0":0.2,"x1":0.8,"y1":0.2,"x2":0.2,"y2":0.8,"x3":0.8,"y3":0.8}]},
           {"id":"r1","startSec":1,"endSec":3,"sourceIndex":0,"colorName":"blue",
            "keyframes":[{"timeSec":1,"x0":0.1,"y0":0.2,"x1":0.9,"y1":0.2,"x2":0.1,"y2":0.8,"x3":0.9,"y3":0.8},
                         {"timeSec":2,"x0":0.15,"y0":0.25,"x1":0.85,"y1":0.25,"x2":0.15,"y2":0.75,"x3":0.85,"y3":0.75}]}
         ]}
        """;

    [Fact]
    public async Task Regions_come_in_source_order_with_their_quads_and_no_storage_key()
    {
        using Fixture f = await Fixture.CreateAsync();
        await f.AddAnalysisAsync(f.ProjectId, f.FileId, detect: true, Artifact);

        InsertRegionsResponse response = Ok(await f.Controller().Get(f.ProjectId, f.FileRef, default));

        response.Analysed.Should().BeTrue();
        response.Reason.Should().BeNull();
        response.Regions.Select(r => r.Id).Should().Equal("r1", "r2");

        InsertRegionResponse first = response.Regions[0];
        first.SourceInSec.Should().Be(1);
        first.SourceOutSec.Should().Be(3);
        first.Fps.Should().Be(30);
        first.PlateColor.Should().Be("blue");
        first.QuadKeyframes.Select(q => q.Frame).Should().Equal(30, 60);
        first.QuadKeyframes[0].Corners.Should().Equal(
            new InsertRegionCornerResponse(0.1, 0.2),
            new InsertRegionCornerResponse(0.9, 0.2),
            new InsertRegionCornerResponse(0.1, 0.8),
            new InsertRegionCornerResponse(0.9, 0.8));

        string json = JsonSerializer.Serialize(response, Web);
        json.ToLowerInvariant().Should().NotContain("storage").And.NotContain("projects/").And.NotContain("storag");
    }

    [Fact]
    public async Task No_analysis_answers_analysed_false_with_how_to_run_it()
    {
        using Fixture f = await Fixture.CreateAsync();

        InsertRegionsResponse response = Ok(await f.Controller().Get(f.ProjectId, f.FileRef, default));

        response.Analysed.Should().BeFalse();
        response.Regions.Should().BeEmpty();
        response.Reason.Should().Be(InsertRegionsReader.NotAnalysedReason);
    }

    [Fact]
    public async Task A_detector_off_analysis_answers_analysed_false_with_its_own_reason()
    {
        using Fixture f = await Fixture.CreateAsync();
        await f.AddAnalysisAsync(f.ProjectId, f.FileId, detect: false, Artifact);

        InsertRegionsResponse response = Ok(await f.Controller().Get(f.ProjectId, f.FileRef, default));

        response.Analysed.Should().BeFalse();
        response.Regions.Should().BeEmpty();
        response.Reason.Should().Be(InsertRegionsReader.DetectorOffReason);
    }

    [Fact]
    public async Task The_newest_analysis_of_the_source_answers()
    {
        using Fixture f = await Fixture.CreateAsync();
        await f.AddAnalysisAsync(f.ProjectId, f.FileId, detect: true, Artifact, hoursAgo: 3);
        string onlyR2 = """
            {"version":1,"media":{"durationSec":10,"fpsNum":30,"fpsDen":1,"width":1920,"height":1080},
             "sources":[{"sourceIndex":0,"storageKey":"k","media":{"durationSec":10,"fpsNum":30,"fpsDen":1,"width":1920,"height":1080},"projectFileId":"__FILE__"}],
             "insertRegions":[{"id":"r9","startSec":7,"endSec":8,"sourceIndex":0,"colorName":"magenta","keyframes":[]}]}
            """;
        await f.AddAnalysisAsync(f.ProjectId, f.FileId, detect: true, onlyR2, hoursAgo: 1);

        InsertRegionsResponse response = Ok(await f.Controller().Get(f.ProjectId, f.FileRef, default));

        response.Regions.Select(r => r.Id).Should().Equal("r9");
    }

    [Fact]
    public async Task Only_the_newest_window_of_analyses_is_scanned()
    {
        using (Fixture f = await Fixture.CreateAsync())
        {
            Guid other = await f.AddFileAsync(f.ProjectId);
            await f.AddAnalysisAsync(f.ProjectId, f.FileId, detect: true, Artifact, hoursAgo: 40);
            for (int i = 0; i < InsertRegionsReader.MaxCandidates; i++)
            {
                await f.AddAnalysisAsync(f.ProjectId, other, detect: true, Artifact, hoursAgo: 20 - i);
            }

            InsertRegionsResponse older = Ok(await f.Controller().Get(f.ProjectId, f.FileRef, default));

            older.Analysed.Should().BeFalse();
            older.Regions.Should().BeEmpty();
            older.Reason.Should().Be(InsertRegionsReader.OlderAnalysesReason);
        }

        using (Fixture f = await Fixture.CreateAsync())
        {
            Guid other = await f.AddFileAsync(f.ProjectId);
            for (int i = 0; i < InsertRegionsReader.MaxCandidates; i++)
            {
                await f.AddAnalysisAsync(f.ProjectId, other, detect: true, Artifact, hoursAgo: 20 - i);
            }

            await f.AddAnalysisAsync(f.ProjectId, f.FileId, detect: true, Artifact, hoursAgo: 1);

            InsertRegionsResponse newest = Ok(await f.Controller().Get(f.ProjectId, f.FileRef, default));

            newest.Analysed.Should().BeTrue();
            newest.Regions.Select(r => r.Id).Should().Equal("r1", "r2");
        }
    }

    [Fact]
    public async Task An_indirect_multi_source_analysis_matches_by_its_artifact_sources()
    {
        using Fixture f = await Fixture.CreateAsync();
        await f.AddAnalysisAsync(f.ProjectId, f.FileId, detect: true, Artifact,
            sourceJson: "{\"kind\":\"BriefFiles\",\"role\":\"Video\"}");

        InsertRegionsResponse response = Ok(await f.Controller().Get(f.ProjectId, f.FileRef, default));

        response.Analysed.Should().BeTrue();
        response.Regions.Select(r => r.Id).Should().Equal("r1", "r2");
    }

    [Fact]
    public async Task A_foreign_or_missing_media_is_the_same_404()
    {
        using Fixture f = await Fixture.CreateAsync();
        Guid foreignFile = await f.AddFileAsync(f.OtherProjectId);

        (await f.Controller().Get(f.ProjectId, "file:" + foreignFile, default)).Result.Should().BeOfType<NotFoundResult>();
        (await f.Controller().Get(f.ProjectId, "file:" + Guid.NewGuid(), default)).Result.Should().BeOfType<NotFoundResult>();
        (await f.Controller().Get(f.ProjectId, "bogus", default)).Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task A_held_source_yields_no_regions()
    {
        using Fixture f = await Fixture.CreateAsync();
        Guid produced = await f.AddFileAsync(f.ProjectId, $"projects/{f.ProjectId}/outputFiles/v.mp4", outputProducedAt: DateTime.UtcNow.AddHours(-2));
        await f.AddAnalysisAsync(f.ProjectId, produced, detect: true, Artifact);
        (await f.Db.Projects.FindAsync(f.ProjectId))!.CsamOutputHoldAt = DateTime.UtcNow;
        await f.Db.SaveChangesAsync();

        InsertRegionsResponse response = Ok(await f.Controller().Get(f.ProjectId, "file:" + produced, default));

        response.Analysed.Should().BeFalse();
        response.Regions.Should().BeEmpty();
        response.Reason.Should().Be(OutputHoldResponse.Message);
    }

    [Fact]
    public void The_response_carries_no_storage_key_member()
    {
        typeof(InsertRegionResponse).GetProperties().Select(p => p.Name)
            .Should().Equal("Id", "SourceInSec", "SourceOutSec", "Fps", "QuadKeyframes", "PlateColor");
        typeof(InsertRegionQuadResponse).GetProperties().Select(p => p.Name)
            .Should().Equal("Frame", "Corners");
    }

    private static InsertRegionsResponse Ok(ActionResult<InsertRegionsResponse> result) =>
        (InsertRegionsResponse)result.Result.Should().BeOfType<OkObjectResult>().Subject.Value!;

    private sealed class Fixture : IDisposable
    {
        public required InferenceApiDbContext Db { get; init; }
        public Guid ProjectId { get; init; }
        public Guid OtherProjectId { get; init; }
        public Guid OwnerId { get; init; }
        public Guid FileId { get; set; }
        public string FileRef => "file:" + FileId;
        private Guid _definitionId;
        private readonly Dictionary<string, string> _artifacts = new(StringComparer.Ordinal);

        public static async Task<Fixture> CreateAsync()
        {
            InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            Guid owner = Guid.NewGuid();
            Project Make() => new() { Id = Guid.NewGuid(), Name = "P", OwnerId = owner, OrganizationId = TestTenancy.OrgOf(owner), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            Project a = Make(), b = Make();
            db.Projects.AddRange(a, b);
            await db.SaveChangesAsync();
            Fixture f = new() { Db = db, ProjectId = a.Id, OtherProjectId = b.Id, OwnerId = owner };
            f.FileId = await f.AddFileAsync(a.Id);
            return f;
        }

        public async Task<Guid> AddFileAsync(Guid projectId, string? key = null, DateTime? outputProducedAt = null)
        {
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                OriginalFileName = "v.mp4",
                StorageKey = key ?? $"projects/{projectId}/userFiles/v.mp4",
                MimeType = "video/mp4",
                OutputProducedAt = outputProducedAt
            };
            Db.ProjectFiles.Add(file);
            await Db.SaveChangesAsync();
            return file.Id;
        }

        public async Task<Guid> AddAnalysisAsync(
            Guid projectId, Guid mediaId, bool detect, string artifact, int hoursAgo = 1, string? sourceJson = null)
        {
            if (_definitionId == Guid.Empty)
            {
                _definitionId = Guid.NewGuid();
                Db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = _definitionId, ProjectId = ProjectId, Name = "w", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            }

            Guid exec = Guid.NewGuid(), step = Guid.NewGuid(), result = Guid.NewGuid();
            DateTime at = DateTime.UtcNow.AddHours(-hoursAgo);
            string source = sourceJson ?? "{\"kind\":\"ProjectFile\",\"projectFileId\":\"" + mediaId + "\"}";
            string config = "{\"version\":1,\"source\":" + source
                + ",\"detectInsertRegions\":" + (detect ? "true" : "false") + "}";
            string artifactKey = $"projects/{projectId}/agentFiles/video-analysis/r/{result}.json";
            _artifacts[artifactKey] = artifact.Replace("__FILE__", mediaId.ToString());
            Db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, WorkflowDefinitionId = _definitionId, ProjectId = projectId, OrganizationId = TestTenancy.OrgOf(OwnerId), StartedAt = at });
            Db.WorkflowSteps.Add(new WorkflowStep { Id = step, WorkflowDefinitionId = _definitionId, StepOrder = 1, StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = config });
            Db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = result,
                WorkflowExecutionId = exec,
                WorkflowStepId = step,
                ExecutedAt = at,
                CompletedAt = at,
                ArtifactStorageKey = artifactKey
            });
            await Db.SaveChangesAsync();
            return result;
        }

        public InsertRegionsController Controller()
        {
            Mock<ICurrentUser> user = new();
            user.SetupGet(u => u.UserId).Returns(OwnerId);
            user.SetupGet(u => u.Email).Returns("t@example.com");
            user.SetupGet(u => u.IsAuthenticated).Returns(true);
            user.SetupGet(u => u.OrganizationId).Returns(TestTenancy.OrgOf(OwnerId));
            user.SetupGet(u => u.OrgRole).Returns(OrganizationRole.Member);
            Mock<IFileStorageService> storage = new();
            storage.Setup(s => s.DownloadAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, string key, CancellationToken _) =>
                    Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(
                        _artifacts.TryGetValue(key, out string? artifact) ? artifact : throw new IOException("missing artifact")))));
            return new InsertRegionsController(Db, TestTenancy.Access(Db, user.Object), storage.Object, NullLogger<InsertRegionsController>.Instance);
        }

        public void Dispose() => Db.Dispose();
    }
}
