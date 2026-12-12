using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Voiceover;
using ReelBolt.WorkflowEngine.Tests.Execution;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// PR #1617: a render that needs a spoken line of a revoked, expired or deleted voice, or whose line file is gone, is refused by name
/// (VOICE_CONSENT_MISSING, the author's input) before any media tool runs; a consented voice with its file present passes this gate.
/// </summary>
public class TimelineRenderVoiceConsentTests
{
    private static readonly Guid ProjectId = Guid.Parse("d7d7d7d7-0000-4000-8000-0000000000d7");
    private static readonly Guid OrgId = Guid.Parse("0b0b0b0b-0000-4000-8000-00000000000b");

    public enum Scenario { Revoked, Expired, VoiceRowDeleted, FileRowRemoved, LibraryLineOfRevokedVendorId }

    [Theory]
    [InlineData(Scenario.Revoked)]
    [InlineData(Scenario.Expired)]
    [InlineData(Scenario.VoiceRowDeleted)]
    [InlineData(Scenario.FileRowRemoved)]
    [InlineData(Scenario.LibraryLineOfRevokedVendorId)]
    public async Task A_line_of_a_voice_that_may_not_be_spoken_or_whose_file_is_gone_is_refused_before_any_media_tool(Scenario scenario)
    {
        (StepExecutionResult result, Mock<IVideoToolRunner> runner, Mock<IMediaProbe> probe) = await RunAsync(scenario);

        result.Status.Should().Be(StepStatus.Failed);
        JsonNode output = JsonNode.Parse(result.Output!)!;
        output["error"]!.GetValue<string>().Should().Be(scenario == Scenario.FileRowRemoved ? "VOICE_LINE_FILE_GONE" : "VOICE_CONSENT_MISSING");
        FailureClassifier.ForCode(output["error"]!.GetValue<string>()).Should().Be(FailureClass.UserInput);
        // Observed: result.Retryable is true for this code (IsDeterministicUserCode does not list it); not asserted, reported.
        string message = output["message"]!.GetValue<string>();
        message.Should().NotContainEquivalentOf("charge").And.NotContainEquivalentOf("refund");
        runner.Invocations.Should().BeEmpty("no ffmpeg runs for a refused line");
        probe.Invocations.Should().BeEmpty("nothing is probed for a refused line");
    }

    [Theory]
    [InlineData(StepType.VideoCompile, Scenario.Revoked)]
    [InlineData(StepType.ResolveRunTimeline, Scenario.Revoked)]
    [InlineData(StepType.VideoCompile, Scenario.LibraryLineOfRevokedVendorId)]
    [InlineData(StepType.ResolveRunTimeline, Scenario.LibraryLineOfRevokedVendorId)]
    public async Task A_revoked_voice_is_refused_whether_the_compile_is_a_stored_compile_or_a_plan_step(StepType compileType, Scenario scenario)
    {
        (StepExecutionResult result, Mock<IVideoToolRunner> runner, _) = await RunAsync(scenario, compileType);

        result.Status.Should().Be(StepStatus.Failed);
        JsonNode.Parse(result.Output!)!["error"]!.GetValue<string>().Should().Be("VOICE_CONSENT_MISSING");
        runner.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_consented_voice_with_its_file_present_gets_past_the_gate()
    {
        (StepExecutionResult result, Mock<IVideoToolRunner> runner, _) = await RunAsync(null);

        string? error = JsonNode.Parse(result.Output!)?["error"]?.GetValue<string>();
        error.Should().NotBe("VOICE_CONSENT_MISSING");
        // The harness holds no run timeline store, so the next stage refuses plainly.
        error.Should().Be("TIMELINE_NOT_FOUND");
        runner.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_clones_line_is_refused_when_a_later_compile_registers_it_by_the_step_outputs_project_voice()
    {
        string dbName = "voice-consent-" + Guid.NewGuid().ToString("N");
        WorkflowEngineDbContext Db() => new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(dbName).Options);
        ProjectVoice clone = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = ProjectId,
            InferenceProviderId = Guid.NewGuid(),
            Name = "clone",
            Source = ProjectVoiceSource.Cloned,
            RemoteVoiceId = "clone-x",
            ConsentAttestedAt = DateTime.UtcNow.AddDays(-1),
            ConsentAttestedByUserId = Guid.NewGuid(),
            ConsentStatement = "I consent",
            ConsentSubjectName = "Subject",
            CreatedAt = DateTime.UtcNow.AddDays(-1)
        };
        using (WorkflowEngineDbContext seed = Db())
        {
            seed.ProjectVoices.Add(clone);
            await seed.SaveChangesAsync();
        }

        ProjectVoiceResolver resolver = new(new VoiceReuseGuardTests.DbScopes(Db));
        ServiceProvider services = new ServiceCollection().AddSingleton<IProjectVoiceResolver>(resolver).BuildServiceProvider();
        VoiceLineFiles files = new(services.GetRequiredService<IServiceScopeFactory>());
        VoiceLineToRegister line = new("L1", "projects/x/agentFiles/voiceover/lines/a.wav", "clone-x", 1, clone.Id);

        using (WorkflowEngineDbContext del = Db())
        {
            del.ProjectVoices.Remove(await del.ProjectVoices.SingleAsync());
            await del.SaveChangesAsync();
        }

        // The deleted clone's vendor id now matches no row, so it would read as a raw library id; the step output's own project voice id is what refuses it.
        (await Assert.ThrowsAsync<VoiceLineRefusedException>(() => files.RegisterAsync(ProjectId, [line], CancellationToken.None)))
            .Code.Should().Be("VOICE_CONSENT_MISSING");
    }

    private static async Task<(StepExecutionResult Result, Mock<IVideoToolRunner> Runner, Mock<IMediaProbe> Probe)> RunAsync(Scenario? scenario, StepType compileType = StepType.VideoCompile)
    {
        string dbName = Guid.NewGuid().ToString();
        WorkflowEngineDbContext NewDb() => new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(dbName).Options);
        WorkflowEngineDbContext db = NewDb();
        Guid workflowId = Guid.NewGuid(), executionId = Guid.NewGuid(), voiceId = Guid.NewGuid(), fileId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        if (scenario != Scenario.VoiceRowDeleted)
        {
            ProjectVoice voice = new()
            {
                Id = voiceId,
                ProjectId = ProjectId,
                InferenceProviderId = Guid.NewGuid(),
                Name = "clone",
                Source = ProjectVoiceSource.Cloned,
                RemoteVoiceId = "clone-x",
                ConsentAttestedAt = now.AddDays(-2),
                ConsentAttestedByUserId = Guid.NewGuid(),
                ConsentStatement = "I consent",
                ConsentSubjectName = "Subject",
                CreatedAt = now.AddDays(-2)
            };
            if (scenario is Scenario.Revoked or Scenario.LibraryLineOfRevokedVendorId) voice.ConsentRevokedAt = now.AddHours(-1);
            if (scenario == Scenario.Expired) voice.RetentionUntil = now.AddHours(-1);
            db.ProjectVoices.Add(voice);
        }

        if (scenario != Scenario.FileRowRemoved)
        {
            db.ProjectFiles.Add(new ProjectFile
            {
                Id = fileId,
                ProjectId = ProjectId,
                OriginalFileName = "line.wav",
                Category = VoiceLineStorage.Category,
                StorageKey = VoiceLineStorage.ObjectPrefix(ProjectId, voiceId) + "abc123.wav",
                MimeType = "audio/wav",
                SizeBytes = 100
            });
        }

        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = ProjectId, Name = "w", Kind = WorkflowDefinitionKind.TimelineRender, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        // A line recorded as a library voice but spoken in a vendor voice a project voice names (now revoked): only the vendor-id re-check can refuse it.
        bool library = scenario == Scenario.LibraryLineOfRevokedVendorId;
        string compileOutput = new JsonObject
        {
            ["voiceMix"] = new JsonObject
            {
                ["lines"] = new JsonArray(new JsonObject { ["lineId"] = "l1", ["fileId"] = fileId.ToString(), ["startSec"] = 0.0, ["durationSec"] = 2.0, ["voice"] = library ? "library" : voiceId.ToString("D"), ["remoteVoiceId"] = library ? "clone-x" : null })
            }
        }.ToJsonString();
        WorkflowStep compile = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.ResolveRunTimeline, PlanConfigJson = PlanConfig.With("""{"version":1,"shadowTimeline":true,"shadowOnly":true}""") };
        WorkflowStep render = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 2,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = JsonSerializer.Serialize(
                new TimelineRenderStepConfig(Guid.Empty, UseRunTimeline: true, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false), TimelineRenderStepExecutor.ConfigJsonOptions)
        };

        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        Mock<IOrganizationEntitlements> entitlements = new();
        entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<OrganizationEntitlementSet>(new OrganizationEntitlementSet { Tier = "test", MaxOutputHeight = 4320 }));
        provider.Setup(p => p.GetService(typeof(IOrganizationEntitlements))).Returns(entitlements.Object);
        provider.Setup(p => p.GetService(typeof(IProjectVoiceResolver))).Returns(new ProjectVoiceResolver(new VoiceReuseGuardTests.DbScopes(NewDb)));
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        Mock<IProjectFileWorkspace> workspace = new();
        Mock<IMediaProbe> probe = new();
        Mock<IVideoToolRunner> runner = new();
        TimelineRenderStepExecutor executor = new(
            runner.Object, probe.Object, workspace.Object,
            Options.Create(new VideoEditingOptions { ScratchPath = Path.Combine(Path.GetTempPath(), "tr-voice-" + Guid.NewGuid().ToString("N")) }),
            scopeFactory.Object, NullLogger<TimelineRenderStepExecutor>.Instance);

        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = executionId, WorkflowDefinitionId = workflowId, ProjectId = ProjectId, OrganizationId = OrgId },
            Step = render,
            AllSteps = [compile, render],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = [new StepOutputHistoryEntry(1, "compile", compileOutput)],
            CurrentStepIndex = 1,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
        return (result, runner, probe);
    }
}
