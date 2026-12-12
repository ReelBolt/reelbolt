#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly MediaProbeResult GuardProbe = new(20, 30, 1, 1920, 1080, "h264", "aac", 48000);

    private static VideoAnalysisArtifact VoiceGuardArtifact(double speechRatio, bool camera, bool readable = true)
    {
        VideoAnalysisArtifact a = BuildArtifact(shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)], offeredIds: ["s0", "s1"]);
        if (!readable)
            return a;
        return a with
        {
            Shots = a.Shots.Select(s => s with { Audio = new VideoAnalysisShotAudio(-25, -10, speechRatio, "Medium") }).ToList(),
            Sources = [new VideoAnalysisSourceInfo(
                0, SourceVideoKey, a.Media,
                ProjectFileId: camera ? Guid.NewGuid() : null,
                StepResultId: camera ? null : Guid.NewGuid())]
        };
    }

    private sealed record GuardRun(PlanToRenderRun Run, string Filter, string[] Codes, JsonElement Output);

    private static async Task<GuardRun> RunGuardAsync(VideoAnalysisArtifact artifact, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null)
    {
        string voiceover = VoiceFamilyOutputJson(
            VoiceLine("vo1", 2.0, 3.0, VoiceFamilyLineKeyA),
            VoiceLine("vo2", 12.0, 5.0, VoiceFamilyLineKeyB));
        Guid? stepResultSource = artifact.Sources?.FirstOrDefault()?.StepResultId;
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            artifact, BuildDecisionJson(("s0", "s1", "keep")), voiceover, configure, argvProbe: GuardProbe,
            seedRunDatabase: (db, context) =>
            {
                if (stepResultSource is not { } id) return;
                db.WorkflowStepResults.Add(new WorkflowStepResult
                {
                    Id = id,
                    WorkflowExecutionId = context.Execution.Id,
                    WorkflowStepId = Guid.NewGuid(),
                    Status = StepStatus.Completed,
                    Output = "{}",
                    OutputStorageKey = $"projects/{context.Execution.ProjectId:D}/outputFiles/e/render.mp4",
                    ExecutedAt = DateTime.UtcNow.AddMinutes(-4)
                });
            });
        VoiceFamilyRenderCompleted(run);
        JsonElement root = run.PlanOutput;
        string[] codes = root.TryGetProperty("warnings", out JsonElement w)
            ? w.EnumerateArray().Select(x => x.GetProperty("code").GetString()!).ToArray()
            : [];
        return new GuardRun(run, run.FilterGraph, codes, root);
    }

    [Fact]
    public async Task Voice_guard_a_narrated_film_drops_source_sound_exactly_like_MuteSourceAudio_and_warns()
    {
        // Given a rendered film that is all speech, and the same film muted explicitly
        GuardRun baseline = await RunGuardAsync(VoiceGuardArtifact(0, camera: false, readable: false), c => c with { MuteSourceAudio = true });

        // When the plan is rendered with narration over it and the source sound kept
        GuardRun guarded = await RunGuardAsync(VoiceGuardArtifact(1.0, camera: false));

        // Then the render graph is the muted film's and the plan warns that the source sound was muted
        guarded.Filter.Should().Be(baseline.Filter);
        guarded.Codes.Should().Contain("voiceover_source_narration_muted");
    }

    [Fact]
    public async Task Voice_guard_speech_on_camera_footage_only_warns_and_leaves_the_render_graph_untouched()
    {
        // Given camera footage with no speech facts, and the same footage with speech under the lines
        GuardRun baseline = await RunGuardAsync(VoiceGuardArtifact(0, camera: true, readable: false));

        // When the plan is rendered with narration over it
        GuardRun guarded = await RunGuardAsync(VoiceGuardArtifact(1.0, camera: true));

        // Then only a warning is raised and the render graph is unchanged
        guarded.Filter.Should().Be(baseline.Filter);
        guarded.Codes.Should().Contain("voiceover_source_speech_under_lines");
        guarded.Codes.Should().NotContain("voiceover_source_narration_muted");
    }

    [Fact]
    public async Task Voice_guard_a_source_without_speech_changes_nothing()
    {
        // Given a source whose measured speech is zero
        GuardRun baseline = await RunGuardAsync(VoiceGuardArtifact(0, camera: false, readable: false));

        // When the plan is rendered with narration over it
        GuardRun guarded = await RunGuardAsync(VoiceGuardArtifact(0.0, camera: false));

        // Then the render graph is unchanged, no guard warning is raised and no guard node is carried
        guarded.Filter.Should().Be(baseline.Filter);
        guarded.Codes.Should().NotContain(c => c.StartsWith("voiceover_source_"));
        guarded.Output.GetProperty("voiceover").TryGetProperty("sourceSpeechGuard", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Voice_guard_unreadable_speech_facts_change_nothing()
    {
        // Given a source with no speech facts at all
        GuardRun baseline = await RunGuardAsync(VoiceGuardArtifact(0, camera: false, readable: false));

        // When the plan is rendered a second time with narration over it
        GuardRun guarded = await RunGuardAsync(VoiceGuardArtifact(0, camera: false, readable: false));

        // Then nothing differs and no guard warning is raised
        guarded.Filter.Should().Be(baseline.Filter);
        guarded.Codes.Should().NotContain(c => c.StartsWith("voiceover_source_"));
    }

    [Theory]
    [InlineData("duck")]
    [InlineData("replace")]
    [InlineData("mute")]
    public async Task Voice_guard_never_fires_when_the_mode_or_mute_is_explicit(string which)
    {
        // Given an explicit mode or mute
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configure = which switch
        {
            "duck" => c => c with { VoiceoverMode = VoiceoverMode.DuckDialogue },
            "replace" => c => c with { VoiceoverMode = VoiceoverMode.ReplaceDialogue },
            _ => c => c with { MuteSourceAudio = true }
        };
        GuardRun baseline = await RunGuardAsync(VoiceGuardArtifact(0, camera: false, readable: false), configure);

        // When a fully spoken rendered film is planned with the same explicit setting
        GuardRun guarded = await RunGuardAsync(VoiceGuardArtifact(1.0, camera: false), configure);

        // Then the render graph is unchanged and no guard warning is raised
        guarded.Filter.Should().Be(baseline.Filter);
        guarded.Codes.Should().NotContain(c => c.StartsWith("voiceover_source_"));
    }

    [Fact]
    public async Task Voice_guard_case_a_render_graph_differs_from_the_unmuted_film()
    {
        // Given the unmuted film and a fully spoken rendered film
        GuardRun unmuted = await RunGuardAsync(VoiceGuardArtifact(0, camera: false, readable: false));

        // When the plan is rendered with the guard in force
        GuardRun guarded = await RunGuardAsync(VoiceGuardArtifact(1.0, camera: false));

        // Then muting changes the render graph of this fixture at all
        guarded.Filter.Should().NotBe(unmuted.Filter, "the narrated-film case must actually drop the source sound from the render");
    }

    [Fact]
    public async Task Voice_guard_case_a_headroom_matches_an_explicit_mute()
    {
        // Given a fully spoken rendered film muted explicitly
        GuardRun muted = await RunGuardAsync(VoiceGuardArtifact(1.0, camera: false), c => c with { MuteSourceAudio = true });

        // When the same film is planned with the guard in force
        GuardRun guarded = await RunGuardAsync(VoiceGuardArtifact(1.0, camera: false));

        // Then the review facts on the voiceover node report no dialogue under the lines in both
        string mutedHeadroom = muted.Output.GetProperty("voiceover").GetProperty("headroom").GetRawText();
        string guardedHeadroom = guarded.Output.GetProperty("voiceover").GetProperty("headroom").GetRawText();
        guardedHeadroom.Should().Be(mutedHeadroom, $"guarded={guardedHeadroom} muted={mutedHeadroom}");
    }
}
