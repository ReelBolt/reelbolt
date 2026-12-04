#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Services.Briefs;
using ReelBolt.WorkflowEngine.Services.Styles;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The API's reading of what a run's style and brief set agrees with what the compile's own writers change, on every open member.</summary>
public class RunSettingContextAgreementTests
{
    private static readonly System.Text.Json.JsonSerializerOptions StyleJsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static VideoCompileStepConfig Config(VideoCompileMode mode = VideoCompileMode.Reencode) =>
        new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0) with { Mode = mode };

    private static WorkflowExecution Execution(StyleConfig? style, StoredRunBrief? brief, RunOutputFormat? format) => new()
    {
        StyleConfigJson = style is null ? null : System.Text.Json.JsonSerializer.Serialize(new RunStyleSnapshot("s", null, null, style), StyleJsonOptions),
        RunBriefJson = brief is null ? null : RunBriefJson.Serialize(brief),
        OutputFormatOverride = format
    };

    /// <summary>The open members the compile's real writers newly set on <paramref name="config"/>: the full member diff, filtered to the inventory's open ones.</summary>
    private static IReadOnlyList<string> Real(VideoCompileStepConfig config, WorkflowExecution execution, StoredRunBrief? brief)
    {
        VideoCompileStepConfig after = RunBriefOverrides.ApplyToCompile(config, brief is null ? null : new RunBriefState(brief));
        after = RunStyleOverrides.ApplyToCompile(after, execution, out _);
        HashSet<string> before = [.. VideoCompileParityInventory.MembersSet(config)];
        return VideoCompileParityInventory.OpenOnly(VideoCompileParityInventory.MembersSet(after).Where(m => !before.Contains(m)));
    }

    public static IEnumerable<object[]> Cases()
    {
        StyleConfig smooth = new(Editing: StyleEditing.SmoothTransitions);
        StyleConfig fast = new(Dynamics: StyleDynamics.Fast);
        Guid file = Guid.NewGuid();
        StoredRunBrief insert = new(SourceFiles: [new RunBriefSourceFiles(RunBriefFileRole.InsertContent, [file])]);
        yield return new object[] { "smooth style", smooth, null!, RunOutputFormat.Original, Config() };
        yield return new object[] { "smooth style, stream copy", smooth, null!, RunOutputFormat.Original, Config(VideoCompileMode.StreamCopy) };
        yield return new object[] { "smooth style, stream copy forced to re-encode by a format", smooth, null!, RunOutputFormat.Vertical, Config(VideoCompileMode.StreamCopy) };
        yield return new object[] { "style pace", fast, null!, RunOutputFormat.Original, Config() };
        yield return new object[] { "brief pace", null!, new StoredRunBrief(Pace: "calm"), RunOutputFormat.Original, Config() };
        yield return new object[] { "brief pace, stream copy forced by a format", null!, new StoredRunBrief(Pace: "calm"), RunOutputFormat.Square, Config(VideoCompileMode.StreamCopy) };
        yield return new object[] { "brief card sound", null!, new StoredRunBrief(OverlayCardAudio: "mute"), RunOutputFormat.Original, Config() };
        yield return new object[] { "brief insert file", null!, insert, RunOutputFormat.Original, Config() };
        yield return new object[] { "nothing open", new StyleConfig(Editing: StyleEditing.JumpCuts), new StoredRunBrief(), RunOutputFormat.Original, Config() };
        // Members the config already set are not set again by the run.
        yield return new object[] { "pace over a config with its own dynamics", fast, new StoredRunBrief(Pace: "calm"), RunOutputFormat.Original, Config() with { Dynamics = new VideoDynamicsConfig() } };
        yield return new object[] { "smooth style over its own transitions", smooth, null!, RunOutputFormat.Original, Config() with { TransitionPolicy = VideoTransitionPolicy.Auto } };
        yield return new object[] { "insert file over its own insert content", null!, insert, RunOutputFormat.Original, Config() with { InsertContentProjectFileId = Guid.NewGuid() } };
        yield return new object[] { "card sound already the same", null!, new StoredRunBrief(OverlayCardAudio: "mute"), RunOutputFormat.Original, Config() with { MediaOverlayCardAudioDefault = MediaOverlayCardAudio.Mute } };
        yield return new object[] { "everything at once", new StyleConfig(Editing: StyleEditing.SmoothTransitions, Dynamics: StyleDynamics.Calm), new StoredRunBrief(Pace: "fast", OverlayCardAudio: "keep", SourceFiles: [new RunBriefSourceFiles(RunBriefFileRole.InsertContent, [file])]), RunOutputFormat.Original, Config() };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_api_reading_and_the_engine_writer_agree_with_the_compiles_real_overrides(
        string name, StyleConfig? style, StoredRunBrief? brief, RunOutputFormat format, VideoCompileStepConfig config)
    {
        WorkflowExecution execution = Execution(style, brief, format);
        IReadOnlyList<string> real = Real(config, execution, brief);
        bool forces = RunStyleOverrides.FormatOverride(execution) is not null;

        new RunSettingContext(style, brief, forces, RunStyleOverrides.FormatOverride(execution)).OpenMembersSetBy(config).Should().BeEquivalentTo(real, "the API's reading: " + name);
        RunSettingWriter.For(execution, brief).OpenMembersSetBy(config).Should().BeEquivalentTo(real, "the engine's writer: " + name);
    }
}
