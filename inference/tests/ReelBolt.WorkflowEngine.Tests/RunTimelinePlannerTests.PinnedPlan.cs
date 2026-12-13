using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// T-206: a graphics plan written by a PinInsert step names server-resolved content (an earlier run's render, a
/// project file id), so the compile composites it as-is; a model-written plan naming the same key is still
/// re-anchored to this run's prefix and never reads the other run's object.
/// </summary>
public partial class RunTimelinePlannerTests
{
    private static StepExecutionContext PinnedPlanContext(string assetKey, StepType planStepType, out Mock<IProjectFileWorkspace> workspace)
    {
        VideoAnalysisArtifact artifact = BuildArtifact(shots: new[] { ("s0", 0.0, 10.0) }, offeredIds: new[] { "s0" });
        artifact = artifact with { InsertRegions = [BuildInsertTrack()], OfferedInsertRegionIds = ["r0"] };

        StepExecutionContext context = CreateGraphicsContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), BuildInsertsPlanJson("r0", assetKey),
            out workspace,
            configOverride: cfg => cfg with { EnableGraphics = false, EnableInserts = true, PrePaddingMs = 0, PostPaddingMs = 0 });
        context.AllSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 3, StepType = planStepType });
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        MockAssetDownload(workspace, assetKey);
        return context;
    }

    [Fact]
    public async Task A_PinInsert_plan_composites_an_earlier_runs_render_as_is()
    {
        string key = PriorRenderKey("author-render.mp4");
        StepExecutionContext context = PinnedPlanContext(key, StepType.PinInsert, out Mock<IProjectFileWorkspace> workspace);

        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        JsonElement inserts = edl.GetProperty("inserts");
        inserts.GetProperty("applied").GetBoolean().Should().BeTrue();
        inserts.GetProperty("appliedInserts")[0].GetProperty("contentOrigin").GetString().Should().Be("pinned");
        workspace.Verify(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_model_written_plan_naming_the_same_key_is_still_re_anchored_and_never_reads_the_other_run()
    {
        string key = PriorRenderKey("author-render.mp4");
        StepExecutionContext context = PinnedPlanContext(key, StepType.Agent, out Mock<IProjectFileWorkspace> workspace);

        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        workspace.Verify(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("other-project")]
    [InlineData("traversal")]
    [InlineData("not-media")]
    public async Task A_PinInsert_plan_key_outside_the_project_or_not_media_is_dropped(string variant)
    {
        string key = variant switch
        {
            "other-project" => $"projects/{Guid.NewGuid()}/outputFiles/{Guid.NewGuid():D}/x.mp4",
            "traversal" => $"projects/{ProjectId}/outputFiles/../../other/x.mp4",
            _ => PriorRenderKey("narration.mp3")
        };
        StepExecutionContext context = PinnedPlanContext(key, StepType.PinInsert, out Mock<IProjectFileWorkspace> workspace);

        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.GetProperty("inserts").GetProperty("droppedInserts")[0].GetProperty("reason").GetString().Should().Be("invalid_asset_storage_key");
        workspace.Verify(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("csam")]
    [InlineData("moderation")]
    public async Task A_PinInsert_plan_key_held_in_quarantine_is_refused_and_never_registered_as_a_file(string kind)
    {
        string key = PriorRenderKey("held-render.mp4");
        StepExecutionContext context = PinnedPlanContext(key, StepType.PinInsert, out Mock<IProjectFileWorkspace> workspace);
        using WorkflowEngineDbContext db = NewProvenanceDbContext();
        db.ProjectFiles.Add(QuarantineTestFile(key, kind == "csam" ? CsamScanStatus.Quarantined : CsamScanStatus.Clean,
            kind == "moderation" ? FileModerationStatus.Quarantined : FileModerationStatus.Unmoderated));
        await db.SaveChangesAsync();

        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e, scopeFactory: ScopeFactoryFor(db, null))
            .PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.GetProperty("inserts").GetProperty("droppedInserts")[0].GetProperty("reason").GetString().Should().Be("content_quarantined");
        workspace.Verify(w => w.RegisterStoredObjectAsync(
            It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
        workspace.Verify(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_PinInsert_plan_key_that_is_not_quarantined_is_still_registered_as_a_file()
    {
        string key = PriorRenderKey("clean-render.mp4");
        StepExecutionContext context = PinnedPlanContext(key, StepType.PinInsert, out Mock<IProjectFileWorkspace> workspace);
        workspace.Setup(w => w.RegisterStoredObjectAsync(
                It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string k, string name, string mime, long size, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category) =>
                new ProjectWorkspaceFile(Guid.NewGuid(), projectId, name, null, category, k, mime, size, DateTime.UtcNow, null));
        using WorkflowEngineDbContext db = NewProvenanceDbContext();
        db.ProjectFiles.Add(QuarantineTestFile(PriorRenderKey("another.mp4"), CsamScanStatus.Quarantined, FileModerationStatus.Unmoderated));
        await db.SaveChangesAsync();

        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e, scopeFactory: ScopeFactoryFor(db, null))
            .PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.GetProperty("inserts").GetProperty("applied").GetBoolean().Should().BeTrue();
        workspace.Verify(w => w.RegisterStoredObjectAsync(
            It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
    }

    private static ProjectFile QuarantineTestFile(string key, CsamScanStatus csam, FileModerationStatus moderation) =>
        new()
        {
            Id = Guid.NewGuid(),
            ProjectId = ProjectId,
            OriginalFileName = System.IO.Path.GetFileName(key),
            StorageKey = key,
            MimeType = "video/mp4",
            CsamStatus = csam,
            ModerationStatus = moderation
        };
}
