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
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class VideoAnalyzeStepExecutorTests
{
    /// <summary>S48: every transcript word carries the SourceIndex of its own clip, so the compile judges source 1 spans against source 1 words.</summary>
    [Fact]
    public async Task Transcript_words_carry_the_source_index_of_their_own_clip()
    {
        string artifactJson = await AnalyseTwoTranscribedSourcesAsync();
        using JsonDocument doc = JsonDocument.Parse(artifactJson);
        JsonElement words = doc.RootElement.GetProperty("words");
        words.GetArrayLength().Should().Be(4);
        words.EnumerateArray().Select(w => w.GetProperty("sourceIndex").GetInt32()).Should().Equal(0, 0, 1, 1);
    }

    /// <summary>Runs the real analyze step over two clips with a transcript each and returns the artifact JSON it wrote.</summary>
    internal static async Task<string> AnalyseTwoTranscribedSourcesAsync()
    {
        Guid fileA = Guid.NewGuid();
        Guid fileB = Guid.NewGuid();
        StepExecutionContext context = CreateContext(
            out Mock<IProjectFileWorkspace> workspace,
            out Mock<IMediaProbe> probe,
            out Mock<ISilenceDetector> silence,
            out Mock<IShotDetector> shotDetector,
            out Mock<ITranscriptionClientFactory> transcriptionFactory,
            out Mock<IInferenceProviderResolver> providerResolver,
            configOverride: cfg => cfg with
            {
                Transcription = VideoTranscriptionMode.Required,
                DetectSilence = false,
                Sources = [new VideoSourceRef(VideoSourceKind.ProjectFile, ProjectFileId: fileA), new VideoSourceRef(VideoSourceKind.ProjectFile, ProjectFileId: fileB)]
            });

        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ProjectWorkspaceFile>
        {
            new(fileA, ProjectId, "a.mp4", null, "uploads", "projects/p/files/a.mp4", "video/mp4", 1024, DateTime.UtcNow, null),
            new(fileB, ProjectId, "b.mp4", null, "uploads", "projects/p/files/b.mp4", "video/mp4", 1024, DateTime.UtcNow, null)
        });
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.Is<string>(k => k.StartsWith("projects/p/files/")), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, dest, _) => { File.WriteAllBytes(dest, new byte[10]); return Task.CompletedTask; });
        probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(4, 30, 1, 1920, 1080, "h264", "aac", 48000));
        silence.Setup(s => s.DetectAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<(double, double)>());
        shotDetector.Setup(s => s.DetectShotsAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { (0.0, 4.0) });
        providerResolver.Setup(r => r.ResolveTranscriptionAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedTranscriptionProvider(Guid.NewGuid(), "whisper-local", InferenceProviderKind.OpenAICompatible, "http://localhost:9999", "whisper-1", "", 30));

        var results = new Queue<TranscriptResult>(
        [
            new TranscriptResult("Clip one.", [new TranscriptSegment("Clip one.", 0.1, 1.0)], [new TranscriptWord("Clip", 0.1, 0.5), new TranscriptWord("one.", 0.5, 1.0)], "en"),
            new TranscriptResult("Clip two.", [new TranscriptSegment("Clip two.", 0.2, 1.2)], [new TranscriptWord("Clip", 0.2, 0.6), new TranscriptWord("two.", 0.6, 1.2)], "en")
        ]);
        var client = new Mock<ITranscriptionClient>();
        client.Setup(c => c.TranscribeAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => results.Dequeue());
        transcriptionFactory.Setup(f => f.Get(It.IsAny<ResolvedTranscriptionProvider>())).Returns(client.Object);

        var audioExtractor = new Mock<IAudioExtractor>();
        audioExtractor.Setup(a => a.ExtractWavAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<IMediaWorkspace, string, string, CancellationToken>(async (ws, _, outPath, ct) => await ws.WriteBytesAsync(outPath, new byte[100], ct));

        VideoAnalyzeStepExecutor executor = CreateExecutor(workspace, probe, silence, shotDetector, transcriptionFactory, providerResolver, audioExtractor);
        string? artifactJson = null;
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<Guid, string, string, string, CancellationToken, string>((_, path, _, _, _, _) => artifactJson = File.ReadAllText(path))
            .ReturnsAsync("projects/p/agentFiles/video-analysis/e/step-1-analysis.json");

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        return artifactJson!;
    }
}
