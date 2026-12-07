#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Projects;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Tests.Agents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Uploads;

public class SampleProjectTests
{
    private sealed class User(Guid id, Guid? organizationId, bool verified = true) : ICurrentUser
    {
        public Guid UserId { get; } = id;
        public string Email => "u@example.com";
        public bool IsAuthenticated => true;
        public bool IsPlatformAdmin => false;
        public Guid? OrganizationId { get; } = organizationId;
        public OrganizationRole? OrgRole { get; } = OrganizationRole.Member;
        public bool EmailVerified { get; } = verified;
    }

    private readonly UrlImportHarness _harness = new();

    private SampleProjectController Controller(bool openBeta, bool verified = true, InferenceApiDbContext? db = null, IPlanGateService? planGate = null, ILogger<SampleProjectController>? logger = null)
    {
        db ??= _harness.Db;
        User user = new(Guid.NewGuid(), _harness.Project.OrganizationId, verified);
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OpenBeta:Enabled"] = openBeta ? "true" : "false" })
            .Build();
        return new SampleProjectController(
            db, user, TestTenancy.Access(db, user),
            new ProjectCreationService(db, user, AssistantToolTestFactory.TemplateProvisioning(db)),
            _harness.Storage, configuration, planGate, logger);
    }

    [Fact]
    public async Task Switch_off_answers_404_and_creates_nothing()
    {
        ActionResult<SampleProjectResponse> result = await Controller(openBeta: false).Create(CancellationToken.None);

        ((ObjectResult)result.Result!).StatusCode.Should().Be(404);
        (await _harness.Db.Projects.CountAsync(p => p.Description == SampleProjectController.ProjectDescription)).Should().Be(0);
        _harness.Storage.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task Open_beta_creates_a_project_with_a_clip_and_finished_results_and_queues_no_analysis()
    {
        ActionResult<SampleProjectResponse> result = await Controller(openBeta: true).Create(CancellationToken.None);

        ObjectResult created = result.Result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(201);
        SampleProjectResponse body = created.Value.Should().BeOfType<SampleProjectResponse>().Subject;
        body.Created.Should().BeTrue();
        Project project = await _harness.Db.Projects.SingleAsync(p => p.Id == body.ProjectId);
        project.AnalyzeOnUpload.Should().BeFalse();
        List<ProjectFile> files = await _harness.Db.ProjectFiles.Where(f => f.ProjectId == body.ProjectId).ToListAsync();
        files.Select(f => f.OriginalFileName).Should().BeEquivalentTo(["Sample clip.mp4", "Sample results.md"]);
        files.Should().OnlyContain(f => f.SummaryStatus == SummaryStatus.Done && f.AgentSummary != null);
        files.Single(f => f.OriginalFileName == "Sample results.md").Category.Should().Be("agentFiles");
        _harness.Storage.Objects.Should().HaveCount(2);
        _harness.Effects.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repeat_returns_the_same_project_and_stores_nothing_more()
    {
        SampleProjectController controller = Controller(openBeta: true);
        SampleProjectResponse first = (SampleProjectResponse)((ObjectResult)(await controller.Create(CancellationToken.None)).Result!).Value!;

        ActionResult<SampleProjectResponse> again = await controller.Create(CancellationToken.None);

        SampleProjectResponse second = again.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<SampleProjectResponse>().Subject;
        second.ProjectId.Should().Be(first.ProjectId);
        second.Created.Should().BeFalse();
        _harness.Storage.Objects.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_unverified_email_is_refused()
    {
        ActionResult<SampleProjectResponse> result = await Controller(openBeta: true, verified: false).Create(CancellationToken.None);

        ((ObjectResult)result.Result!).StatusCode.Should().BeOneOf(403, 409);
        _harness.Storage.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task A_description_set_to_the_marker_on_another_project_is_not_the_sample()
    {
        _harness.Project.Description = SampleProjectController.ProjectDescription;
        await _harness.Db.SaveChangesAsync();

        ActionResult<SampleProjectResponse> result = await Controller(openBeta: true).Create(CancellationToken.None);

        ObjectResult created = result.Result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(201);
        ((SampleProjectResponse)created.Value!).ProjectId.Should().NotBe(_harness.Project.Id);
        (await _harness.Db.ProjectFiles.CountAsync(f => f.ProjectId == _harness.Project.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_first_calls_create_one_sample_project()
    {
        InferenceApiDbContext[] contexts = Enumerable.Range(0, 4).Select(_ => new InferenceApiDbContext(_harness.DbOptions)).ToArray();

        ActionResult<SampleProjectResponse>[] results = await Task.WhenAll(
            contexts.Select(c => Task.Run(() => Controller(openBeta: true, db: c).Create(CancellationToken.None))));

        results.Select(r => ((SampleProjectResponse)((ObjectResult)r.Result!).Value!).ProjectId).Distinct().Should().HaveCount(1);
        results.Count(r => ((SampleProjectResponse)((ObjectResult)r.Result!).Value!).Created).Should().Be(1);
        (await _harness.Db.ProjectFiles.Where(f => f.SourceKind == "sample_project").Select(f => f.ProjectId).Distinct().CountAsync()).Should().Be(1);
        _harness.Storage.Objects.Should().HaveCount(2);
        _harness.Effects.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task Renaming_the_results_file_does_not_allow_a_second_sample()
    {
        SampleProjectController controller = Controller(openBeta: true);
        SampleProjectResponse first = (SampleProjectResponse)((ObjectResult)(await controller.Create(CancellationToken.None)).Result!).Value!;
        foreach (ProjectFile file in _harness.Db.ProjectFiles.Where(f => f.ProjectId == first.ProjectId && f.OriginalFileName == "Sample results.md"))
            file.OriginalFileName = "renamed.md";
        await _harness.Db.SaveChangesAsync();

        ActionResult<SampleProjectResponse> again = await controller.Create(CancellationToken.None);

        again.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<SampleProjectResponse>()
            .Which.ProjectId.Should().Be(first.ProjectId);
        (await _harness.Db.Projects.CountAsync(p => p.Name == SampleProjectController.ProjectName)).Should().Be(1);
    }

    [Fact]
    public async Task Deleting_only_the_results_file_does_not_allow_a_second_sample()
    {
        SampleProjectController controller = Controller(openBeta: true);
        SampleProjectResponse first = (SampleProjectResponse)((ObjectResult)(await controller.Create(CancellationToken.None)).Result!).Value!;
        _harness.Db.ProjectFiles.RemoveRange(_harness.Db.ProjectFiles.Where(f => f.OriginalFileName == "Sample results.md"));
        await _harness.Db.SaveChangesAsync();

        ActionResult<SampleProjectResponse> again = await controller.Create(CancellationToken.None);

        again.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<SampleProjectResponse>()
            .Which.ProjectId.Should().Be(first.ProjectId);
    }

    [Fact]
    public async Task Over_the_storage_quota_answers_413_and_creates_nothing()
    {
        Mock<IPlanGateService> gate = new();
        gate.Setup(g => g.CheckUploadAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlanGateViolation("STORAGE_QUOTA_EXCEEDED", "storage", "full", 413));
        int projectsBefore = await _harness.Db.Projects.CountAsync();

        ActionResult<SampleProjectResponse> result = await Controller(openBeta: true, planGate: gate.Object).Create(CancellationToken.None);

        ((ObjectResult)result.Result!).StatusCode.Should().Be(413);
        (await _harness.Db.Projects.CountAsync()).Should().Be(projectsBefore);
        _harness.Storage.Uploads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_second_upload_deletes_the_blobs_already_stored_and_leaves_no_sample_file_rows()
    {
        int projectsBefore = await _harness.Db.Projects.CountAsync();
        _harness.Storage.FailUploadNumber = 2;

        Func<Task> act = () => Controller(openBeta: true).Create(CancellationToken.None);

        await act.Should().ThrowAsync<System.IO.IOException>();
        _harness.Storage.DeletedKeys.Should().BeEquivalentTo(_harness.Storage.Uploads.Select(u => u.Key));
        (await _harness.Db.ProjectFiles.CountAsync(f => f.SourceKind == "sample_project")).Should().Be(0);
    }

    [Fact]
    public async Task A_blob_that_cannot_be_deleted_after_a_failed_upload_is_logged_as_a_warning_without_hiding_the_failure()
    {
        _harness.Storage.FailUploadNumber = 2;
        _harness.Storage.OnDelete = (_, _) => throw new System.IO.IOException("delete refused");
        CapturingLogger<SampleProjectController> logger = new();

        Func<Task> act = () => Controller(openBeta: true, logger: logger).Create(CancellationToken.None);

        (await act.Should().ThrowAsync<System.IO.IOException>()).WithMessage("storage refused the upload");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("Could not delete"));
    }
}
