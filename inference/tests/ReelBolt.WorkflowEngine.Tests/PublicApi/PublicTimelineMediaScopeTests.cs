using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using MassTransit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Avatars;
using ReelBolt.Inference.Api.Services.Background;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Tests.Billing;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>The tool-backed media routes answer the app's refusals as refusals, through the real tools and the public invoker's own answer parsing.</summary>
public sealed class PublicTimelineMediaScopeTests
{
    private sealed class RealToolsInvoker(Func<AssistantToolContext, IReadOnlyList<AIFunction>> tools, ICurrentUser user) : IPublicToolInvoker
    {
        public Task<JsonObject> InvokeAsync(string tool, Guid projectId, Guid? timelineId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct) =>
            PublicToolInvoker.RunToolAsync(
                tools(new AssistantToolContext(user.UserId, projectId, null, null, ExecutionInitiator.Api, EditTimelineId: timelineId, ClientLabel: PublicToolInvoker.ClientLabel)),
                tool, arguments, ct);
    }

    private sealed record MediaRig(InferenceApiDbContext Db, PublicMediaController Controller, Guid ProjectA, Guid ProjectB);

    private static async Task<MediaRig> MediaAsync(Action<InferenceApiDbContext, Guid, Guid, Guid> seed)
    {
        InferenceApiDbContext db = NewDb();
        Guid org = Guid.NewGuid(), userId = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid();
        foreach (Guid id in new[] { a, b })
            db.Projects.Add(new Project
            {
                Id = id,
                Name = "P",
                OwnerId = userId,
                OrganizationId = org,
                Status = ProjectStatus.Draft,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        seed(db, a, b, userId);
        await db.SaveChangesAsync();

        FakeUser user = new(org, OrganizationRole.Member, userId);
        ProjectAccessService access = new(db, user, new FakeKeyContext(Guid.NewGuid(), null));
        IFileStorageService storage = Mock.Of<IFileStorageService>();
        AssistantOutputTools output = new(
            db, Mock.Of<IConfirmationTokenService>(), access, Mock.Of<IOutputDescriber>(), storage, Mock.Of<IStorageObjectCopier>(),
            Mock.Of<IPublishEndpoint>(), Mock.Of<IBackgroundTaskQueue<FileSummarizationTask>>());
        AssistantVideoEventsTools events = new(db, access, storage, NullLogger<AssistantVideoEventsTools>.Instance);
        RealToolsInvoker invoker = new(c => [.. output.GetTools(c), .. events.GetTools(c)], user);
        PublicMediaController controller = new(access, new MediaAnalysisReader(db, access), new ProjectTranscriptReader(db, access), invoker)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return new MediaRig(db, controller, a, b);
    }

    private static ProjectFile File(Guid project, Guid id, FileModerationStatus moderation = FileModerationStatus.Clean) => new()
    {
        Id = id,
        ProjectId = project,
        OriginalFileName = "m.mp3",
        MimeType = "audio/mpeg",
        StorageKey = $"projects/{project}/userFiles/m.mp3",
        ModerationStatus = moderation
    };

    private static int Status(ActionResult r) => ((ObjectResult)r).StatusCode ?? 200;

    [Fact]
    public async Task Beats_for_a_file_of_another_project_inside_an_allowed_project_is_404()
    {
        Guid foreign = Guid.NewGuid();
        MediaRig rig = await MediaAsync((db, a, b, _) => db.ProjectFiles.Add(File(b, foreign)));

        Status(await rig.Controller.GetBeats(rig.ProjectA, foreign.ToString("D"), CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task Beats_for_a_quarantined_file_is_a_refusal_not_a_200()
    {
        Guid file = Guid.NewGuid();
        MediaRig rig = await MediaAsync((db, a, b, _) => db.ProjectFiles.Add(File(a, file, FileModerationStatus.Quarantined)));

        ActionResult r = await rig.Controller.GetBeats(rig.ProjectA, file.ToString("D"), CancellationToken.None);

        Status(r).Should().Be(409);
        JsonSerializer.Serialize(((ObjectResult)r).Value).Should().Contain("analysis_not_ready").And.NotContain("sourceDigest");
    }

    [Fact]
    public async Task Analysis_and_transcript_for_a_quarantined_file_are_the_same_409_analysis_not_ready()
    {
        Guid file = Guid.NewGuid();
        MediaRig rig = await MediaAsync((db, a, b, _) => db.ProjectFiles.Add(File(a, file, FileModerationStatus.Quarantined)));

        ActionResult analysis = await rig.Controller.GetAnalysis(rig.ProjectA, $"file:{file:D}", "beats", null, null, null, null, CancellationToken.None);
        ActionResult transcript = await rig.Controller.GetTranscript(rig.ProjectA, $"file:{file:D}", 0, 10, null, null, CancellationToken.None);

        foreach (ActionResult r in new[] { analysis, transcript })
        {
            Status(r).Should().Be(409);
            JsonSerializer.Serialize(((ObjectResult)r).Value).Should().Contain("analysis_not_ready").And.NotContain("sourceDigest");
        }
    }

    [Fact]
    public async Task Video_events_for_a_run_of_another_project_is_404_and_so_is_a_window()
    {
        Guid foreignRun = Guid.NewGuid();
        MediaRig rig = await MediaAsync((db, a, b, _) => db.WorkflowExecutions.Add(new WorkflowExecution { Id = foreignRun, ProjectId = b }));

        Status(await rig.Controller.ListVideoEvents(rig.ProjectA, null, null, null, null, foreignRun, CancellationToken.None)).Should().Be(404);
        Status(await rig.Controller.DescribeVideoWindow(
            rig.ProjectA, new PublicVideoEventsWindowRequest("e1", "e2", foreignRun), CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public void A_top_level_error_or_code_without_ok_is_a_refusal_and_a_plain_answer_is_not()
    {
        PublicToolAnswer.IsOk(new JsonObject { ["error"] = "file not found" }).Should().BeFalse();
        PublicToolAnswer.IsOk(new JsonObject { ["code"] = "OUTPUT_UNAVAILABLE" }).Should().BeFalse();
        PublicToolAnswer.IsOk(new JsonObject { ["ok"] = true, ["code"] = "X" }).Should().BeTrue();
        PublicToolAnswer.IsOk(new JsonObject { ["status"] = "ready", ["bpm"] = 120 }).Should().BeTrue();
        PublicToolAnswer.ToRefusal(new JsonObject { ["error"] = "file not found" }).Status.Should().Be(404);
        PublicToolAnswer.ToRefusal(new JsonObject { ["error"] = "x", ["code"] = "CONTENT_BLOCKED" }).Status.Should().Be(403);
        PublicToolAnswer.ToRefusal(new JsonObject { ["error"] = "x", ["code"] = "OUTPUT_UNAVAILABLE" }).Status.Should().Be(403);
    }

    private sealed class RecordingEgress(IMediaEgressCallPermission inner) : IMediaEgressCallPermission
    {
        public List<(MediaEgressVia Via, string? Grantor)> Calls { get; } = [];

        public async ValueTask<string?> GrantorAsync(MediaEgressCall call, CancellationToken ct)
        {
            string? grantor = await inner.GrantorAsync(call, ct);
            Calls.Add((call.Via, grantor));
            return grantor;
        }
    }

    [Fact]
    public async Task A_proposal_through_the_public_route_sends_no_media_even_with_the_users_mcp_switch_on()
    {
        InferenceApiDbContext db = NewDb();
        Guid org = Guid.NewGuid(), userId = Guid.NewGuid(), project = Guid.NewGuid(), timeline = Guid.NewGuid();
        db.Projects.Add(new Project
        {
            Id = project,
            Name = "P",
            OwnerId = userId,
            OrganizationId = org,
            Status = ProjectStatus.Draft,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        db.ApplicationUsers.Add(new ApplicationUser
        {
            Id = userId,
            Email = "a@example.com",
            DisplayName = "A",
            EmailVerifiedAt = DateTime.UtcNow,
            McpMediaEgressEnabled = true
        });
        EditTimeline document = new(
            id: timeline, projectId: project, name: "Cut",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, [])],
            markers: Array.Empty<Marker>());
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timeline,
            ProjectId = project,
            Name = "Cut",
            Revision = 1,
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options)
        });
        await db.SaveChangesAsync();

        FakeUser user = new(org, OrganizationRole.Member, userId);
        ProjectAccessService access = new(db, user, new FakeKeyContext(Guid.NewGuid(), null));
        RecordingEgress egress = new(new MediaEgressCallPermission(db));
        Mock<IAgentChatClientProvider> chat = new();
        chat.Setup(c => c.ResolveProviderAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<ResolvedInferenceProvider?>(
                new ResolvedInferenceProvider(Guid.NewGuid(), "platform", InferenceProviderKind.Anthropic, "http://x", "claude-test", "", 30)));
        McpTimelineToolFactory factory = new(
            db, access, new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance, Mock.Of<IFileStorageService>(),
            Mock.Of<IEditorAgentLoop>(), Mock.Of<IOptionsMonitor<EditorAgentsOptions>>(m => m.CurrentValue == new EditorAgentsOptions()),
            new FakeNonWorkflowCharges(), egress, new EditProposalRateLimiter(Options.Create(new EditProposalOptions())), chat.Object);
        PublicToolInvoker invoker = new(
            db, Mock.Of<ReelBolt.Inference.Api.Services.Workflows.IWorkflowEditDiffService>(),
            Mock.Of<ReelBolt.Inference.Api.Services.Workflows.IWorkflowExecutionService>(), Mock.Of<ReelBolt.Inference.Api.Services.Workflows.IAssistantExecutionGuard>(),
            user, Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection()), factory);
        PublicTimelineActionsController controller = new(access, invoker, db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        ActionResult r = await controller.Propose(project, timeline, new PublicTimelineProposalRequest("colour", "warmer"), CancellationToken.None);

        Status(r).Should().Be(200, JsonSerializer.Serialize(((ObjectResult)r).Value));
        egress.Calls.Should().NotBeEmpty();
        egress.Calls.Should().OnlyContain(c => c.Via == MediaEgressVia.PublicApi && c.Grantor == null);
        JsonSerializer.Serialize(((ObjectResult)r).Value).Should().Contain("Media sending is off");
    }
}
