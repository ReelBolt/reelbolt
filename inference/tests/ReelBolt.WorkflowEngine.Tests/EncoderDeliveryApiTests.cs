#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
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
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The file the customer receives from a converted run (N18): the compile's OutputFileName and RegisterProjectFile are carried onto the run-timeline
/// render, and the render's own API-side publish names and registers that file exactly as the compile would — the same run-numbered name for a default,
/// a chosen name verbatim, and a project-file row only when RegisterProjectFile is on.
/// </summary>
public class EncoderDeliveryApiTests
{
    private static readonly Guid ProjectId = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly Guid OrgId = Guid.Parse("0b0b0b0b-0b0b-4b0b-8b0b-0b0b0b0b0b0b");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private sealed record Delivered(string? RegisteredName, string? ArtifactName, string? Category, StepExecutionResult Result);

    private static async Task<Delivered> RenderAsync(bool register, string fileName)
    {
        string work = Directory.CreateTempSubdirectory("encoder-delivery-").FullName;
        try
        {
            Guid fileId = Guid.NewGuid(), timelineId = Guid.NewGuid(), definitionId = Guid.NewGuid();
            string source = Path.Combine(work, "source.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "color=c=0xc03020:s=320x180:r=30:d=2",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-shortest", "-y", source]);
            string key = $"projects/{ProjectId:D}/userFiles/{fileId:D}.mp4";

            AssetRef asset = new(AssetRefKind.ProjectFile, fileId, null);
            EditTimeline document = new(timelineId, ProjectId, "My edit", Settings,
                [
                    new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
                        [new MediaClip(Guid.NewGuid(), "film", 0, 60, asset)]),
                    new Track(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null,
                        [new MediaClip(Guid.NewGuid(), "tone", 0, 60, asset)])
                ], []);

            WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = definitionId, ProjectId = ProjectId, Name = "Spring teaser", Kind = WorkflowDefinitionKind.TimelineRender, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.WorkflowExecutions.Add(new WorkflowExecution { Id = Guid.NewGuid(), WorkflowDefinitionId = definitionId, ProjectId = ProjectId, StartedAt = new DateTime(2026, 10, 1) });
            db.ProjectFiles.Add(new ProjectFile { Id = fileId, ProjectId = ProjectId, OriginalFileName = "source.mp4", Category = "userFiles", StorageKey = key, MimeType = "video/mp4", SizeBytes = new FileInfo(source).Length });
            db.EditTimelines.Add(new EditTimelineEntity { Id = timelineId, ProjectId = ProjectId, Name = document.Name, Revision = 1, DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options) });
            await db.SaveChangesAsync();
            WorkflowExecution current = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = definitionId, ProjectId = ProjectId, StartedAt = new DateTime(2026, 10, 4) };
            db.WorkflowExecutions.Add(current);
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

            string? registeredName = null, artifactName = null, category = null;
            Mock<IProjectFileWorkspace> files = new();
            files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<Guid, string, string, CancellationToken>((_, k, destination, _) =>
                {
                    if (k == key) File.Copy(source, destination, overwrite: true);
                    else File.WriteAllText(destination, "{}");
                    return Task.CompletedTask;
                });
            files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Returns<Guid, string, string, long, CancellationToken>((_, k, destination, _, _) =>
                {
                    if (k == key) File.Copy(source, destination, overwrite: true);
                    else File.WriteAllText(destination, "{}");
                    return Task.CompletedTask;
                });
            files.Setup(w => w.UploadBinaryFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync((Guid pid, string _, string name, string mime, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string cat, string? _) =>
                {
                    registeredName = name;
                    category = cat;
                    return new ProjectWorkspaceFile(Guid.NewGuid(), pid, name, null, cat, $"projects/{pid}/{cat}/{Guid.NewGuid():D}.mp4", mime, 1024, DateTime.UnixEpoch, null);
                });
            files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
                .ReturnsAsync((Guid pid, string _, string name, string _, CancellationToken _, string cat) =>
                {
                    if (cat == "outputFiles" && name.Contains('/') && name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) artifactName = name;
                    return $"projects/{pid}/{cat}/{Guid.NewGuid():D}";
                });

            IOptions<VideoEditingOptions> options = Options.Create(new VideoEditingOptions { ScratchPath = Path.Combine(work, "scratch"), MaxConcurrentJobs = 1, CompileTimeoutSeconds = 120, FontFilePath = "/fonts/missing.ttf" });
            FfmpegVideoToolRunner runner = new(options, NullLogger<FfmpegVideoToolRunner>.Instance);
            FfprobeMediaProbe probe = new(runner, options, NullLogger<FfprobeMediaProbe>.Instance);
            TimelineRenderStepConfig config = new(timelineId, Preset: TimelineRenderPreset.Master, OutputFileName: fileName, RegisterProjectFile: register);
            WorkflowStep render = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.TimelineRender, TimelineRenderConfigJson = JsonSerializer.Serialize(config, ConfigJson) };
            TimelineRenderStepExecutor executor = new(runner, probe, files.Object, options, scopeFactory.Object, NullLogger<TimelineRenderStepExecutor>.Instance);
            StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
            {
                Execution = current,
                Step = render,
                AllSteps = [render],
                AccumulatedOutput = string.Empty,
                StepOutputHistory = [],
                CurrentStepIndex = 0,
                IterationCount = 0,
                CorrelationId = "test",
                CancellationToken = CancellationToken.None
            });
            return new Delivered(registeredName, artifactName, category, result);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_registered_render_names_the_customers_file_as_the_compile_would_and_registers_it_in_output_files()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Delivered delivered = await RenderAsync(register: true, "Spring teaser - run 2.mp4");
        delivered.Result.Status.Should().Be(StepStatus.Completed, because: delivered.Result.ErrorDetails ?? delivered.Result.Output);
        delivered.RegisteredName.Should().Be("Spring teaser - run 2.mp4");
        delivered.Category.Should().Be("outputFiles");
        delivered.ArtifactName.Should().BeNull("a registered render does not also publish an execution-scoped artifact of the film");
    }

    [Fact]
    public async Task An_unregistered_render_publishes_the_same_name_as_the_compiles_own_run_artifact()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Delivered delivered = await RenderAsync(register: false, "launch-cut.mp4");
        delivered.Result.Status.Should().Be(StepStatus.Completed, because: delivered.Result.ErrorDetails ?? delivered.Result.Output);
        delivered.RegisteredName.Should().BeNull();
        delivered.ArtifactName.Should().EndWith("/launch-cut.mp4");
    }

    [Fact]
    public async Task A_carried_name_with_spaces_and_accents_is_registered_under_the_compiles_sanitized_name()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        VideoCompileStepConfig compile = new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1)
        {
            OutputFileName = "café final.mp4"
        };
        WorkflowStep c = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(compile, ConfigJson) };
        WorkflowStep r = new() { Id = Guid.NewGuid(), StepOrder = 9, StepType = StepType.TimelineRender, TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true,"outputFileName":"film.mp4","registerProjectFile":true}""" };
        ReelBolt.Shared.Workflows.Apps.NewEngine.CarryEncodeSettings([c, r], null).Should().BeEmpty();
        TimelineRenderStepConfig carried = JsonSerializer.Deserialize<TimelineRenderStepConfig>(r.TimelineRenderConfigJson, ConfigJson)!;
        carried.OutputFileName.Should().Be("caf__final.mp4", "the compile's own sanitized name");

        Delivered delivered = await RenderAsync(register: true, carried.OutputFileName);
        delivered.Result.Status.Should().Be(StepStatus.Completed, because: delivered.Result.ErrorDetails ?? delivered.Result.Output);
        delivered.RegisteredName.Should().Be("caf__final.mp4");
    }

    [Fact]
    public void The_carried_config_from_a_converted_run_is_the_one_the_render_registers()
    {
        VideoCompileStepConfig compile = new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1)
        {
            OutputFileName = "launch-cut.mp4",
            RegisterProjectFile = false
        };
        WorkflowStep c = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(compile, ConfigJson) };
        WorkflowStep r = new() { Id = Guid.NewGuid(), StepOrder = 9, StepType = StepType.TimelineRender, TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true,"outputFileName":"film.mp4","registerProjectFile":true}""" };
        ReelBolt.Shared.Workflows.Apps.NewEngine.CarryEncodeSettings([c, r], null).Should().BeEmpty();

        TimelineRenderStepConfig carried = JsonSerializer.Deserialize<TimelineRenderStepConfig>(r.TimelineRenderConfigJson, ConfigJson)!;
        carried.OutputFileName.Should().Be("launch-cut.mp4");
        carried.RegisterProjectFile.Should().BeFalse();
    }
}
