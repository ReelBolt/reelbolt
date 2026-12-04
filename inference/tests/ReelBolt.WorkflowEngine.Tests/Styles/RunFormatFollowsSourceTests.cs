using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Styles;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Styles;

/// <summary>
/// A converted run renders its film from the run timeline: the render follows the run's format, and Original follows the source's own
/// canvas (the compile's resolved settings) instead of the render config's landscape default.
/// </summary>
public class RunFormatFollowsSourceTests
{
    private static (TimelineRenderStepConfig Config, string Json) ConvertedRender()
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        Dictionary<Guid, AgentType> agentTypes = steps
            .Select((s, i) => new KeyValuePair<Guid, AgentType>(s.AgentDefinitionId, template.Steps[i].AgentType))
            .ToDictionary(p => p.Key, p => p.Value);

        NewEngine.StoredRunConversion conversion = NewEngine.ConvertStoredRun(
            WorkflowTemplateCatalog.SoundEffectsTemplateKey, steps, agentTypes, context: null, Guid.NewGuid(), runFileName: null);

        conversion.Converted.Should().BeTrue();
        WorkflowStep render = steps.Single(s => s.StepType == StepType.TimelineRender);
        return (
            JsonSerializer.Deserialize<TimelineRenderStepConfig>(render.TimelineRenderConfigJson!, TimelineRenderStepExecutor.ConfigJsonOptions)!,
            render.TimelineRenderConfigJson!);
    }

    private static WorkflowExecution Execution(RunOutputFormat? format) => new()
    {
        Id = Guid.NewGuid(),
        OutputFormatOverride = format
    };

    private static EditTimelineSettings SourceSettings(int width, int height)
    {
        VideoAnalysisArtifact artifact = new(
            1, new VideoAnalysisMedia(30, 30, 1, width, height),
            [new VideoAnalysisShot("s0", 0, 6)], [], [], [], ["s0"],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));
        EditTimelineSettings settings = new FootageAnchors(artifact).Settings;
        settings.Width.Should().Be(width);
        settings.Height.Should().Be(height);
        return settings;
    }

    private static ResolvedRenderTarget Resolve(TimelineRenderStepConfig config, string json, RunOutputFormat? format, EditTimelineSettings source) =>
        TimelineRenderPresets.Resolve(
            RunStyleOverrides.ApplyToTimelineRender(config, Execution(format), RunStyleOverrides.PresetSetByStep(json)), source);

    [Fact]
    public void The_converted_render_config_leaves_its_preset_to_the_landscape_default()
    {
        (TimelineRenderStepConfig config, string json) = ConvertedRender();

        json.Should().NotContain("preset");
        config.Preset.Should().Be(TimelineRenderPreset.Hd1080p16x9);

        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(config, SourceSettings(1080, 1920));

        (target.Width, target.Height).Should().Be((1920, 1080));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(RunOutputFormat.Original)]
    public void A_9x16_source_with_Original_renders_9x16(RunOutputFormat? format)
    {
        (TimelineRenderStepConfig config, string json) = ConvertedRender();

        ResolvedRenderTarget target = Resolve(config, json, format, SourceSettings(1080, 1920));

        (target.Width, target.Height).Should().Be((1080, 1920));
        target.Preset.Should().Be(TimelineRenderPreset.Master);
    }

    [Fact]
    public void A_4x5_source_with_Original_renders_4x5()
    {
        (TimelineRenderStepConfig config, string json) = ConvertedRender();

        ResolvedRenderTarget target = Resolve(config, json, RunOutputFormat.Original, SourceSettings(1080, 1350));

        (target.Width, target.Height).Should().Be((1080, 1350));
    }

    [Fact]
    public void A_landscape_source_with_Original_renders_16x9_not_a_hard_coded_vertical()
    {
        (TimelineRenderStepConfig config, string json) = ConvertedRender();

        ResolvedRenderTarget target = Resolve(config, json, RunOutputFormat.Original, SourceSettings(1920, 1080));

        (target.Width, target.Height).Should().Be((1920, 1080));
    }

    [Fact]
    public void An_explicit_vertical_still_renders_9x16()
    {
        (TimelineRenderStepConfig config, string json) = ConvertedRender();

        ResolvedRenderTarget target = Resolve(config, json, RunOutputFormat.Vertical, SourceSettings(1920, 1080));

        (target.Width, target.Height).Should().Be((1080, 1920));
        target.Preset.Should().Be(TimelineRenderPreset.Vertical9x16);
    }

    [Theory]
    [InlineData(RunOutputFormat.Square, TimelineRenderPreset.Square1x1)]
    [InlineData(RunOutputFormat.Portrait, TimelineRenderPreset.Portrait4x5)]
    [InlineData(RunOutputFormat.Landscape, TimelineRenderPreset.Hd1080p16x9)]
    public void An_explicit_format_is_unchanged(RunOutputFormat format, TimelineRenderPreset preset)
    {
        (TimelineRenderStepConfig config, string json) = ConvertedRender();

        RunStyleOverrides.ApplyToTimelineRender(config, Execution(format), RunStyleOverrides.PresetSetByStep(json))
            .Preset.Should().Be(preset);
    }

    [Fact]
    public void A_config_that_names_its_own_preset_is_left_as_it_is()
    {
        (TimelineRenderStepConfig config, _) = ConvertedRender();
        TimelineRenderStepConfig named = config with { Preset = TimelineRenderPreset.Square1x1 };
        string json = JsonSerializer.Serialize(named, TimelineRenderStepExecutor.ConfigJsonOptions);

        RunStyleOverrides.PresetSetByStep(json).Should().BeTrue();
        RunStyleOverrides.ApplyToTimelineRender(named, Execution(RunOutputFormat.Vertical), presetSetByStep: true)
            .Preset.Should().Be(TimelineRenderPreset.Square1x1);
    }

    [Fact]
    public void A_render_of_a_stored_editor_timeline_is_not_changed_by_the_run_format()
    {
        (TimelineRenderStepConfig config, _) = ConvertedRender();
        TimelineRenderStepConfig editor = config with { UseRunTimeline = false };

        RunStyleOverrides.ApplyToTimelineRender(editor, Execution(RunOutputFormat.Vertical), presetSetByStep: false)
            .Should().BeSameAs(editor);
    }

    [Fact]
    public void The_compile_path_is_unchanged_when_the_run_format_is_Original()
    {
        VideoCompileStepConfig config = new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Previous), AnalysisStepOrder: 1, OutputFormat: VideoOutputFormat.Source);

        VideoCompileStepConfig result = RunStyleOverrides.ApplyToCompile(config, Execution(RunOutputFormat.Original), out IReadOnlyList<string> applied);

        result.Should().BeSameAs(config);
        applied.Should().BeEmpty();
    }
}
