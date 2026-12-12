#nullable enable
using System;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>The voice lines and dialogue gate a timeline-edition compile keeps in its output, read back for every later fold.</summary>
public class VoiceMixKeptDataTests
{
    private static readonly Guid File = Guid.Parse("cccccccc-0000-4000-8000-000000000001");

    private static ResolvedVoiceoverLine Line(string id, double start, double dur) => new(id, File, "k", "p", start, dur);


    [Fact]
    public void A_compile_with_no_line_and_no_gate_keeps_nothing()
    {
        RunTimelinePlanner.BuildVoiceMix([], null).Should().BeNull();
        JsonObject output = [];
        RunTimelineVoiceMix.Write(output, new AnchorVoiceMix([], null));
        output.Should().BeEmpty();
    }

    [Fact]
    public void An_output_that_placed_lines_before_the_member_existed_is_missing_it()
    {
        RunTimelineVoiceMix.IsMissing("{\"voiceover\":{\"appliedLineCount\":2}}").Should().BeTrue();
        RunTimelineVoiceMix.IsMissing("{\"pickups\":{\"appliedLineCount\":1}}").Should().BeTrue();
        RunTimelineVoiceMix.IsMissing("{\"voiceover\":{\"appliedLineCount\":0}}").Should().BeFalse();
        RunTimelineVoiceMix.IsMissing("{}").Should().BeFalse();
        RunTimelineVoiceMix.IsMissing("{\"voiceover\":{\"appliedLineCount\":2},\"voiceMix\":{\"lines\":[]}}").Should().BeFalse();
    }

    [Fact]
    public void An_unreadable_or_malformed_member_is_not_trusted()
    {
        RunTimelineVoiceMix.Read("{\"voiceMix\":{\"lines\":[{\"lineId\":\"\",\"fileId\":\"" + File + "\",\"startSec\":1,\"durationSec\":1}]}}").Should().BeNull();
        RunTimelineVoiceMix.Read("{\"voiceMix\":{\"lines\":[],\"gate\":{\"mode\":\"x\",\"duckGainDb\":-6,\"rampMs\":10,\"duckWindows\":[{\"startSec\":3,\"endSec\":2}],\"muteWindows\":[]}}}").Should().BeNull();
        RunTimelineVoiceMix.Read("not json").Should().BeNull();
        RunTimelineVoiceMix.Read("{}").Should().BeNull();
    }


    [Fact]
    public void A_line_with_no_file_of_its_own_is_not_placeable_and_one_with_a_file_is()
    {
        VideoAnalysisMedia media = new(10, 30, 1, 320, 180, "h264", null);
        VideoAnalysisArtifact artifact = new(10, media, [new("s1", 0, 10)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: Guid.NewGuid())]);
        FootageAnchors anchors = new(artifact);
        anchors.SetVoiceMix(new AnchorVoiceMix([new AnchorVoiceLine("L1", Guid.Empty, 1, 2), new AnchorVoiceLine("pickup:p", File, 4, 1)], null));
        anchors.Asset(AudioTranslator.VoiceId("L1")).Should().BeNull("a line without a file is refused by the fold as a gone target");
        anchors.Asset(AudioTranslator.VoiceId("pickup:p"))!.Ref.ProjectFileId.Should().Be(File);
        anchors.Resolve(AudioTranslator.VoiceId("pickup:p")).Should().Be(new AnchorSpan(AnchorDomain.Program, 4, 5));
    }

    [Fact]
    public void Measured_the_timeline_delivery_ends_at_the_last_sound_with_no_held_picture()
    {
        // A cut of 2 s and a sound clip running to 3 s: the compile would hold the last picture to 3.25 s (narration tail 0.25 s).
        Guid film = Guid.NewGuid(), voice = Guid.NewGuid();
        AssetRef f = new(AssetRefKind.ProjectFile, film), v = new(AssetRefKind.ProjectFile, voice);
        Track Make(string name, TrackKind kind, long end, AssetRef r) =>
            new(Guid.NewGuid(), kind, name, null, 64, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), name, 0, end, r)]);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, null);
        EditTimeline doc = seed with { Tracks = [Make("V1", TrackKind.Video, 60, f), Make("Voice", TrackKind.Audio, 90, v)] };
        RenderPlan plan = SegmentPlanner.Plan(doc, null);
        plan.DurationFrames.Should().Be(90, "the delivery ends at the last sound, the compile's would end 0.25 s after it");
        plan.Regions.Where(r => r.StartFrame >= 60).SelectMany(r => r.Layers).Should().BeEmpty("nothing holds the last picture over the narration's end");
    }

    [Fact]
    public void The_compile_keeps_its_lines_and_its_exact_gate_and_they_read_back_unchanged()
    {
        DialogueGate gate = RunTimelinePlanner.BuildDialogueGate(
            System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>(
                "{\"voiceoverMode\":\"DuckDialogue\",\"voiceoverDuckDb\":-14,\"voiceoverDuckRampMs\":250}", ReelBolt.Shared.Editing.StoredCompileConfigReader.ConfigJson)!,
            [(1.2345678, 2.5), (2.5, 4.0)], [(6.0, 7.1234567)])!;
        AnchorVoiceMix? mix = RunTimelinePlanner.BuildVoiceMix([Line("L1", 1.2345678, 1.3), Line("pickup:p1", 6.0, 1.1)], gate);
        mix.Should().NotBeNull();
        JsonObject output = [];
        RunTimelineVoiceMix.Write(output, mix!);
        AnchorVoiceMix? back = RunTimelineVoiceMix.Read(output.ToJsonString());
        back!.Lines.Should().BeEquivalentTo(mix!.Lines);
        back.Gate!.Mode.Should().Be("DuckDialogue");
        back.Gate.DuckGainDb.Should().BeApproximately(-14, 1e-9);
        back.Gate.RampMs.Should().Be(250);
        back.Gate.DuckWindows.Should().Equal(new AnchorWindow(1.2345678, 4.0));
        back.Gate.MuteWindows.Should().Equal(new AnchorWindow(6.0, 7.1234567));
    }

    [Fact]
    public void A_pickup_alone_states_the_mix_and_a_default_compile_states_nothing()
    {
        TranslatorAuthor author = new(Guid.NewGuid());
        RunTimelineStepConfig pickups = System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>("{\"enablePickups\":true}", ReelBolt.Shared.Editing.StoredCompileConfigReader.ConfigJson)!;
        AudioParityTranslator.Translate(author, pickups, null).Actions.Should().ContainSingle(a => a.Kind == TimelineActionKind.SetVoiceoverMix)
            .Which.Words["mode"].Should().Be("overMusic");
        RunTimelineStepConfig plain = System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>("{}", ReelBolt.Shared.Editing.StoredCompileConfigReader.ConfigJson)!;
        AudioParityTranslator.Translate(author, plain, null).Actions.Should().BeEmpty();
    }
}
