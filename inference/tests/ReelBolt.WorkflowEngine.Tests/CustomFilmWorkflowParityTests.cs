#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A customer's own case on real ffmpeg: a custom Voiceover → VideoAnalyze → VideoCompile recipe converts with the switch on, its converted shadow compile produces the run timeline and the converted render films it like the old compile did.</summary>
public partial class VideoCompileNarrationAndFormatTests
{
    [RealFfmpegFact]
    public async Task A_custom_three_step_workflow_converts_and_lands_the_same_film_the_old_path_did()
    {
        Guid definition = Guid.NewGuid();
        VideoCompileStepConfig compileConfig = new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1)
        {
            Crf = 0,
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            OutputFileName = "voiceover-cut.mp4"
        };
        WorkflowStep Step(int order, StepType type, string? config = null) => new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = definition,
            AgentDefinitionId = Guid.NewGuid(),
            StepOrder = order,
            StepType = type,
            VideoCompileConfigJson = config
        };
        List<WorkflowStep> steps =
        [
            Step(1, StepType.Voiceover),
            Step(2, StepType.VideoAnalyze),
            Step(3, StepType.VideoCompile, JsonSerializer.Serialize(compileConfig, ConfigOptions))
        ];

        NewEngine.CheckStart(true, false, "custom-voiceover-analyze-compile", steps).Should().BeNull("no RENDER_NOT_SUPPORTED_YET at start");
        NewEngine.Assessment assessment = NewEngine.Assess("custom-voiceover-analyze-compile", steps);
        assessment.Supported.Should().BeTrue();
        assessment.Custom.Should().BeTrue();
        Guid renderAgent = Guid.NewGuid();
        NewEngine.Apply(assessment, steps, renderAgent).Should().BeTrue();
        NewEngine.IsConverted(steps).Should().BeTrue();
        steps.Select(s => s.StepType).Should().Equal(
            StepType.Voiceover, StepType.VideoAnalyze, StepType.ResolveRunTimeline, StepType.VideoCompile, StepType.TimelineRender);
        int compileAt = steps.FindIndex(s => s.StepType == StepType.VideoCompile);
        steps[compileAt - 1].StepType.Should().Be(StepType.ResolveRunTimeline, "the resolve sits directly before its compile");
        steps[compileAt + 1].StepType.Should().Be(StepType.TimelineRender, "the render sits directly after the compile it films");
        steps.Select(s => s.StepOrder).Should().Equal(Enumerable.Range(1, steps.Count));

        WorkflowStep convertedCompile = steps[compileAt];
        WorkflowStep renderStep = steps[compileAt + 1];
        VideoCompileStepConfig shadowConfig = JsonSerializer.Deserialize<VideoCompileStepConfig>(
            convertedCompile.VideoCompileConfigJson!, ConfigOptions)!;
        shadowConfig.ShadowOnly.Should().BeTrue();
        shadowConfig.ShadowTimeline.Should().BeTrue();
        TimelineRenderStepConfig convertedRender = JsonSerializer.Deserialize<TimelineRenderStepConfig>(
            renderStep.TimelineRenderConfigJson!, TimelineRenderStepExecutor.ConfigJsonOptions)!;
        convertedRender.UseRunTimeline.Should().BeTrue("the converted render films the run timeline");
        convertedRender.Encode!.Crf.Should().Be(0, "the compile's own encoder setting reaches the converted render");
        convertedRender.OutputFileName.Should().Be("voiceover-cut.mp4", "the compile's own name reaches the converted render");

        (string work, FfmpegVideoToolRunner runner, IOptions<VideoEditingOptions> options) = NewWork("custom3parity");
        try
        {
            string clip = MakeSyncClip(work);
            VideoAnalysisArtifact baseArtifact = SingleSourceArtifact(3.0, 128, 72);
            VideoAnalysisArtifact artifact = baseArtifact with
            {
                Sources = [new VideoAnalysisSourceInfo(0, SourceKey(0), baseArtifact.Media, ProjectFileId: Guid.NewGuid())]
            };

            var oldPath = new CompileFixture(artifact, sourcesHaveAudio: true)
            {
                RealToolRunner = runner,
                RealProbe = new FfprobeMediaProbe(runner, options, NullLogger<FfprobeMediaProbe>.Instance),
                SourceFile = clip,
                OutputCopy = Path.Combine(work, "old-path.mp4")
            };
            oldPath.Config = _ => compileConfig;
            StepExecutionResult compiled = await oldPath.RunAsync(BuildDecisionJson("s0"));
            compiled.Status.Should().Be(StepStatus.Completed, because: compiled.ErrorDetails ?? compiled.Output);

            Guid projectId = Guid.NewGuid(), executionId = Guid.NewGuid();
            CapturingRunTimelineWriter writer = new(projectId);
            var shadowPath = new CompileFixture(artifact, sourcesHaveAudio: true)
            {
                RealToolRunner = runner,
                RealProbe = new FfprobeMediaProbe(runner, options, NullLogger<FfprobeMediaProbe>.Instance),
                SourceFile = clip,
                TimelineWriter = writer,
                Execution = new WorkflowExecution { Id = executionId, ProjectId = projectId }
            };
            shadowPath.Config = _ => shadowConfig;
            StepExecutionResult shadow = await shadowPath.RunAsync(BuildDecisionJson("s0"));
            shadow.Status.Should().Be(StepStatus.Completed, because: shadow.ErrorDetails ?? shadow.Output);

            writer.Committed.Should().NotBeNull("the converted shadow compile commits its own actions");
            writer.Committed!.Actions.Select(a => a.Kind).Should().Contain(TimelineActionKind.KeepSpans, "the compile's own decision became the cut");
            JsonObject shadowOutput = JsonNode.Parse(shadow.Output)!.AsObject();
            List<AnchorResolvedSpan> spans = shadowOutput[RunTimelineResolvedSpans.Member] is JsonNode node
                ? JsonSerializer.Deserialize<List<AnchorResolvedSpan>>(node.ToJsonString(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!
                : [];
            spans.Should().NotBeEmpty("the compiled cut resolved to spans the fold lays");
            FootageAnchors anchors = new(artifact);
            anchors.SetResolvedSpans(spans);
            EditTimeline produced = writer.Produce(anchors);
            Track video = produced.Tracks.SingleOrDefault(t => t.Name == "V1") ?? throw new InvalidOperationException($"tracks={string.Join(",", produced.Tracks.Select(t => t.Name))}");
            video.Items.OfType<MediaClip>().Should().NotBeEmpty("the produced document plays the compile's kept cut");

            string newFilm = await RenderProducedHead(work, runner, clip, produced, convertedRender);

            FramesOf(work, oldPath.OutputCopy!).Should().BeCloseTo(FramesOf(work, newFilm), 3, "the same program length");
            ProbeDuration(work, newFilm, "a:0").Should().BeApproximately(ProbeDuration(work, oldPath.OutputCopy!, "a:0"), 0.1);
            foreach (double at in new[] { 0.5, 2.5 })
            {
                byte[] oldLuma = LumaAt(work, oldPath.OutputCopy!, at), newLuma = LumaAt(work, newFilm, at);
                oldLuma.Zip(newLuma, (x, y) => Math.Abs(x - y)).Average().Should().BeLessThan(12, $"the same picture at {at} s");
            }

            double[] oldSound = Normalised(Envelope(work, oldPath.OutputCopy!)), newSound = Normalised(Envelope(work, newFilm));
            int windows = Math.Min(oldSound.Length, newSound.Length);
            Enumerable.Range(0, windows).Count(w => Math.Abs(oldSound[w] - newSound[w]) > 0.15).Should().BeLessThanOrEqualTo(1,
                "the loudness envelope matches the old path's");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private sealed class CapturingRunTimelineWriter(Guid projectId) : IRunTimelineWriter
    {
        public string? SeedDocumentJson { get; private set; }
        public TimelineCommitRequest? Committed { get; private set; }

        public Task<RunTimelineHead?> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
        {
            SeedDocumentJson = seedDocumentJson;
            return Task.FromResult<RunTimelineHead?>(new RunTimelineHead(executionId, projectId, 1, TimelineCompilerRevision.Current, seedDocumentJson));
        }

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            Committed = request;
            return Task.FromResult(new TimelineCommitResult(true, [.. request.Actions.Select(a => a.Kind.ToString())], [], request.BaseRevision + 1));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 1));

        public EditTimeline Produce(FootageAnchors withSpans)
        {
            SeedDocumentJson.Should().NotBeNull("the converted shadow compile seeds the run timeline");
            Committed.Should().NotBeNull("the converted shadow compile commits its own actions");
            TimelineBatch batch = new(Guid.NewGuid(), Committed!.ExecutionId, Committed.StepResultId, null, null, null, null, null,
                Committed.Mode, Committed.BaseRevision, Committed.BaseRevision + 1, TimelineCompilerRevision.Current, Committed.BaseRevision, Committed.Actions);
            EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(SeedDocumentJson!, EditTimelineJson.Options)!;
            return new TimelineFold(new TimelinePrimitives(), withSpans).Fold(seed, [batch]).Document;
        }
    }

    private static async Task<string> RenderProducedHead(
        string work, FfmpegVideoToolRunner runner, string clipPath, EditTimeline produced, TimelineRenderStepConfig converted)
    {
        MediaClip clip = produced.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().First();
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [clip.AssetRef] = new LocalAsset(clipPath, "parity|1", new MediaProbeResult(3, 30, 1, 128, 72, "h264", "aac", 48000))
        };
        string output = Path.Combine(work, "new-path.mp4");
        string scratch = Path.Combine(work, "tl-scratch");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId)
        {
            Clearance = StoredClearance.For(produced with { Name = "parity" })
        };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(produced, converted, assets, output, env, CancellationToken.None);
        return output;
    }
}
