using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Execution.StepExecutors;

/// <summary>
/// F1 (engine-completion T-018): a generated narration line must be reachable — an ordinary audio
/// project file the Files page lists, the download route serves, and a timeline can place — while the
/// step's own artifact and output JSON stay exactly what they were. A retry must not duplicate them.
/// </summary>
public partial class VoiceoverStepExecutorTests
{
    /// <summary>
    /// A real in-memory object store and project-file table behind
    /// <see cref="IProjectFileWorkspace"/>. Registration, upload and download are the production key
    /// layout, so "the file is in Files and downloadable" is proven against bytes, not a stubbed flag.
    /// </summary>
    private sealed class NarrationFileStore : IProjectFileWorkspace
    {
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

        public List<ProjectWorkspaceFile> Files { get; } = [];

        public List<string> OutputFileUploads { get; } = [];

        public bool FailRegistration { get; set; }

        public Exception? ListFailure { get; set; }

        public Action? OnList { get; set; }

        public Action? OnRegister { get; set; }

        public Task<IReadOnlyList<ProjectWorkspaceFile>> ListFilesAsync(Guid projectId, CancellationToken ct)
        {
            OnList?.Invoke();
            if (ListFailure is not null) throw ListFailure;
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return Task.FromResult<IReadOnlyList<ProjectWorkspaceFile>>([.. Files]);
        }

        public Task<string> ReadFileAsync(Guid projectId, string fileReference, CancellationToken ct)
            => throw new NotSupportedException("Not used by the voiceover executor.");

        public Task<ProjectWorkspaceFile> WriteTextFileAsync(
            Guid projectId, string fileName, string content, string contentType, CancellationToken ct,
            string category = "agentFiles", string? originalPath = null)
            => throw new NotSupportedException("Not used by the voiceover executor.");

        public async Task DownloadStorageKeyToFileAsync(
            Guid projectId, string storageKey, string destinationPath, CancellationToken ct)
        {
            if (!_objects.TryGetValue(storageKey, out byte[]? bytes))
                throw new FileNotFoundException("Object not found", storageKey);

            string? directory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            await File.WriteAllBytesAsync(destinationPath, bytes, ct);
        }

        public Task DownloadStorageKeyToFileAsync(
            Guid projectId, string storageKey, string destinationPath, long maxBytes, CancellationToken ct)
            => DownloadStorageKeyToFileAsync(projectId, storageKey, destinationPath, ct);

        public Task<ProjectWorkspaceFile> UploadBinaryFileAsync(
            Guid projectId, string localFilePath, string fileName, string contentType,
            SummaryStatus summaryStatus, FileIndexingStatus indexingStatus, CancellationToken ct,
            string category = "outputFiles", string? originalPath = null)
            => throw new NotSupportedException("Not used by the voiceover executor.");

        public async Task<string> UploadArtifactAsync(
            Guid projectId, string localFilePath, string fileName, string contentType, CancellationToken ct,
            string category = "agentFiles")
        {
            string storageKey = ProjectFilePath.BuildStorageKey(
                projectId, category, directoryPath: null,
                storageFileName: ProjectFilePath.NormalizeRelativePath(fileName));

            _objects[storageKey] = await File.ReadAllBytesAsync(localFilePath, ct);
            if (category == "outputFiles")
                OutputFileUploads.Add(storageKey);
            return storageKey;
        }

        public Task<ProjectWorkspaceFile> RegisterStoredObjectAsync(
            Guid projectId, string storageKey, string fileName, string contentType, long sizeBytes,
            SummaryStatus summaryStatus, FileIndexingStatus indexingStatus, CancellationToken ct,
            string category = "outputFiles")
        {
            if (!_objects.TryGetValue(storageKey, out byte[]? bytes))
                throw new FileNotFoundException("Object not found", storageKey);
            OnRegister?.Invoke();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (FailRegistration)
                throw new InvalidOperationException("registration refused by the test");

            var file = new ProjectWorkspaceFile(
                Guid.NewGuid(), projectId, fileName, fileName, category, storageKey,
                contentType, bytes.LongLength, DateTime.UtcNow, AgentSummary: null);
            Files.Add(file);
            return Task.FromResult(file);
        }

        public Task<bool> ArtifactExistsAsync(Guid projectId, string storageKey, CancellationToken ct)
            => Task.FromResult(_objects.ContainsKey(storageKey));

        public Task DeleteArtifactAsync(Guid projectId, string storageKey, CancellationToken ct)
        {
            _objects.Remove(storageKey);
            return Task.CompletedTask;
        }

        public async Task<byte[]> DownloadAsync(Guid projectId, string storageKey)
        {
            string path = Path.Combine(Path.GetTempPath(), $"narration-check-{Guid.NewGuid():N}.wav");
            try
            {
                await DownloadStorageKeyToFileAsync(projectId, storageKey, path, CancellationToken.None);
                return await File.ReadAllBytesAsync(path);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        public bool HasObject(string storageKey) => _objects.ContainsKey(storageKey);

        public void RemoveObject(string storageKey) => _objects.Remove(storageKey);
    }

    private sealed class RecordingLogger : ILogger<VoiceoverStepExecutor>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private static VoiceoverStepExecutor CreatePublishingExecutor(
        ISpeechSynthesisClient client, IProjectFileWorkspace store, IMediaProbe probe, IServiceScopeFactory? scopes,
        ILogger<VoiceoverStepExecutor>? logger = null)
    {
        var providerResolver = new Mock<IInferenceProviderResolver>();
        providerResolver
            .Setup(r => r.ResolveSpeechSynthesisAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedSpeechSynthesisProvider(
                Guid.NewGuid(), "test-provider", InferenceProviderKind.FishAudio,
                "http://localhost:9000", "test-model", "test-key", 30));

        var speechFactory = new Mock<ISpeechSynthesisClientFactory>();
        speechFactory.Setup(f => f.Get(It.IsAny<ResolvedSpeechSynthesisProvider>())).Returns(client);

        return new VoiceoverStepExecutor(
            speechFactory.Object, providerResolver.Object, probe, store,
            new StubAlignmentService(), logger ?? NullLogger<VoiceoverStepExecutor>.Instance,
            new NoRowsVoiceResolver(), scopes: scopes);
    }

    private static (NarrationFileStore Store, Mock<IMediaProbe> Probe) NewStore()
    {
        var probe = new Mock<IMediaProbe>();
        SetupProbe(probe, 1.75);
        return (new NarrationFileStore(), probe);
    }

    private static VoiceoverStepConfig TwoLineInlineConfig() =>
        new(
            Source: new VoiceoverSource(VoiceoverSourceKind.Inline, [
                new VoiceoverLine("Prima riga di narrazione", 0.0, null),
                new VoiceoverLine("Seconda riga di narrazione", 2.0, null)
            ]),
            ProviderId: Guid.NewGuid(),
            Model: "test-model",
            DefaultVoiceId: "default-voice",
            MaxBytes: 2_000_000);

    [Fact]
    public async Task Voiceover_run_publishes_every_line_as_a_downloadable_outputFiles_project_file()
    {
        var (store, probe) = NewStore();
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        VoiceoverStepExecutor executor = CreateExecutorWithStore(client, store, probe.Object);
        Guid executionId = Guid.NewGuid();

        StepExecutionResult result = await executor.ExecuteAsync(
            CreateContext(SerializeConfig(TwoLineInlineConfig()), executionId));

        result.Status.Should().Be(StepStatus.Completed);

        store.Files.Should().HaveCount(2, "each delivered narration line is an ordinary project file");
        foreach (ProjectWorkspaceFile file in store.Files)
        {
            file.Category.Should().Be("outputFiles");
            file.MimeType.Should().Be("audio/wav");
            file.SizeBytes.Should().Be(ValidWavBytes().Length);
            file.OriginalFileName.Should().StartWith("Narration");
            file.StorageKey.Should().StartWith($"projects/{ProjectId}/outputFiles/voiceover/{executionId:D}/");
            (await store.DownloadAsync(ProjectId, file.StorageKey)).Should().Equal(ValidWavBytes());
        }

        JsonElement lines = ParseOutput(result).GetProperty("view").GetProperty("lines");
        JsonElement key0 = lines[0].GetProperty("storageKey");
        key0.GetString().Should().StartWith($"projects/{ProjectId}/agentFiles/voiceover/lines/",
            "the output JSON keeps naming the content-addressed line artifact, not the published copy");
    }

    [Fact]
    public async Task Retry_does_not_duplicate_the_narration_project_files()
    {
        var (store, probe) = NewStore();
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        VoiceoverStepExecutor executor = CreateExecutorWithStore(client, store, probe.Object);
        Guid executionId = Guid.NewGuid();
        Guid stepId = Guid.NewGuid();
        string configJson = SerializeConfig(TwoLineInlineConfig());

        StepExecutionResult first = await executor.ExecuteAsync(CreateContext(configJson, executionId, stepId));
        StepExecutionResult second = await executor.ExecuteAsync(CreateContext(configJson, executionId, stepId));

        first.Status.Should().Be(StepStatus.Completed);
        second.Status.Should().Be(StepStatus.Completed);
        store.Files.Should().HaveCount(2, "a retry re-registers nothing");
        store.OutputFileUploads.Should().HaveCount(2, "a retry re-uploads no narration copy");
    }

    [Fact]
    public async Task Narration_project_files_leave_the_existing_artifact_and_output_json_unchanged()
    {
        var (store, probe) = NewStore();
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        VoiceoverStepExecutor executor = CreateExecutorWithStore(client, store, probe.Object);
        Guid executionId = Guid.NewGuid();

        StepExecutionResult result = await executor.ExecuteAsync(
            CreateContext(SerializeConfig(TwoLineInlineConfig()), executionId));

        result.ArtifactStorageKey.Should().Be(
            $"projects/{ProjectId}/agentFiles/voiceover/{executionId:D}/artifact.json",
            "the step artifact stays the execution-scoped lines/timing document");

        JsonElement root = ParseOutput(result);
        root.TryGetProperty("view", out _).Should().BeTrue();
        root.TryGetProperty("meta", out _).Should().BeTrue();
        result.Output.Should().NotContain("outputFiles", "publication is additive and writes no output key");

        JsonElement lines = root.GetProperty("view").GetProperty("lines");
        lines.GetArrayLength().Should().Be(2);
        foreach (JsonElement line in lines.EnumerateArray())
        {
            line.GetProperty("status").GetString().Should().Be("ok");
            line.GetProperty("storageKey").GetString().Should()
                .StartWith($"projects/{ProjectId}/agentFiles/voiceover/lines/");
        }
    }

    private static ServiceProvider NewFileDatabase()
    {
        string name = $"voiceover-narration-{Guid.NewGuid():N}";
        return new ServiceCollection()
            .AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(name))
            .BuildServiceProvider();
    }

    private static void SeedProjectFile(
        ServiceProvider provider, string storageKey, string storageFileName, string originalFileName,
        CsamScanStatus csam = CsamScanStatus.NotScanned,
        FileModerationStatus moderation = FileModerationStatus.Unmoderated,
        DateTime? outputProducedAt = null)
    {
        using IServiceScope scope = provider.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = Guid.NewGuid(),
            ProjectId = ProjectId,
            OriginalFileName = originalFileName,
            Category = "outputFiles",
            StorageKey = storageKey,
            StorageFileName = storageFileName,
            StorageBucket = "test",
            MimeType = "audio/wav",
            SizeBytes = ValidWavBytes().Length,
            UploadedAt = DateTime.UtcNow,
            OutputProducedAt = outputProducedAt,
            CsamStatus = csam,
            ModerationStatus = moderation
        });
        db.SaveChanges();
    }

    /// <summary>
    /// Runs a Voiceover execution, seeds the two published rows as production leaves them and applies
    /// <paramref name="quarantineMove"/> to the first one (a real quarantine rewrites its StorageKey), then retries and
    /// proves nothing is republished over the moved row.
    /// </summary>
    private async Task AssertRetryRefusesMovedNarrationRowAsync(
        Action<ServiceProvider, ProjectWorkspaceFile> quarantineMove)
    {
        var (store, probe) = NewStore();
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        var logger = new RecordingLogger();
        using ServiceProvider services = NewFileDatabase();
        VoiceoverStepExecutor executor = CreatePublishingExecutor(
            client, store, probe.Object, services.GetRequiredService<IServiceScopeFactory>(), logger);
        Guid executionId = Guid.NewGuid();
        Guid stepId = Guid.NewGuid();
        string configJson = SerializeConfig(TwoLineInlineConfig());

        StepExecutionResult first = await executor.ExecuteAsync(CreateContext(configJson, executionId, stepId));
        first.Status.Should().Be(StepStatus.Completed);
        store.Files.Should().HaveCount(2);

        ProjectWorkspaceFile moved = store.Files[0];
        ProjectWorkspaceFile healthy = store.Files[1];
        SeedProjectFile(services, healthy.StorageKey, Path.GetFileName(healthy.StorageKey), healthy.OriginalFileName,
            outputProducedAt: DateTime.UtcNow.AddHours(1));
        quarantineMove(services, moved);

        string movedKey = moved.StorageKey;
        string token = Path.GetFileName(movedKey);
        string lineId = token.Split('-')[1];
        string healthyId = Path.GetFileName(healthy.StorageKey).Split('-')[1];
        store.RemoveObject(movedKey);
        store.Files.RemoveAll(f => f.StorageKey == movedKey);
        int uploadsBefore = store.OutputFileUploads.Count;

        StepExecutionResult retry = await executor.ExecuteAsync(CreateContext(configJson, executionId, stepId));

        retry.Status.Should().Be(StepStatus.Completed);
        store.OutputFileUploads.Should().HaveCount(uploadsBefore,
            "the preserved file name still identifies the moved row, so the retry uploads nothing again");
        store.HasObject(movedKey).Should().BeFalse("the served prefix must not be repopulated");
        store.Files.Should().ContainSingle("the healthy line is the only published file left")
            .Which.StorageKey.Should().Be(healthy.StorageKey,
                "the healthy line is skipped silently and the moved one is never re-registered");
        logger.Messages.Should().Contain(m => m.Contains(VoiceoverStepExecutor.NarrationFileWithheldCode) && m.Contains(lineId),
            "the quarantined line is refused by name");
        logger.Messages.Should().NotContain(m => m.Contains(VoiceoverStepExecutor.NarrationFileWithheldCode) && m.Contains(healthyId),
            "the healthy line is skipped silently, not refused");
    }

    [Fact]
    public Task Retry_refuses_a_moderation_moved_narration_file_by_its_preserved_name() =>
        AssertRetryRefusesMovedNarrationRowAsync((services, moved) =>
        {
            string token = Path.GetFileName(moved.StorageKey);
            SeedProjectFile(services, $"projects/{ProjectId}/quarantine/{token}", token, moved.OriginalFileName,
                moderation: FileModerationStatus.Quarantined);
        });

    [Fact]
    public Task Retry_refuses_a_csam_moved_narration_file_by_its_preserved_name() =>
        AssertRetryRefusesMovedNarrationRowAsync((services, moved) =>
        {
            string token = Path.GetFileName(moved.StorageKey);
            SeedProjectFile(services, $"projects/{ProjectId}/quarantine/{Guid.NewGuid():D}/{token}", token,
                moved.OriginalFileName, csam: CsamScanStatus.Quarantined);
        });

    [Fact]
    public async Task An_unreadable_file_registry_publishes_no_narration_file()
    {
        var (store, probe) = NewStore();
        store.ListFailure = new InvalidOperationException("registry down");
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        VoiceoverStepExecutor executor = CreatePublishingExecutor(client, store, probe.Object, scopes: null);

        StepExecutionResult result = await executor.ExecuteAsync(
            CreateContext(SerializeConfig(TwoLineInlineConfig()), Guid.NewGuid()));

        result.Status.Should().Be(StepStatus.Completed, "publication is best effort and never fails the step");
        store.OutputFileUploads.Should().BeEmpty("an unreadable registry must never fail open by registering");
        store.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancellation_during_the_file_registry_lookup_propagates_and_publishes_nothing()
    {
        var (store, probe) = NewStore();
        using var cts = new CancellationTokenSource();
        store.OnList = cts.Cancel;
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        VoiceoverStepExecutor executor = CreatePublishingExecutor(client, store, probe.Object, scopes: null);

        Func<Task> act = () => executor.ExecuteAsync(
            CreateContext(SerializeConfig(TwoLineInlineConfig()), cancellationToken: cts.Token));

        await act.Should().ThrowAsync<OperationCanceledException>();
        store.OutputFileUploads.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancellation_during_registration_removes_the_uploaded_object_before_rethrowing()
    {
        var (store, probe) = NewStore();
        using var cts = new CancellationTokenSource();
        store.OnRegister = cts.Cancel;
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        VoiceoverStepExecutor executor = CreatePublishingExecutor(client, store, probe.Object, scopes: null);

        Func<Task> act = () => executor.ExecuteAsync(
            CreateContext(SerializeConfig(TwoLineInlineConfig()), cancellationToken: cts.Token));

        await act.Should().ThrowAsync<OperationCanceledException>();
        store.OutputFileUploads.Should().ContainSingle();
        store.HasObject(store.OutputFileUploads[0]).Should().BeFalse(
            "the object uploaded by a cancelled publication is deleted before the rethrow");
        store.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_registration_leaves_no_orphan_narration_object()
    {
        var (store, probe) = NewStore();
        store.FailRegistration = true;
        var client = new VoiceoverCrossExecutionArtifactTests.CountingSpeechSynthesisClient();
        VoiceoverStepExecutor executor = CreatePublishingExecutor(client, store, probe.Object, scopes: null);

        StepExecutionResult result = await executor.ExecuteAsync(
            CreateContext(SerializeConfig(TwoLineInlineConfig()), Guid.NewGuid()));

        result.Status.Should().Be(StepStatus.Completed, "publication is best effort and never fails the step");
        store.OutputFileUploads.Should().HaveCount(2);
        foreach (string key in store.OutputFileUploads)
            store.HasObject(key).Should().BeFalse("an upload whose row was never written is deleted");
        store.Files.Should().BeEmpty();
    }
}
