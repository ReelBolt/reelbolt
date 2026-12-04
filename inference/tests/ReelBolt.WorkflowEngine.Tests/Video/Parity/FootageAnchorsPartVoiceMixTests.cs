#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;
using Microsoft.EntityFrameworkCore;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The footage part's own load path: a later refold of a run (a resume, a change request, a replay) gets the voice mix its newest compile
/// kept in its output, so the fold lays the spoken lines, the dialogue gate and the held last frame out as that compile did.
/// </summary>
public class FootageAnchorsPartVoiceMixTests
{
    private static readonly Guid LineFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly Guid OtherLineFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class ArtifactPart(IServiceScopeFactory scopes) : FootageAnchorsPart(scopes, NullLogger<FootageAnchorsPart>.Instance)
    {
        protected override Task<VideoAnalysisArtifact?> ReadArtifactAsync(IServiceProvider services, Guid projectId, string storageKey, CancellationToken ct) =>
            Task.FromResult<VideoAnalysisArtifact?>(ReelCompileFixture.SingleSourceArtifact(10.0));
    }

    private static AnchorVoiceMix Mix(Guid file, double dipDb, double holdSec) => new(
        [new AnchorVoiceLine("vo0", file, 2.0, 3.0)],
        new AnchorDialogueGate("DuckDialogue", dipDb, 250, [new AnchorWindow(2.0, 5.0)], []),
        holdSec);

    private static string Output(AnchorVoiceMix mix)
    {
        JsonObject output = [];
        RunTimelineVoiceMix.Write(output, mix);
        return output.ToJsonString();
    }

    private static async Task<(ServiceProvider Sp, Guid Project, Guid Exec)> SetupAsync(string firstCompileOutput)
    {
        ServiceCollection sc = new();
        string name = Guid.NewGuid().ToString();
        sc.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(name));
        ServiceProvider sp = sc.BuildServiceProvider();
        Guid project = Guid.NewGuid(), exec = Guid.NewGuid();
        using IServiceScope s = sp.CreateScope();
        WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        db.Projects.Add(new Project { Id = project });
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = exec, ProjectId = project });
        Guid analyzeStep = Guid.NewGuid();
        db.WorkflowSteps.Add(new WorkflowStep { Id = analyzeStep, StepType = StepType.VideoAnalyze });
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = exec,
            WorkflowStepId = analyzeStep,
            Status = StepStatus.Completed,
            ArtifactStorageKey = "projects/p/analysis.json",
            ExecutedAt = DateTime.UtcNow.AddMinutes(-10)
        });
        await db.SaveChangesAsync();
        await AddCompileAsync(sp, exec, firstCompileOutput, DateTime.UtcNow.AddMinutes(-5));
        return (sp, project, exec);
    }

    private static async Task AddCompileAsync(ServiceProvider sp, Guid exec, string outputJson, DateTime at)
    {
        using IServiceScope s = sp.CreateScope();
        WorkflowEngineDbContext db = s.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        Guid step = Guid.NewGuid();
        db.WorkflowSteps.Add(new WorkflowStep { Id = step, StepType = StepType.VideoCompile });
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = exec,
            WorkflowStepId = step,
            Status = StepStatus.Completed,
            OutputJson = outputJson,
            ExecutedAt = at
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_part_hands_the_newest_compiles_kept_voice_mix_to_the_anchors_it_returns()
    {
        AnchorVoiceMix kept = Mix(LineFile, -14, 1.25);
        (ServiceProvider sp, Guid project, Guid exec) = await SetupAsync(Output(kept));
        ArtifactPart part = new(sp.GetRequiredService<IServiceScopeFactory>());

        ITimelineAnchors? anchors = await part.TryResolveAsync(exec, project, default);

        anchors.Should().NotBeNull();
        AnchorVoiceMix? mix = anchors!.VoiceMix;
        mix.Should().NotBeNull("the compile's kept voice mix reaches the refold's anchors");
        mix.Should().BeEquivalentTo(kept);
        mix!.Lines[0].FileId.Should().Be(LineFile);
        mix.Gate.Should().NotBeNull();
        mix.HoldSec.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_compile_that_kept_only_a_voice_mix_is_replaced_by_a_newer_one_with_a_different_mix()
    {
        (ServiceProvider sp, Guid project, Guid exec) = await SetupAsync(Output(Mix(LineFile, -14, 1.25)));
        ArtifactPart part = new(sp.GetRequiredService<IServiceScopeFactory>());
        (await part.TryResolveAsync(exec, project, default))!.VoiceMix!.Lines[0].FileId.Should().Be(LineFile);

        AnchorVoiceMix newer = Mix(OtherLineFile, -20, 0.5);
        await AddCompileAsync(sp, exec, Output(newer), DateTime.UtcNow);

        ITimelineAnchors? again = await part.TryResolveAsync(exec, project, default);
        again!.VoiceMix.Should().BeEquivalentTo(newer, "a newer compile's voice mix changes the cache key, so the cached anchors are not reused");
        again.VoiceMix!.Lines[0].FileId.Should().Be(OtherLineFile);
    }
}
