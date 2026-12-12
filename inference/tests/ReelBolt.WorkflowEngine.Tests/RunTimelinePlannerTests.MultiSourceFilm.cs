#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly Guid MultiSourceFilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static async Task<MultiSourceFilm> MultiSourcePlanAndRenderAsync(
        MultiSourceFilmMedia.Work work, VideoAnalysisArtifact artifact, string decisionJson, IReadOnlyDictionary<Guid, string> files,
        Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null, TimelineRenderStepConfig? renderConfig = null,
        Action<StepExecutionContext>? arrange = null, ReelBolt.Shared.Tenancy.OrganizationEntitlementSet? entitlements = null, string watermarkAssetPath = "", Guid organizationId = default)
    {
        StepExecutionContext context = CreateContext(artifact, decisionJson, out Mock<IProjectFileWorkspace> workspace, configure, organizationId);
        arrange?.Invoke(context);
        foreach ((Guid id, string local) in files)
        {
            workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.Is<string>(k => k.Contains(id.ToString("N"))), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, string _, string dest, CancellationToken _) =>
                {
                    File.Copy(local, dest, overwrite: true);
                    return Task.CompletedTask;
                });
        }

        HashSet<Guid> sources = [.. (artifact.Sources ?? []).Select(s => s.ProjectFileId).OfType<Guid>()];
        Guid projectId = context.Execution.ProjectId;
        List<ProjectWorkspaceFile> listed = [.. files.Keys.Select(id => new ProjectWorkspaceFile(
            id, projectId, $"file-{id:N}{Path.GetExtension(files[id])}", null, "userFiles",
            ReelBolt.Shared.ProjectFilePath.BuildStorageKey(projectId, "userFiles", null, $"file-{id:N}{Path.GetExtension(files[id])}"),
            Path.GetExtension(files[id]) == ".wav" ? "audio/wav" : "video/mp4", 1024, DateTime.UtcNow, null))];
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(listed);
        using PlanToRenderHarness harness = new()
        {
            Entitlements = entitlements ?? new ReelBolt.Shared.Tenancy.OrganizationEntitlementSet { Tier = "test", MaxOutputHeight = 4320 },
            WatermarkAssetPath = watermarkAssetPath,
            ExtraProjectFiles = [.. files.Keys.Where(k => !sources.Contains(k))],
            RealSource = key => files.First(f => key.Contains(f.Key.ToString("N"), StringComparison.Ordinal)).Value,
            RenderConfig = renderConfig ?? new TimelineRenderStepConfig(Guid.Empty, UseRunTimeline: true, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false)
        };
        PlanToRenderRun run = await harness.RunAsync(artifact, context, workspace, scopes =>
        {
            RunTimelinePlanner planner = CreateExecutor(workspace, scopeFactory: scopes, configureToolRunner: AnswerWithTheRealFilterList);
            RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();
            return planner;
        });
        string? film = null;
        if (run.Delivered is not null)
        {
            film = work.File("film-" + Guid.NewGuid().ToString("N") + ".mp4");
            File.Copy(run.Delivered, film);
        }

        return new MultiSourceFilm(run, film);
    }

    private static void AnswerWithTheRealFilterList(Mock<IVideoToolRunner> runner)
    {
        string filters = MultiSourceFilmMedia.FilterList();
        runner.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, filters, string.Empty, false));
    }

    private static string MultiSourceDecision(params (string Id, string Transition)[] keeps) =>
        JsonSerializer.Serialize(new
        {
            keep = keeps.Select(k => new { fromId = k.Id, toId = k.Id, reason = "keep", transition = k.Transition, transitionSpeed = k.Transition.Length == 0 ? "" : "Smooth" }),
            editRationale = "test",
            suggestedTitle = "Test"
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static VideoAnalysisArtifact MultiSourceArtifact(
        (string Id, double Start, double End)[] shots, double seconds, int audioChannels = 2, int width = MultiSourceFilmMedia.Width, int height = MultiSourceFilmMedia.Height)
    {
        VideoAnalysisMedia media = new(seconds, 30, 1, width, height, "h264", "aac", AudioChannels: audioChannels);
        return BuildArtifact(shots, offeredIds: [.. shots.Select(s => s.Id)], durationSec: seconds) with
        {
            Media = media,
            Sources = [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: MultiSourceFilmFile)]
        };
    }

    private static void MultiSourceAssertRendered(MultiSourceFilm film)
    {
        film.Run.Plan.Status.Should().Be(StepStatus.Completed, film.Run.Plan.Output + " " + film.Run.Diagnostics);
        film.Run.Render.Should().NotBeNull();
        film.Run.Render!.Status.Should().Be(StepStatus.Completed, film.Run.Render.ErrorDetails ?? film.Run.Render.Output);
        film.Path.Should().NotBeNull("the render delivered a film");
    }

    private sealed record MultiSourceFilm(PlanToRenderRun Run, string? Path);
}
