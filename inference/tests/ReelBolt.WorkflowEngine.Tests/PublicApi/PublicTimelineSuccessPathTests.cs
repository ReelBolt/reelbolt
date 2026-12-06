using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Background;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Tests.Agents;
using ReelBolt.WorkflowEngine.Tests.Outputs;
using ReelBolt.WorkflowEngine.Tests.Video.Events;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>The timeline and media routes answer a real 2xx through the real tools and the public invoker's own answer parsing.</summary>
public sealed class PublicTimelineSuccessPathTests
{
    private sealed class ToolsInvoker(Func<AssistantToolContext, IReadOnlyList<AIFunction>> tools) : IPublicToolInvoker
    {
        public Task<JsonObject> InvokeAsync(string tool, Guid projectId, Guid? timelineId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct) =>
            PublicToolInvoker.RunToolAsync(
                tools(new AssistantToolContext(Guid.NewGuid(), projectId, null, null, ExecutionInitiator.Api, EditTimelineId: timelineId, ClientLabel: PublicToolInvoker.ClientLabel)),
                tool, arguments, ct);
    }

    private static PublicTimelineActionsController Timeline(InferenceApiDbContext db, IProjectAccessService access, McpTimelineToolFactory factory) =>
        new(access,
            new PublicToolInvoker(
                db, Mock.Of<ReelBolt.Inference.Api.Services.Workflows.IWorkflowEditDiffService>(),
                Mock.Of<ReelBolt.Inference.Api.Services.Workflows.IWorkflowExecutionService>(),
                Mock.Of<ReelBolt.Inference.Api.Services.Workflows.IAssistantExecutionGuard>(),
                new FakeUser(Guid.Empty, OrganizationRole.Member, Guid.NewGuid()), new ServiceCollection().BuildServiceProvider(), factory),
            db)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static PublicMediaController Media(
        InferenceApiDbContext db, IProjectAccessService access, Func<AssistantToolContext, IReadOnlyList<AIFunction>> tools) =>
        new(access, new MediaAnalysisReader(db, access), new ProjectTranscriptReader(db, access), new ToolsInvoker(tools))
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static int Status(ActionResult r) => ((ObjectResult)r).StatusCode ?? 200;

    private static string Text(ActionResult r) => JsonSerializer.Serialize(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonElement Body(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonElement Marker() => JsonSerializer.SerializeToElement(new
    {
        type = "addMarker",
        marker = new { id = Guid.NewGuid(), frame = 15, name = "m", color = (string?)null, note = (string?)null, durationFrames = (int?)null }
    });

    private static async Task<(InferenceApiDbContext Db, Guid Project, McpTimelineStagingTests.Fixture Fixture, McpTimelineStagingTests.FakeAccess Access)> StagingAsync()
    {
        InferenceApiDbContext db = McpTimelineStagingTests.Db();
        Guid project = Guid.NewGuid();
        McpTimelineStagingTests.Fixture fixture = await McpTimelineStagingTests.SeedAsync(db, project);
        return (db, project, fixture, new McpTimelineStagingTests.FakeAccess(project));
    }

    [Fact]
    public async Task Item_and_reject_answer_200()
    {
        (InferenceApiDbContext db, Guid project, McpTimelineStagingTests.Fixture fx, McpTimelineStagingTests.FakeAccess access) = await StagingAsync();
        PublicTimelineActionsController c = Timeline(db, access,
            new McpTimelineToolFactory(db, access, new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance, Mock.Of<IFileStorageService>()));

        ActionResult item = await c.GetItem(project, fx.TimelineId, "i1", default);
        ActionResult ops = await c.ApplyOps(project, fx.TimelineId, new PublicTimelineOpsRequest(1, [Marker()]), default);
        Guid set = Guid.Parse(JsonDocument.Parse(Text(ops)).RootElement.GetProperty("changeSetId").GetString()!);
        ActionResult rejected = await c.RejectChanges(project, fx.TimelineId, new PublicTimelineChangesRejectRequest(set), default);

        Status(item).Should().Be(200, Text(item));
        Text(item).Should().Contain("i1");
        Status(ops).Should().Be(200, Text(ops));
        Body(ops).GetProperty("staged").GetInt32().Should().Be(1);
        Status(rejected).Should().Be(200, Text(rejected));
        Text(rejected).Should().Contain(set.ToString());
    }

    [Fact]
    public async Task Follow_and_region_effect_answer_200_with_an_analysis()
    {
        (InferenceApiDbContext db, Guid project, McpTimelineStagingTests.Fixture fx, McpTimelineStagingTests.FakeAccess access) = await StagingAsync();
        await McpTimelineStagingTests.SeedAnalysisAsync(db, project, fx.VideoFile);
        PublicTimelineActionsController c = Timeline(db, access, new McpTimelineToolFactory(
            db, access, new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            McpTimelineStagingTests.ArtifactStorage(project, McpTimelineStagingTests.ArtifactJson(fx.VideoFile)).Object));

        ActionResult follow = await c.Follow(project, fx.TimelineId, new PublicTimelineFollowRequest("g1", "i1"), default);
        Status(follow).Should().Be(200, Text(follow));
        Body(follow).GetProperty("appliedCount").GetInt32().Should().BeGreaterThan(0);
        await c.RejectChanges(project, fx.TimelineId, new PublicTimelineChangesRejectRequest(null), default);
        ActionResult effect = await c.RegionEffect(project, fx.TimelineId, new PublicTimelineRegionEffectRequest("g1", "i1", "blur"), default);
        Status(effect).Should().Be(200, Text(effect));
        Body(effect).GetProperty("appliedCount").GetInt32().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Pin_answers_200_with_an_analysed_screen()
    {
        InferenceApiDbContext db = PinScreenToolTests.Db();
        Guid project = Guid.NewGuid();
        PinScreenToolTests.Fixture fx = await PinScreenToolTests.SeedAsync(db, project);
        PinScreenToolTests.FakeAccess access = new(project);
        PublicTimelineActionsController c = Timeline(db, access, PinScreenToolTests.Factory(db, fx, PinScreenToolTests.ArtifactStorage(fx).Object));

        ActionResult pin = await c.Pin(project, fx.TimelineId, new PublicTimelinePinRequest("r0", "i1", $"ProjectFile:{fx.ContentFile}"), default);

        Status(pin).Should().Be(200, Text(pin));
        Body(pin).GetProperty("appliedCount").GetInt32().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Silence_trim_answers_200_with_a_silence_analysis()
    {
        InferenceApiDbContext db = McpSilenceTrimTests.Db();
        McpSilenceTrimTests.Seeded seeded = await McpSilenceTrimTests.SeedAsync(db);
        await McpSilenceTrimTests.SeedSilenceAsync(db, seeded, McpSilenceTrimTests.SourceA, (1.0, 2.0));
        McpSilenceTrimTests.FakeAccess access = new(new Dictionary<Guid, ProjectPermission> { [seeded.ProjectId] = ProjectPermission.Edit });
        PublicTimelineActionsController c = Timeline(db, access, McpSilenceTrimTests.Factory(db, seeded.ProjectId));
        JsonElement policy = JsonSerializer.SerializeToElement(new { mode = "Mute", minSilenceMs = 300 });

        ActionResult trim = await c.SilenceTrim(seeded.ProjectId, seeded.TimelineId, new PublicTimelineSilenceTrimRequest(1, policy), default);

        Status(trim).Should().Be(200, Text(trim));
        Body(trim).GetProperty("changeSetId").GetString().Should().NotBeNullOrEmpty();
    }

    private static (PublicMediaController Media, InferenceApiDbContext Db, McpSilenceTrimTests.Seeded Seeded) BeatsRig(
        InferenceApiDbContext db, McpSilenceTrimTests.Seeded seeded)
    {
        McpSilenceTrimTests.FakeAccess access = new(new Dictionary<Guid, ProjectPermission> { [seeded.ProjectId] = ProjectPermission.Edit });
        IFileStorageService storage = Mock.Of<IFileStorageService>();
        AssistantOutputTools output = new(
            db, Mock.Of<IConfirmationTokenService>(), access, Mock.Of<IOutputDescriber>(), storage, Mock.Of<IStorageObjectCopier>(),
            Mock.Of<IPublishEndpoint>(), Mock.Of<IBackgroundTaskQueue<FileSummarizationTask>>());
        return (Media(db, access, c => output.GetTools(c)), db, seeded);
    }

    [Fact]
    public async Task Analysis_and_transcript_answer_200_and_beats_answers_the_stored_grid()
    {
        InferenceApiDbContext db = McpSilenceTrimTests.Db();
        McpSilenceTrimTests.Seeded seeded = await McpSilenceTrimTests.SeedAsync(db);
        await McpSilenceTrimTests.SeedSilenceAsync(db, seeded, McpSilenceTrimTests.SourceA, (1.0, 2.0));
        await McpSilenceTrimTests.SeedTranscriptAsync(db, seeded, McpSilenceTrimTests.SourceA, [], [(0.8, 1.5), (2.0, 2.5)]);
        await McpSilenceTrimTests.SeedAnalysisAsync(db, seeded, McpSilenceTrimTests.SourceA, MediaAnalysisKinds.Beats,
            MediaAnalysisJson.Serialize(new AnalysisBeatsResult(
                120, 0.5, 0, 0, 4, [0.0, 0.5, 1.0, 1.5, 2.0, 2.5, 3.0, 3.5, 4.0], 0, 4.0, 4.0, null, null, 0.9, true, "steady", 0, 0, false)));
        (PublicMediaController media, _, _) = BeatsRig(db, seeded);
        string file = $"file:{McpSilenceTrimTests.SourceA}";

        ActionResult analysis = await media.GetAnalysis(seeded.ProjectId, file, "silences", null, null, null, null, default);
        ActionResult transcript = await media.GetTranscript(seeded.ProjectId, file, 0, 5, null, null, default);
        ActionResult beats = await media.GetBeats(seeded.ProjectId, McpSilenceTrimTests.SourceA.ToString("D"), default);

        Status(analysis).Should().Be(200, Text(analysis));
        Status(transcript).Should().Be(200, Text(transcript));
        Status(beats).Should().Be(200, Text(beats));
        Body(beats).GetProperty("status").GetString().Should().Be("ready");
        Body(beats).GetProperty("bpm").GetDouble().Should().Be(120);
        Body(beats).GetProperty("barTimesSec").GetArrayLength().Should().BeGreaterThan(0);
        Text(beats).Should().NotContain("sourceDigest");
    }

    [Theory]
    [InlineData("ready", 200)]
    [InlineData("degraded", 200)]
    [InlineData("unreadable", 409)]
    public async Task A_beats_get_is_answered_from_the_stored_grid_and_never_calls_a_tool(string stored, int expected)
    {
        InferenceApiDbContext db = McpSilenceTrimTests.Db();
        McpSilenceTrimTests.Seeded seeded = await McpSilenceTrimTests.SeedAsync(db);
        string json = stored == "unreadable"
            ? "not json"
            : MediaAnalysisJson.Serialize(new AnalysisBeatsResult(
                120, 0.5, 0, 0, 4, [0.0, 0.5, 1.0, 1.5, 2.0, 2.5, 3.0, 3.5, 4.0], 0, 4.0, 4.0, null, null, 0.9, true, "steady", 0, 0, stored == "degraded"));
        await McpSilenceTrimTests.SeedAnalysisAsync(db, seeded, McpSilenceTrimTests.SourceA, MediaAnalysisKinds.Beats, json);
        McpSilenceTrimTests.FakeAccess access = new(new Dictionary<Guid, ProjectPermission> { [seeded.ProjectId] = ProjectPermission.Edit });
        Mock<IPublicToolInvoker> tools = new(MockBehavior.Strict);
        PublicMediaController media = new(access, new MediaAnalysisReader(db, access), new ProjectTranscriptReader(db, access), tools.Object)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        ActionResult beats = await media.GetBeats(seeded.ProjectId, McpSilenceTrimTests.SourceA.ToString("D"), default);

        Status(beats).Should().Be(expected, Text(beats));
        if (expected == 200)
        {
            Body(beats).GetProperty("bpm").GetDouble().Should().Be(120);
            Body(beats).GetProperty("barTimesSec").GetArrayLength().Should().Be(3);
        }

        tools.Verify(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
            It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 409)]
    public async Task A_stored_analysis_of_a_csam_quarantined_file_is_the_same_409_on_analysis_transcript_and_beats(bool quarantined, int expected)
    {
        InferenceApiDbContext db = McpSilenceTrimTests.Db();
        McpSilenceTrimTests.Seeded seeded = await McpSilenceTrimTests.SeedAsync(db);
        await McpSilenceTrimTests.SeedSilenceAsync(db, seeded, McpSilenceTrimTests.SourceA, (1.0, 2.0));
        await McpSilenceTrimTests.SeedTranscriptAsync(db, seeded, McpSilenceTrimTests.SourceA, [], [(0.8, 1.5), (2.0, 2.5)]);
        await McpSilenceTrimTests.SeedAnalysisAsync(db, seeded, McpSilenceTrimTests.SourceA, MediaAnalysisKinds.Beats,
            MediaAnalysisJson.Serialize(new AnalysisBeatsResult(
                120, 0.5, 0, 0, 4, [0.0, 0.5, 1.0, 1.5, 2.0, 2.5, 3.0, 3.5, 4.0], 0, 4.0, 4.0, null, null, 0.9, true, "steady", 0, 0, false)));
        if (quarantined)
        {
            (await db.ProjectFiles.SingleAsync(f => f.Id == McpSilenceTrimTests.SourceA)).CsamStatus = CsamScanStatus.Quarantined;
            await db.SaveChangesAsync();
        }

        (PublicMediaController media, _, _) = BeatsRig(db, seeded);
        string file = $"file:{McpSilenceTrimTests.SourceA}";

        ActionResult analysis = await media.GetAnalysis(seeded.ProjectId, file, "silences", null, null, null, null, default);
        ActionResult transcript = await media.GetTranscript(seeded.ProjectId, file, 0, 5, null, null, default);
        ActionResult beats = await media.GetBeats(seeded.ProjectId, McpSilenceTrimTests.SourceA.ToString("D"), default);

        new[] { analysis, transcript, beats }.Select(Status).Should().AllBeEquivalentTo(expected);
        if (quarantined)
            new[] { analysis, transcript, beats }.Select(Text).Should().OnlyContain(t => t.Contains("analysis_not_ready") && !t.Contains("sourceDigest"));
    }

    [Fact]
    public async Task Beats_without_an_analysis_is_409_and_a_get_starts_nothing()
    {
        InferenceApiDbContext db = McpSilenceTrimTests.Db();
        McpSilenceTrimTests.Seeded seeded = await McpSilenceTrimTests.SeedAsync(db);
        (PublicMediaController media, _, _) = BeatsRig(db, seeded);

        ActionResult beats = await media.GetBeats(seeded.ProjectId, McpSilenceTrimTests.SourceA.ToString("D"), default);

        Status(beats).Should().Be(409, Text(beats));
        Body(beats).GetProperty("error").GetProperty("code").GetString().Should().Be("analysis_not_ready");
        (await db.MediaAnalysisRequests.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Video_events_and_a_window_answer_200_for_an_analysed_project()
    {
        using OutputsWorld w = new();
        WorkflowStep step = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = w.Step.WorkflowDefinitionId, AgentDefinitionId = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze };
        string key = $"projects/{w.Project.Id}/agentFiles/video-analysis/{w.Execution.Id}/step-1-analysis.json";
        w.Db.WorkflowSteps.Add(step);
        w.Db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = w.Execution.Id,
            WorkflowStepId = step.Id,
            Status = StepStatus.Completed,
            ArtifactStorageKey = key,
            CompletedAt = OutputsWorld.Now.UtcDateTime
        });
        w.Db.SaveChanges();
        w.Storage.Objects[key] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(VideoEventOutlineTests.Artifact(300), VideoEventReader.ArtifactJsonOptions));
        IProjectAccessService access = TestTenancy.Access(w.Db, new OutputsUser(w.UserId, w.OrgId));
        AssistantVideoEventsTools events = new(w.Db, access, w.Storage, NullLogger<AssistantVideoEventsTools>.Instance);
        PublicMediaController media = Media(w.Db, access, c => events.GetTools(c));

        ActionResult list = await media.ListVideoEvents(w.Project.Id, null, null, 10, null, null, default);
        ActionResult window = await media.DescribeVideoWindow(w.Project.Id, new PublicVideoEventsWindowRequest("e2", "e12"), default);

        Status(list).Should().Be(200, Text(list));
        Body(list).GetProperty("events").GetArrayLength().Should().BeGreaterThan(0);
        Status(window).Should().Be(200, Text(window));
        Body(window).GetProperty("eventCount").GetInt32().Should().Be(11);
    }

    [Fact]
    public async Task Create_from_a_run_looks_up_the_step_and_answers_201_with_the_new_timeline()
    {
        InferenceApiDbContext db = McpTimelineToolsTests.Db();
        Guid project = Guid.NewGuid();
        db.Projects.Add(new Project { Id = project, Name = "P" });
        ProjectFile video = McpTimelineToolsTests.ProjectFileOf(project, "shoot.mp4", "sources/shoot.mp4");
        db.ProjectFiles.Add(video);
        await db.SaveChangesAsync();
        string manifestKey = $"projects/{project}/outputFiles/manifest.json";
        WorkflowStepResult seed = await McpTimelineToolsTests.SeedRunAsync(db, project, manifestKey);
        TimelineManifest manifest = McpTimelineToolsTests.ManifestOf(project, seed.WorkflowExecutionId, video.StorageKey);
        McpTimelineToolsTests.FakeAccess access = new(new Dictionary<Guid, ProjectPermission> { [project] = ProjectPermission.Edit });
        McpTimelineToolFactory factory = McpTimelineToolsTests.FactoryWithStorage(
            db, McpTimelineToolsTests.StorageWith(project, manifestKey, JsonSerializer.Serialize(manifest, EditTimelineJson.Options)),
            (project, ProjectPermission.Edit));
        PublicTimelineActionsController c = Timeline(db, access, factory);

        ActionResult created = await c.CreateFromRun(
            project, new PublicTimelineFromRunRequest(new PublicTimelineRunSource(seed.WorkflowExecutionId, null), "From the run"), default);

        Status(created).Should().Be(201, Text(created));
        Guid id = Guid.Parse(Body(created).GetProperty("editTimelineId").GetString()!);
        Body(created).GetProperty("revision").GetInt32().Should().Be(1);
        (await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == id)).SeedStepResultId.Should().Be(seed.Id);
    }
}
