#nullable enable
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using System;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static void AssertMusicRendered(PlanToRenderRun run)
    {
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
    }

    [Fact]
    public async Task Render_port_music_is_the_last_audio_input_mixed_with_the_dialogue_branch()
    {
        // Given a kept shot and a planned music track
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync();

        // Then the program mix reads the source and the music as two inputs and mixes them without normalising
        AssertMusicRendered(run);
        AudioMixInputCount(run).Should().Be(2, "the source input plus the music input");
        string graph = AudioMixGraph(run);
        graph.Should().Contain("[0:a]");
        graph.Should().Contain("[1:a]atrim=");
        graph.Should().Contain("amix=inputs=2:normalize=0");
        run.PlanOutput.GetProperty("music").GetProperty("applied").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Render_port_a_music_track_named_by_config_alone_reaches_the_render()
    {
        // Given a kept shot and a music track the config names by project file id, with no music plan
        VideoAnalysisArtifact artifact = WithMusicRegisteredAsProjectFile(BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]));
        StepExecutionContext context = CreateMusicContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPortAsync(artifact, context, workspace);

        // Then the plan reports the music applied and the render's program mix plays it as a second input
        AssertMusicRendered(run);
        run.PlanOutput.GetProperty("music").GetProperty("applied").GetBoolean().Should().BeTrue();
        AudioMixInputCount(run).Should().Be(2, "the source input plus the music input");
        AudioMixGraph(run).Should().Contain("amix=inputs=2:normalize=0");
    }

    [Fact]
    public async Task Render_port_MuteSourceAudio_drops_the_clips_own_sound_and_plays_the_music_alone()
    {
        // Given a source with sound, music planned, and the author asking for a music-only program
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(cfg => cfg with { MuteSourceAudio = true });

        // Then the program mix reads only the music, nothing is mixed, and the plan says the sound was muted
        AssertMusicRendered(run);
        AudioMixInputCount(run).Should().Be(1, "only the music is read");
        AudioMixGraph(run).Should().NotContain("amix");
        var music = run.PlanOutput.GetProperty("music");
        music.GetProperty("duckBasis").GetString().Should().Be("no_dialogue_audio");
        music.GetProperty("bedDbfs").GetInt32().Should().Be(ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.SoleSoundtrackMusicDb);
        music.GetProperty("bedBasis").GetString().Should().Be("sole_soundtrack");
        run.PlanOutput.GetProperty("audio").GetProperty("reason").GetString().Should().Be("source_audio_muted");
    }

    [Fact]
    public async Task Render_port_music_that_is_the_whole_soundtrack_goes_through_a_peak_limiter()
    {
        // Given music that is the only sound in the program
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(cfg => cfg with { MuteSourceAudio = true });

        // Then the program mix limits its peaks
        AssertMusicRendered(run);
        AudioMixGraph(run).Should().Contain(MusicMixFilterBuilder.SoleSoundtrackLimiter);
    }

    [Fact]
    public async Task Render_port_MusicGainDb_zero_passes_the_track_through_at_unity_with_no_clamp_and_no_limiter()
    {
        // Given a music-only program with the music gain set to 0 dB
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(cfg => cfg with { MuteSourceAudio = true, MusicGainDb = 0 });

        // Then the plan reports the absolute 0 dB gain and the program mix applies no limiter
        AssertMusicRendered(run);
        var music = run.PlanOutput.GetProperty("music");
        music.GetProperty("bedDbfs").GetDouble().Should().Be(0);
        music.GetProperty("bedBasis").GetString().Should().Be("absolute");
        music.GetProperty("gain").GetProperty("gainDb").GetDouble().Should().Be(0);
        music.GetProperty("gain").GetProperty("source").GetString().Should().Be("absolute");
        AudioMixGraph(run).Should().NotContain(MusicMixFilterBuilder.SoleSoundtrackLimiter);
    }

    [Fact]
    public async Task Render_port_LoudnessTarget_reaches_the_run_timeline_and_the_render_measures_against_that_target()
    {
        // Given a Social loudness target
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, BuildDecisionJson(("s0", "s0", "keep")), cfg => cfg with { LoudnessTarget = ProgramLoudness.Social });

        // Then the run timeline carries the Social target and the render measures loudness at -14 LUFS
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        run.Document!.Settings.Program!.Loudness.Should().Be("social");
        run.FfmpegCalls.SelectMany(a => a).Should().Contain(a => a.Contains("loudnorm=I=-14"));
    }

    [Fact]
    public async Task Render_port_LoudnessTarget_adds_a_sentence_saying_what_was_done_or_why_not()
    {
        // Given a Social loudness target
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);

        // When the plan runs
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, BuildDecisionJson(("s0", "s0", "keep")), cfg => cfg with { LoudnessTarget = ProgramLoudness.Social });

        // Then the plan output explains the target
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        var loudness = run.PlanOutput.GetProperty("loudness");
        loudness.GetProperty("target").GetString().Should().Be("Social");
        loudness.GetProperty("explanation").GetString().Should().StartWith("The Social target of -14 LUFS");
    }

    [Theory]
    [InlineData(GeneratedAudioMode.Auto, "dialogue", "ducked", 2)]
    [InlineData(GeneratedAudioMode.Keep, "ambience", "no_dialogue_audio", 2)]
    [InlineData(GeneratedAudioMode.Mute, "muted", "no_dialogue_audio", 1)]
    public async Task Render_port_GeneratedClipAudio_decides_whether_a_generated_plates_sound_ducks_the_music_and_is_reported(
        GeneratedAudioMode mode, string audio, string duckBasis, int audioInputs)
    {
        // Given a generated plate as the only source and music planned
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(cfg => cfg with { GeneratedClipAudio = mode }, artifactShape: GeneratedPlateSource);

        // Then the plan reports the plate's audio and the duck basis, and the program mix reads the plate's sound unless it is muted
        AssertMusicRendered(run);
        var report = run.PlanOutput.GetProperty("audio").GetProperty("generatedSources")[0];
        report.GetProperty("sourceIndex").GetInt32().Should().Be(0);
        report.GetProperty("audio").GetString().Should().Be(audio);
        string basis = run.PlanOutput.GetProperty("music").GetProperty("duckBasis").GetString()!;
        if (duckBasis == "ducked") basis.Should().NotBe("no_dialogue_audio");
        else basis.Should().Be(duckBasis);
        AudioMixInputCount(run).Should().Be(audioInputs, "Mute drops the plate's sound; Keep leaves it playing as ambience");
    }

    [Theory]
    [InlineData(GeneratedAudioMode.Keep, "intensity", -20, false)]
    [InlineData(GeneratedAudioMode.Mute, "sole_soundtrack", ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.SoleSoundtrackMusicDb, true)]
    public async Task Render_port_GeneratedClipAudio_Keep_leaves_the_music_at_its_bed_gain_alongside_the_plates_sound_not_as_the_sole_soundtrack(
        GeneratedAudioMode mode, string basis, int bedDb, bool limited)
    {
        // Given a generated plate as the only source and music planned
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(cfg => cfg with { GeneratedClipAudio = mode }, artifactShape: GeneratedPlateSource);

        // Then the music's bed basis and gain follow the mode, and only a sole soundtrack is limited
        AssertMusicRendered(run);
        var music = run.PlanOutput.GetProperty("music");
        music.GetProperty("bedBasis").GetString().Should().Be(basis);
        music.GetProperty("gain").GetProperty("gainDb").GetDouble().Should().Be(bedDb);
        AudioMixGraph(run).Contains("alimiter").Should().Be(limited, "the sole-soundtrack limiter belongs to music that is the only sound, not to a bed under the plate's own audio");
    }

    [Fact]
    public async Task Render_port_source_with_no_audio_stream_and_music_uses_the_music_track_alone_as_output_audio()
    {
        // Given a source with no audio stream and music planned
        using PlanToRenderHarness harness = new() { ArgvProbe = SilentSourceProbe };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(
            configureMediaProbe: probe => probe
                .Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.Is<string>(path => !path.Contains("music")), It.IsAny<System.Threading.CancellationToken>()))
                .ReturnsAsync(SilentSourceProbe),
            harness: harness);

        // Then the music is the whole program audio: no dialogue branch, no mix, a flat bed, and the plan says there was nothing to duck against
        AssertMusicRendered(run);
        AudioMixGraph(run).Should().NotContain("amix", "amix only makes sense when mixing two real inputs");
        var music = run.PlanOutput.GetProperty("music");
        music.GetProperty("duckBasis").GetString().Should().Be("no_dialogue_audio");
        music.GetProperty("bedDbfs").GetInt32().Should().Be(music.GetProperty("duckedDbfs").GetInt32(), "with nothing to duck against, the bed level must stay flat rather than sitting ducked");
        var headroom = music.GetProperty("dialogueHeadroom");
        headroom.GetProperty("applicable").GetBoolean().Should().BeFalse();
        headroom.GetProperty("reason").GetString().Should().Be("no_dialogue_audio_in_output");
    }

    [Fact]
    public async Task Render_port_LoopToFit_with_a_track_shorter_than_the_edit_loops_and_trims_to_the_edit_length()
    {
        // Given a 10 s edit and a 4 s track planned to loop to fit
        using PlanToRenderHarness harness = new() { ArgvProbe = ShortSourceProbe };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(configureMediaProbe: ProbeShortMusic, fit: "LoopToFit", harness: harness);

        // Then the plan reports three loops to 10 s, and the render repeats the track and trims to the edit length
        AssertMusicRendered(run);
        var music = run.PlanOutput.GetProperty("music");
        music.GetProperty("fit").GetString().Should().Be("LoopToFit");
        music.GetProperty("loops").GetInt32().Should().Be(3);
        music.GetProperty("playEndSec").GetDouble().Should().BeApproximately(10.0, 0.01);
        bool repeats = AudioMixCall(run).Contains("-stream_loop") || AudioMixGraph(run).Contains("aloop")
            || TrackClips(run, TrackKind.Audio).Count(c => c.Name.Contains("usic", StringComparison.OrdinalIgnoreCase)) >= 3;
        repeats.Should().BeTrue("a 4 s track under a 10 s edit must be repeated by the render, not played once and left silent");
        AudioMixGraph(run).Should().Contain("atrim=duration=10");
    }

    [Fact]
    public async Task Render_port_PlayOnce_with_a_track_shorter_than_the_edit_never_loops_and_trims_to_the_track_length()
    {
        // Given a 10 s edit and a 4 s track planned to play once
        using PlanToRenderHarness harness = new() { ArgvProbe = ShortSourceProbe };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderMusicPlanAsync(configureMediaProbe: ProbeShortMusic, fit: "PlayOnce", harness: harness);

        // Then the plan reports it ends at 4 s, and the render never loops and trims the track to its own length
        AssertMusicRendered(run);
        var music = run.PlanOutput.GetProperty("music");
        music.GetProperty("fit").GetString().Should().Be("PlayOnce");
        music.GetProperty("playEndSec").GetDouble().Should().BeApproximately(4.0, 0.01);
        AudioMixCall(run).Should().NotContain("-stream_loop");
        AudioMixGraph(run).Should().NotContain("aloop");
        AudioMixGraph(run).Should().Contain("[1:a]atrim=duration=4");
    }

    private static readonly MediaProbeResult ShortSourceProbe = new(4, 30, 1, 1920, 1080, "h264", "aac", 48000);

    private static void ProbeShortMusic(Mock<IMediaProbe> probe) =>
        probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.Is<string>(path => path.Contains("music")), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(4, 30, 1, 0, 0, null, "mp3", 44100));

    [Fact]
    public async Task Render_port_GeneratedClipAudio_Mute_in_a_film_mixing_a_generated_plate_with_ordinary_clips_mutes_only_the_plate()
    {
        // Given an ordinary clip with sound and a generated plate with sound, cut together under GeneratedClipAudio Mute
        Guid filmFile = Guid.NewGuid(), plateFile = Guid.NewGuid();
        VideoAnalysisMedia media = new(5.0, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 5.0), ("s1", 0.0, 5.0)], offeredIds: ["s0", "s1"]) with
        {
            Shots = [new VideoAnalysisShot("s0", 0, 5, SourceIndex: 0), new VideoAnalysisShot("s1", 0, 5, SourceIndex: 1)],
            Sources =
            [
                new VideoAnalysisSourceInfo(0, "projects/p/userFiles/film.mp4", media, ProjectFileId: filmFile),
                new VideoAnalysisSourceInfo(1, "projects/p/agentFiles/generated/e/step-3-v1.mp4", media, ProjectFileId: plateFile, ClipId: "v1")
            ]
        };
        StepExecutionContext context = CreateContext(artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep")), out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { GeneratedClipAudio = GeneratedAudioMode.Mute });

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPortAsync(artifact, context, workspace);

        // Then the plate is reported muted, and the run timeline carries the ordinary clip's sound and none of the plate's
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.PlanOutput.GetProperty("audio").GetProperty("generatedSources")[0].GetProperty("audio").GetString().Should().Be("muted");
        Guid?[] heard = [.. run.Document!.Tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Items).OfType<MediaClip>().Select(c => c.AssetRef.ProjectFileId)];
        heard.Should().Contain(filmFile, "the ordinary clip keeps its own sound");
        heard.Should().NotContain(plateFile, "Mute silences only the generated plate");
    }

    private static VideoAnalysisArtifact GeneratedPlateSource(VideoAnalysisArtifact artifact) =>
        artifact with
        {
            Sources = [new VideoAnalysisSourceInfo(0, "projects/p/agentFiles/generated/e/step-3-v1.mp4", artifact.Media, ProjectFileId: System.Guid.NewGuid(), ClipId: "v1")]
        };
}
