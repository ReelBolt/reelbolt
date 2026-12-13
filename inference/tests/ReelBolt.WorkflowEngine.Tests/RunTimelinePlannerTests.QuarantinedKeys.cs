using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly RunTimelineStepConfig QuarantineDefaults = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0);

    private static ResolvedOverlay GraphicAssetOverlay(string key) =>
        new("p1", "Title", "", "", 1000, "Normal", 2, 4, new VideoAnalysisRect(0, 0, 1, 1), "#fff", "/tmp/g.png", RenderedAssetStorageKey: key);

    private static Mock<IProjectFileWorkspace> GraphicAssetWorkspace(string key)
    {
        Mock<IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ProjectWorkspaceFile>());
        workspace.Setup(w => w.RegisterStoredObjectAsync(
                It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string k, string name, string mime, long size, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category) =>
                new ProjectWorkspaceFile(Guid.NewGuid(), projectId, name, null, category, k, mime, size, DateTime.UtcNow, null));
        return workspace;
    }

    private static void VerifyRegistered(Mock<IProjectFileWorkspace> workspace, string key, Times times) =>
        workspace.Verify(w => w.RegisterStoredObjectAsync(
            It.IsAny<Guid>(), key, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), times);

    [Theory]
    [InlineData("csam")]
    [InlineData("moderation")]
    public async Task A_graphic_asset_key_held_in_quarantine_is_not_registered_as_a_file_or_placed(string kind)
    {
        string key = $"projects/{ProjectId}/outputFiles/{Guid.NewGuid():D}/held.webm";
        Mock<IProjectFileWorkspace> workspace = GraphicAssetWorkspace(key);
        using WorkflowEngineDbContext db = NewProvenanceDbContext();
        db.ProjectFiles.Add(QuarantineTestFile(key, kind == "csam" ? CsamScanStatus.Quarantined : CsamScanStatus.Clean,
            kind == "moderation" ? FileModerationStatus.Quarantined : FileModerationStatus.Unmoderated));
        await db.SaveChangesAsync();

        IReadOnlyList<GraphicAssetPlacement> placed = await CreateExecutor(workspace, scopeFactory: ScopeFactoryFor(db, null))
            .RegisterGraphicAssetsAsync(ProjectId, [GraphicAssetOverlay(key)], QuarantineDefaults, 1920, 1080, CancellationToken.None);

        placed.Should().BeEmpty();
        VerifyRegistered(workspace, key, Times.Never());
    }

    [Fact]
    public async Task A_graphic_asset_key_that_is_not_quarantined_is_still_registered_and_placed()
    {
        string key = $"projects/{ProjectId}/outputFiles/{Guid.NewGuid():D}/clean.webm";
        Mock<IProjectFileWorkspace> workspace = GraphicAssetWorkspace(key);
        using WorkflowEngineDbContext db = NewProvenanceDbContext();
        db.ProjectFiles.Add(QuarantineTestFile(PriorRenderKey("another.mp4"), CsamScanStatus.Quarantined, FileModerationStatus.Unmoderated));
        await db.SaveChangesAsync();

        IReadOnlyList<GraphicAssetPlacement> placed = await CreateExecutor(workspace, scopeFactory: ScopeFactoryFor(db, null))
            .RegisterGraphicAssetsAsync(ProjectId, [GraphicAssetOverlay(key)], QuarantineDefaults, 1920, 1080, CancellationToken.None);

        placed.Should().ContainSingle();
        VerifyRegistered(workspace, key, Times.Once());
    }

    [Fact]
    public async Task A_graphic_asset_key_is_not_registered_when_no_database_context_resolves()
    {
        string key = $"projects/{ProjectId}/outputFiles/{Guid.NewGuid():D}/unchecked.webm";
        Mock<IProjectFileWorkspace> workspace = GraphicAssetWorkspace(key);

        IReadOnlyList<GraphicAssetPlacement> placed = await CreateExecutor(workspace, scopeFactory: ScopeFactoryFor(null!, null))
            .RegisterGraphicAssetsAsync(ProjectId, [GraphicAssetOverlay(key)], QuarantineDefaults, 1920, 1080, CancellationToken.None);

        placed.Should().BeEmpty();
        VerifyRegistered(workspace, key, Times.Never());
    }

    [Fact]
    public async Task A_PinInsert_plan_key_is_refused_as_quarantined_when_no_database_context_resolves()
    {
        string key = PriorRenderKey("unchecked-render.mp4");
        StepExecutionContext context = PinnedPlanContext(key, StepType.PinInsert, out Mock<IProjectFileWorkspace> workspace);

        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e, scopeFactory: ScopeFactoryFor(null!, null))
            .PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.GetProperty("inserts").GetProperty("droppedInserts")[0].GetProperty("reason").GetString().Should().Be("content_quarantined");
        VerifyRegistered(workspace, key, Times.Never());
    }
}
