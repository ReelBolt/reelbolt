using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Runs the real TimelineRenderStepExecutor on a stored editor timeline (an edit_timelines row) whose document passes the validator,
/// over in-memory project files and voices, with every media tool faked so a test can assert none was invoked.
/// </summary>
internal sealed class StoredTimelineRenderHarness
{
    public static readonly Guid ProjectId = Guid.Parse("a4a4a4a4-0000-4000-8000-0000000000a4");
    private static readonly Guid OrgId = Guid.Parse("0b0b0b0b-0000-4000-8000-00000000000b");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly List<ProjectFile> _files = [];
    private readonly List<ProjectVoice> _voices = [];

    public Mock<IVideoToolRunner> Runner { get; } = new();

    public ProjectVoice AddVoice(bool revoked = false)
    {
        ProjectVoice voice = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = ProjectId,
            InferenceProviderId = Guid.NewGuid(),
            Name = "clone",
            Source = ProjectVoiceSource.Cloned,
            RemoteVoiceId = "clone-" + Guid.NewGuid().ToString("N"),
            ConsentAttestedAt = DateTime.UtcNow.AddDays(-2),
            ConsentAttestedByUserId = Guid.NewGuid(),
            ConsentStatement = "I consent",
            ConsentSubjectName = "Subject",
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            ConsentRevokedAt = revoked ? DateTime.UtcNow.AddHours(-1) : null
        };
        _voices.Add(voice);
        return voice;
    }

    public Guid AddFile(string sourceKind, string storageKey, string mimeType = "audio/wav")
    {
        Guid id = Guid.NewGuid();
        _files.Add(new ProjectFile
        {
            Id = id,
            ProjectId = ProjectId,
            OriginalFileName = Path.GetFileName(storageKey),
            Category = VoiceLineStorage.Category,
            SourceKind = sourceKind,
            StorageKey = storageKey,
            MimeType = mimeType,
            SizeBytes = 100
        });
        return id;
    }

    public static string LineKey(Guid? voiceId) => VoiceLineStorage.ObjectPrefix(ProjectId, voiceId) + Guid.NewGuid().ToString("N") + ".wav";

    public static string StrayKey() => "projects/" + ProjectId.ToString("D") + "/" + VoiceLineStorage.Category + "/Voiceovers/" + Guid.NewGuid().ToString("N") + ".wav";

    public static EditTimeline DocumentPlacing(params Guid[] fileIds)
    {
        List<Item> clips = [.. fileIds.Select((id, i) => (Item)new MediaClip(Guid.NewGuid(), "line" + i, i * 60, (i + 1) * 60, new AssetRef(AssetRefKind.ProjectFile, id)))];
        return new EditTimeline(Guid.NewGuid(), ProjectId, "My edit", Settings, [new Track(Guid.NewGuid(), TrackKind.Audio, "A1", null, 64, false, true, false, false, null, clips)], [], null, null);
    }

    public async Task<StepExecutionResult> RenderAsync(EditTimeline document, TimelineRenderEncodeSettings? encode = null)
    {
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid timelineId = Guid.NewGuid(), workflowId = Guid.NewGuid();
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = ProjectId, Name = "w", Kind = WorkflowDefinitionKind.TimelineRender, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.ProjectFiles.AddRange(_files);
        db.ProjectVoices.AddRange(_voices);
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = ProjectId,
            Name = document.Name,
            Revision = 1,
            DocumentJson = JsonSerializer.Serialize(document with { Id = timelineId }, EditTimelineJson.Options)
        });
        await db.SaveChangesAsync();

        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        Mock<IOrganizationEntitlements> entitlements = new();
        entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<OrganizationEntitlementSet>(new OrganizationEntitlementSet { Tier = "test", MaxOutputHeight = 4320 }));
        provider.Setup(p => p.GetService(typeof(IOrganizationEntitlements))).Returns(entitlements.Object);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        TimelineRenderStepExecutor executor = new(
            Runner.Object, new Mock<IMediaProbe>().Object, new Mock<IProjectFileWorkspace>().Object,
            Options.Create(new VideoEditingOptions { ScratchPath = Path.Combine(Path.GetTempPath(), "tr-stored-" + Guid.NewGuid().ToString("N")) }),
            scopeFactory.Object, NullLogger<TimelineRenderStepExecutor>.Instance);
        WorkflowStep render = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = JsonSerializer.Serialize(
                new TimelineRenderStepConfig(timelineId, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false, Encode: encode), TimelineRenderStepExecutor.ConfigJsonOptions)
        };
        return await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, ProjectId = ProjectId, OrganizationId = OrgId },
            Step = render,
            AllSteps = [render],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = [],
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
    }
}
