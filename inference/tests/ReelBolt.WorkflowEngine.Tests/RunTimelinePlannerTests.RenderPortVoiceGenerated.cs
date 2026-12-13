#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const string RenderPortLibraryVoiceId = "vendor-voice-1";

    private static string WithLibraryVoiceOnEveryLine(string voiceoverOutputJson)
    {
        JsonObject root = JsonNode.Parse(voiceoverOutputJson)!.AsObject();
        foreach (JsonNode? line in root["view"]!["lines"]!.AsArray())
        {
            line!["voiceId"] = RenderPortLibraryVoiceId;
            line["voiceProject"] = "library";
            line["storageKey"] = $"{VoiceoverStorageKeyPrefix}/{line["id"]!.GetValue<string>()}.wav";
        }

        root["meta"] = new JsonObject { ["voice"] = new JsonObject { ["remoteVoiceId"] = RenderPortLibraryVoiceId } };
        return root.ToJsonString();
    }

    private static void SpeakVoiceoverLinesInALibraryVoice(StepExecutionContext context, int voiceoverStepOrder)
    {
        List<StepOutputHistoryEntry> history = (List<StepOutputHistoryEntry>)context.StepOutputHistory;
        int at = history.FindIndex(h => h.StepOrder == voiceoverStepOrder);
        history[at] = history[at] with { Output = WithLibraryVoiceOnEveryLine(history[at].Output) };
    }

    private static async Task<PlanToRenderRun> RenderVoiceoverAndGeneratedClipAsync(bool linesNameTheirVoice)
    {
        VideoAnalysisArtifact artifact = WithSourceFile(BuildArtifact(shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)], offeredIds: ["s0", "s1"]));
        string projectGenerated = $"projects/{ProjectId}/agentFiles/generated/";
        string manifest = BuildVoiceoverGeneratedClipsManifestJson().Replace("projects/p/agentFiles/generated/", projectGenerated, StringComparison.Ordinal);
        StepExecutionContext context = CreateVoiceoverGeneratedClipsContext(
            artifact, BuildDecisionJson(("s0", "s1", "keep")), manifest, out Mock<IProjectFileWorkspace> workspace);
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(
                It.IsAny<Guid>(), It.Is<string>(k => k.StartsWith(projectGenerated, StringComparison.Ordinal)), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                System.IO.File.WriteAllBytes(destPath, [0x0A, 0x0B, 0x0C]);
                return Task.CompletedTask;
            });
        if (linesNameTheirVoice) SpeakVoiceoverLinesInALibraryVoice(context, voiceoverStepOrder: 3);
        using PlanToRenderHarness harness = new();
        return await harness.RunAsync(artifact, context, workspace, scopes =>
        {
            RunTimelinePlanner planner = CreateExecutor(
            workspace, scopeFactory: scopes,
            configureToolRunner: runner => runner
                .Setup(t => t.RunFfprobeAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(0, GeneratedClipProbeJson, string.Empty, false)));
            RegisterStoredObjectsInTheRunDatabase(workspace, scopes);
            return planner;
        });
    }

    private static void RegisterStoredObjectsInTheRunDatabase(Mock<IProjectFileWorkspace> workspace, IServiceScopeFactory scopes)
    {
        workspace
            .Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string _, string name, string _, CancellationToken _, string category) => $"projects/{projectId:D}/{category}/{name}");
        workspace
            .Setup(w => w.RegisterStoredObjectAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns(async (Guid projectId, string key, string fileName, string mime, long size, SummaryStatus _, FileIndexingStatus _, CancellationToken ct, string category) =>
            {
                Guid id = Guid.NewGuid();
                using IServiceScope scope = scopes.CreateScope();
                WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
                db.ProjectFiles.Add(new ProjectFile { Id = id, ProjectId = projectId, OriginalFileName = fileName, StorageKey = key, MimeType = mime, SizeBytes = size });
                await db.SaveChangesAsync(ct);
                return new ProjectWorkspaceFile(id, projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null);
            });
    }

    [Fact]
    public async Task Render_port_T5_voiceover_and_generated_clips_together_play_the_generated_clip_and_both_lines()
    {
        // Given two lines in a library voice and one ColdOpen clip
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderVoiceoverAndGeneratedClipAsync(linesNameTheirVoice: true);

        // Then both features apply and the render reads all four
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.PlanOutput.GetProperty("voiceover").GetProperty("applied").GetBoolean().Should().BeTrue();
        run.PlanOutput.GetProperty("voiceover").GetProperty("lineCount").GetInt32().Should().Be(2);
        run.PlanOutput.GetProperty("generatedClips").GetProperty("coldOpensApplied").GetInt32().Should().Be(1);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        List<MediaClip> clips = [.. run.Document!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>()];
        clips.Select(c => c.AssetRef).Distinct().Should().HaveCount(4, "one source, two voiceover lines and one generated clip: " + string.Join(" | ", run.Document.Tracks.Select(t => t.Kind + ":" + string.Join(",", t.Items.OfType<MediaClip>().Select(c => c.AssetRef + "@" + c.RecordIn)))));
    }

    [Fact]
    public async Task Render_port_T5_lines_whose_voice_is_unknown_are_refused_for_consent()
    {
        // Given the same plan with lines that name no voice
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderVoiceoverAndGeneratedClipAsync(linesNameTheirVoice: false);

        // Then the film is refused with the consent code
        string failure = (run.Render?.ErrorDetails ?? string.Empty) + (run.Render?.Output ?? string.Empty) + run.Plan.Output + (run.Plan.ErrorDetails ?? string.Empty);
        failure.Should().Contain("VOICE_CONSENT_MISSING");
    }
}
