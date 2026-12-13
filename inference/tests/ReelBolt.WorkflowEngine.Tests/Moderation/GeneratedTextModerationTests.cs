using System;
using ReelBolt.Shared.Workflows.RunTimeline;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Moderation;

/// <summary>
/// generated text is screened immediately before it reaches drawtext/TTS. A high-confidence
/// Block fails the step with <c>CONTENT_BLOCKED</c> (UserInput) and nothing is rendered or spoken;
/// the mid band and an unavailable call both fail open on this surface, and an Allow changes nothing.
/// </summary>
public sealed class GeneratedTextModerationTests
{
    private const string BlockMessage = "This text cannot be rendered.";

    private sealed class FakeGate : IContentModerationGate
    {
        public FakeGate(ModerationAction action, bool available = true)
        {
            Decision = new ModerationDecision(
                action, available, action == ModerationAction.Review,
                action == ModerationAction.Block ? "violence" : null,
                action == ModerationAction.Block ? BlockMessage : string.Empty,
                "hash");
        }

        public ModerationDecision Decision { get; }
        public List<ModerationInput> Inputs { get; } = [];
        public List<ModerationAttribution> Attributions { get; } = [];

        public Task<ModerationDecision> ModerateAsync(
            ModerationInput input, ModerationAttribution attribution, CancellationToken ct)
        {
            Inputs.Add(input);
            Attributions.Add(attribution);
            return Task.FromResult(Decision);
        }

        public Task<bool> ScreenGenerationPromptAsync(
            string text, IReadOnlyList<ModerationImageInput> images, ModerationAttribution attribution, CancellationToken ct)
            => Task.FromResult(Decision.Action != ModerationAction.Block);

        public Task<bool> ScreenGeneratedTextAsync(
            string text, string site, ModerationAttribution attribution, CancellationToken ct)
            => Task.FromResult(Decision.Action != ModerationAction.Block);

        public Task<bool> ScreenPublishAsync(
            ModerationInput input, ModerationAttribution attribution, CancellationToken ct)
            => Task.FromResult(Decision.Available && Decision.Action != ModerationAction.Block);
    }

    // =====================================================================
    // the render plan overlays
    // =====================================================================




    // =====================================================================
    // ThumbnailGenerate overlay
    // =====================================================================

    [Fact]
    public async Task A_blocked_thumbnail_overlay_fails_before_the_overlay_ffmpeg_call()
    {
        var gate = new FakeGate(ModerationAction.Block);
        var runner = new Mock<IVideoToolRunner>(MockBehavior.Strict);
        var workspace = new Mock<IProjectFileWorkspace>();
        var config = new ThumbnailGenerateStepConfig(
            Version: 1, AnalysisStepOrder: 1,
            OverlayText: "Launch day", OverlayPosition: ThumbnailOverlayPosition.LowerThird);

        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 2,
            StepType = StepType.ThumbnailGenerate,
            ThumbnailGenerateConfigJson = JsonSerializer.Serialize(config, JsonOptions())
        };

        var executor = new ThumbnailGenerateStepExecutor(
            runner.Object, workspace.Object, new Mock<IServiceScopeFactory>().Object,
            Options.Create(new VideoEditingOptions()), NullLogger<ThumbnailGenerateStepExecutor>.Instance,
            moderation: gate);

        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), OrganizationId = Guid.NewGuid() },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = [],
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "moderation-test",
            CancellationToken = CancellationToken.None
        });

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("CONTENT_BLOCKED");
        result.FailureClass.Should().Be(FailureClass.UserInput);
        result.ErrorDetails.Should().Contain(BlockMessage);
        runner.Verify(r => r.RunFfmpegAsync(
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);

        gate.Inputs.Should().ContainSingle().Which.Text.Should().Contain("Launch day");
        gate.Attributions[0].Surface.Should().Be(ModerationSurface.GeneratedText);
    }

    // =====================================================================
    // Timeline render title / caption text
    // =====================================================================

    [Fact]
    public async Task Timeline_render_blocks_title_and_caption_text_before_the_region_pass()
    {
        var projectId = Guid.NewGuid();
        var asset = new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        var settings = new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        var clip = new MediaClip(Guid.NewGuid(), "clip", 0, 30, asset);
        var title = new TitleClip(Guid.NewGuid(), "Title", 0, 30, "A blocked title");
        var caption = new Caption(Guid.NewGuid(), "Caption", 30, 30, "A blocked caption");
        var track = new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [clip, title, caption]);
        var document = new EditTimeline(Guid.NewGuid(), projectId, "doc", settings, [track], []);

        var gate = new FakeGate(ModerationAction.Block);
        var runner = new Mock<IVideoToolRunner>(MockBehavior.Strict);
        string scratch = Path.Combine(Path.GetTempPath(), "moderation-timeline-" + Guid.NewGuid().ToString("N"));
        var attribution = new ModerationAttribution(
            Guid.NewGuid(), projectId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            ModerationSurface.GeneratedText, ModerationContentKind.Text);
        var env = new TimelineRenderEnvironment(
            runner.Object, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(1), 1,
            NullRegionCache.Instance, projectId, Moderation: attribution)
        { Clearance = ReelBolt.WorkflowEngine.Tests.StoredClearance.For(document) };

        Func<Task> act = () => new TimelineRenderer(NullLogger.Instance, gate).RenderAsync(
            document, new TimelineRenderStepConfig(document.Id), new Dictionary<AssetRef, LocalAsset>(),
            Path.Combine(scratch, "out.mp4"), env, CancellationToken.None);

        await act.Should().ThrowAsync<TimelineContentBlockedException>().WithMessage(BlockMessage);
        runner.Verify(r => r.RunFfmpegAsync(
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
        gate.Inputs.Should().ContainSingle();
        gate.Inputs[0].Text.Should().Contain("A blocked title").And.Contain("A blocked caption");
        gate.Attributions[0].Surface.Should().Be(ModerationSurface.GeneratedText);
    }

    private static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

}
