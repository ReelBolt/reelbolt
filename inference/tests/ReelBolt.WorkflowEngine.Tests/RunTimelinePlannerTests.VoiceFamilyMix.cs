#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Voiceover;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static VideoAnalysisArtifact VoiceMixArtifact() => BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"], durationSec: 10.0);

    private static string VoiceMixDecision() => BuildDecisionJson(("s0", "s0", "keep"));

    private static Func<RunTimelineStepConfig, RunTimelineStepConfig> VoiceMixConfig(VoiceoverMode mode) => c => c with
    {
        VoiceoverMode = mode,
        VoiceoverDuckDb = -14,
        VoiceoverDuckRampMs = 250
    };

    private static string VoiceMixOutput(double startSec, double durationSec, string? voiceProject = null)
    {
        string json = VoiceFamilyOutputJson(VoiceLine("vo0", startSec, durationSec, VoiceFamilyLineKeyA, "And that is the whole story."));
        if (voiceProject is null) return json;
        System.Text.Json.Nodes.JsonNode root = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        root["view"]!["lines"]![0]!["voiceProject"] = voiceProject;
        return root.ToJsonString();
    }

    private static void VoiceMixRefoldMatchesTheCommit(PlanToRenderRun run)
    {
        run.StoredAnchors.Should().NotBeNull();
        run.StoredAnchors!.VoiceMix.Should().NotBeNull("the stored plan facts rebuild the voice mix the plan committed with");
        run.StoredAnchors.VoiceMix!.Lines.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Voice_mix_a_duck_dialogue_plan_lays_its_line_and_gate_on_the_run_timeline_and_the_stored_facts_rebuild_them()
    {
        // Given one narration line in a library voice, ducking the dialogue
        VoiceFamilyRegistrar registrar = new(lines => lines.ToDictionary(
            l => l.LineId, l => new VoiceLineRegistration(Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001"), null), StringComparer.Ordinal));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            VoiceMixArtifact(), VoiceMixDecision(), VoiceMixOutput(2.0, 3.0), VoiceMixConfig(VoiceoverMode.DuckDialogue), registrar: registrar,
            seedRunDatabase: (db, context) => db.ProjectFiles.Add(new ProjectFile
            {
                Id = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001"),
                ProjectId = context.Execution.ProjectId,
                OriginalFileName = "line.wav",
                StorageKey = $"projects/{context.Execution.ProjectId:D}/agentFiles/voice-lines/library/line.wav",
                MimeType = "audio/wav",
                SizeBytes = 100,
                SourceKind = VoiceLineStorage.SourceKind
            }));

        // Then the line is registered once under its vendor voice, sits on the cut as an audio clip, the dialogue ducks, and the render completes
        VoiceFamilyRenderCompleted(run);
        registrar.Calls.Should().Be(1);
        registrar.Requested.Select(l => (l.LineId, l.RemoteVoiceId)).Should().Equal(("vo0", "vendor-voice-1"));
        run.Document.Should().NotBeNull("the plan committed its run timeline");
        Guid lineFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
        MediaClip[] voice = [.. run.Document!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.AssetRef.ProjectFileId == lineFile)];
        voice.Should().HaveCount(1, "the line is on the cut as an audio clip of the registered file");
        run.Document.Tracks.Single(t => t.Items.Contains(voice[0])).Kind.ToString().Should().Contain("Audio");

        Track dialogue = run.Document.Tracks.Single(t => t.Name == TimelineFold.DialogTrack);
        dialogue.Duck.Should().NotBeNull();
        dialogue.Duck!.Keys.Should().NotBeNullOrEmpty("the kept gate gave the dialogue its duck keys");
        dialogue.Duck.Keys!.Min(k => k.Value).Should().BeApproximately(-14, 0.5);
        run.PlanOutput.TryGetProperty("voiceMix", out _).Should().BeTrue();
        VoiceMixRefoldMatchesTheCommit(run);
    }

    [Fact]
    public async Task Voice_mix_a_line_running_past_the_last_picture_puts_a_hold_clip_after_it_and_the_stored_facts_rebuild_it()
    {
        // Given a line that starts at 8s and speaks for 3s over a 10s picture
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(VoiceMixArtifact(), VoiceMixDecision(), VoiceMixOutput(8.0, 3.0), VoiceMixConfig(VoiceoverMode.DuckDialogue));

        // Then the plan reports the 1.25s extension and the last picture is held until the line is done
        VoiceFamilyRenderCompleted(run);
        VoiceFamilyNode(run).GetProperty("extendedForNarrationSec").GetDouble().Should().Be(1.25);
        run.Document.Should().NotBeNull();
        Track video = run.Document!.Tracks.Single(t => t.Name == TimelineFold.VideoTrack);
        MediaClip last = video.Items.OfType<MediaClip>().OrderBy(c => c.RecordOut).Last();
        last.Hold.Should().BeTrue("the last frame is held until the line is done");
        last.RecordOut.Should().BeGreaterThan(video.Items.OfType<MediaClip>().Where(c => !c.Hold).Max(c => c.RecordOut));
        VoiceMixRefoldMatchesTheCommit(run);
    }

    [Fact]
    public async Task Voice_mix_a_line_the_registrar_cannot_file_refuses_by_name_and_places_no_empty_asset()
    {
        // Given a registrar that files none of the lines
        VoiceFamilyRegistrar registrar = new(_ => new Dictionary<string, VoiceLineRegistration>(StringComparer.Ordinal));

        // When the plan runs
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            VoiceMixArtifact(), VoiceMixDecision(), VoiceMixOutput(2.0, 3.0), VoiceMixConfig(VoiceoverMode.DuckDialogue), registrar: registrar);

        // Then it fails by name, the render never starts, and nothing the customer changed is blamed
        registrar.Calls.Should().Be(1);
        run.Plan.Status.Should().Be(StepStatus.Failed, run.Plan.Output + " " + run.Diagnostics);
        run.Plan.FailureCode.Should().Be(VoiceLineFiles.NoAudioFileCode);
        run.Plan.ErrorDetails.Should().Contain("Nothing you changed needs fixing").And.NotContain("Remove or change");
        run.Render.Should().BeNull();
    }

    [Fact]
    public async Task Voice_mix_a_line_spoken_in_a_project_voice_is_registered_under_it_and_kept_with_that_voice()
    {
        // Given a line the Voiceover step recorded in a project voice the project may speak
        Guid voiceX = Guid.Parse("cccccccc-0000-4000-8000-0000000000aa");
        List<string> uploaded = [];

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            VoiceMixArtifact(), VoiceMixDecision(), VoiceMixOutput(2.0, 3.0, voiceX.ToString("D")), VoiceMixConfig(VoiceoverMode.DuckDialogue),
            uploadedLineNames: uploaded,
            seedRunDatabase: (db, context) => db.ProjectVoices.Add(new ProjectVoice
            {
                Id = voiceX,
                ProjectId = context.Execution.ProjectId,
                Name = "Voice X",
                Source = ProjectVoiceSource.Library,
                RemoteVoiceId = "vendor-voice-1"
            }));

        // Then the line is filed under that voice's folder and the kept line names that voice, not the library
        VoiceFamilyRenderCompleted(run);
        uploaded.Where(u => !u.EndsWith("-edl.json", StringComparison.Ordinal)).Should().ContainSingle().Which.Should().Contain($"voice-lines/{voiceX:D}/");
        run.PlanOutput.GetProperty("voiceMix").GetProperty("lines")[0].GetProperty("voice").GetString().Should().Be(voiceX.ToString("D"));
    }
}
