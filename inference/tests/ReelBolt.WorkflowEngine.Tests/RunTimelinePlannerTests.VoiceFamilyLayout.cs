#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using ReelBolt.WorkflowEngine.Services.Storage;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private sealed record LayoutRun(PlanToRenderRun Run, VoiceFamilyDelivered? Delivered);

    private static async Task<LayoutRun> RunLayoutAsync(
        string dir, string kind, ProgramLoudness target, int shotCount = 1, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null,
        string? voiceover = null, string? voiceFile = null, Action<PlanToRenderRun>? also = null)
    {
        string source = Path.Combine(dir, "source.mp4");
        if (!File.Exists(source)) VoiceFamilyDelivered.MakeSource(source, kind);
        VideoAnalysisMedia media = new(6, 30, 1, 320, 180, "h264", "aac", AudioChannels: VoiceFamilyDelivered.ChannelsOf(kind));
        double step = 6.0 / shotCount;
        VideoAnalysisShot[] shots = [.. Enumerable.Range(0, shotCount).Select(i => new VideoAnalysisShot($"s{i}", i * step, shotCount == 1 ? 6.0 : (i * step) + (step / 2)))];
        VideoAnalysisArtifact artifact = new(
            1, media, shots, [], [], [], [.. shots.Select(x => x.Id)], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: Guid.NewGuid())]);
        VoiceFamilyDelivered? delivered = null;
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            artifact, BuildDecisionJson([.. shots.Select(x => (x.Id, x.Id, "keep"))]), voiceover ?? VoiceFamilyOutputJson(),
            c => (configure ?? (x => x))(c with { Mode = RunTimelineMode.Reencode, LoudnessTarget = target, EnableVoiceover = voiceover is not null }),
            realSource: key => voiceFile is not null && key.Contains(VoiceFamilyDigest(VoiceFamilyLineKeyA), StringComparison.Ordinal) ? voiceFile : source,
            inspect: r =>
            {
                also?.Invoke(r);
                if (r.Delivered is not null) delivered = VoiceFamilyDelivered.Probe(r.Delivered);
            }, xfadeAvailable: true);
        return new LayoutRun(run, delivered);
    }

    [X264Theory]
    [InlineData("mono", ProgramLoudness.Off, 1, "mono")]
    [InlineData("mono", ProgramLoudness.Social, 1, "mono")]
    [InlineData("stereo", ProgramLoudness.Off, 2, "stereo")]
    [InlineData("stereo", ProgramLoudness.Social, 2, "stereo")]
    [InlineData("dualmono", ProgramLoudness.Off, 2, "stereo")]
    [InlineData("surround", ProgramLoudness.Off, 6, "5.1")]
    [InlineData("surround", ProgramLoudness.Social, 6, "5.1")]
    public async Task Voice_layout_the_render_delivers_the_source_layout_and_the_loudness_the_target_asks_for(string kind, ProgramLoudness target, int channels, string layout)
    {
        // Given a source of this channel layout
        using TempDir dir = new("layout-");

        // When the plan is rendered from its run timeline by real ffmpeg with this loudness target
        LayoutRun r = await RunLayoutAsync(dir.Path, kind, target);

        // Then the delivered film keeps the layout, and its loudness is the source's (Off) or the target's (Social, true peak under the ceiling)
        VoiceFamilyRenderCompleted(r.Run);
        VoiceFamilyDelivered delivered = r.Delivered!;
        VoiceFamilyDelivered original = VoiceFamilyDelivered.Probe(Path.Combine(dir.Path, "source.mp4"));
        string numbers = $"{kind}/{target}: delivered {delivered}; source {original}";
        delivered.Channels.Should().Be(channels, numbers);
        delivered.Layout.Should().Be(layout, numbers);
        if (target == ProgramLoudness.Off)
            delivered.Lufs.Should().BeApproximately(original.Lufs, 3.5, numbers);
        else
        {
            delivered.Lufs.Should().BeApproximately(-14.0, 0.5, numbers);
            delivered.TruePeak.Should().BeLessThanOrEqualTo(-1.5, numbers);
        }
    }

    private static string? PlannedLayout(PlanToRenderRun run) => RunTimelineProgramPlan.Read(run.Plan.Output)?.AudioLayout;

    [X264Fact]
    public async Task Voice_layout_a_mono_film_with_one_voice_over_line_is_stereo_in_the_plan_and_the_render()
    {
        // Given a mono film and one narration line
        using TempDir dir = new("layout-");
        string voice = VoiceFamilyRealMedia.Sine(Path.Combine(dir.Path, "voice.wav"), 880, 1.5);
        string voiceover = VoiceFamilyOutputJson(VoiceLine("L1", 1.0, 1.5, VoiceFamilyLineKeyA, "A line spoken over the film."));

        // When the plan is rendered from its run timeline by real ffmpeg
        LayoutRun r = await RunLayoutAsync(dir.Path, "mono", ProgramLoudness.Off, voiceover: voiceover, voiceFile: voice,
            configure: c => c with { VoiceoverMode = VoiceoverMode.DuckDialogue, TransitionPolicy = VideoTransitionPolicy.Off });

        // Then the plan carries no layout (stereo is the default) and the delivered film is stereo
        VoiceFamilyRenderCompleted(r.Run);
        PlannedLayout(r.Run).Should().BeNull("a spoken line mixed in is delivered as stereo, the default");
        r.Delivered!.Channels.Should().Be(2, r.Delivered.ToString());
        r.Delivered.Layout.Should().Be("stereo", r.Delivered.ToString());
    }

    [X264Fact]
    public async Task Voice_layout_a_mono_film_with_more_than_sixty_four_audio_only_seams_is_mono_in_the_plan_and_the_render()
    {
        // Given a mono film cut into 66 kept shots with audio-only seams
        using TempDir dir = new("layout-");

        // When the plan is rendered from its run timeline by real ffmpeg
        LayoutRun r = await RunLayoutAsync(dir.Path, "mono", ProgramLoudness.Off, shotCount: 66,
            configure: c => c with { TransitionPolicy = VideoTransitionPolicy.AudioOnly, MaxTransitionSegments = 200, MinSegmentMs = 20 });

        // Then the plan records mono and the delivered film is mono
        VoiceFamilyRenderCompleted(r.Run);
        PlannedLayout(r.Run).Should().Be(ProgramAudioLayout.Mono);
        r.Delivered!.Channels.Should().Be(1, r.Delivered.ToString());
        r.Delivered.Layout.Should().Be("mono", r.Delivered.ToString());
    }

    [X264Theory]
    [InlineData("mono", VideoTransitionPolicy.AudioOnly, 1, "mono")]
    [InlineData("mono", VideoTransitionPolicy.Auto, 2, "stereo")]
    [InlineData("surround", VideoTransitionPolicy.AudioOnly, 6, "5.1")]
    public async Task Voice_layout_a_film_with_seams_keeps_its_source_layout_in_the_plan_and_the_render(string kind, VideoTransitionPolicy policy, int channels, string word)
    {
        // Given a film cut into 10 shots with seams of this policy
        using TempDir dir = new("layout-");

        // When the plan is rendered from its run timeline by real ffmpeg
        LayoutRun r = await RunLayoutAsync(dir.Path, kind, ProgramLoudness.Off, shotCount: 10, configure: c => c with { TransitionPolicy = policy });

        // Then the plan words the layout (none for the stereo default) and the delivered film has it
        VoiceFamilyRenderCompleted(r.Run);
        (PlannedLayout(r.Run) ?? ProgramAudioLayout.Stereo).Should().Be(word, r.Delivered?.ToString());
        r.Delivered!.Channels.Should().Be(channels, r.Delivered.ToString());
        r.Delivered.Layout.Should().Be(word, r.Delivered.ToString());
    }

    [X264Fact]
    public async Task Voice_layout_a_mono_film_on_the_segmented_path_with_hard_cuts_plans_what_the_render_delivers()
    {
        // Given a mono film cut into 10 shots with hard cuts, on a vertical padded blurred canvas
        using TempDir dir = new("layout-");

        // When the plan is rendered from its run timeline by real ffmpeg
        LayoutRun r = await RunLayoutAsync(dir.Path, "mono", ProgramLoudness.Off, shotCount: 10,
            configure: c => c with { TransitionPolicy = VideoTransitionPolicy.Off, OutputFormat = VideoOutputFormat.Vertical, OutputFit = VideoOutputFit.Pad, CanvasFill = VideoCanvasFill.Blur });

        // Then the layout the plan words is the layout the render delivered
        VoiceFamilyRenderCompleted(r.Run);
        string word = r.Delivered!.Channels switch { 1 => "mono", 6 => "5.1", _ => "stereo" };
        (PlannedLayout(r.Run) ?? ProgramAudioLayout.Stereo).Should().Be(word, r.Delivered.ToString());
    }

    [X264Fact]
    public async Task Voice_layout_a_mono_film_with_a_music_bed_mixed_in_is_stereo_in_the_plan_and_the_render()
    {
        // Given a mono film and a stereo music bed the project holds
        using TempDir dir = new("layout-");
        string music = VoiceFamilyRealMedia.Sine(Path.Combine(dir.Path, "music.wav"), 880, 10, "volume=0.3,pan=stereo|c0=c0|c1=0.6*c0");
        Guid musicId = Guid.NewGuid();
        string musicKey = $"projects/{ProjectId:D}/userFiles/{musicId:D}.wav";
        string source = Path.Combine(dir.Path, "source.mp4");
        VoiceFamilyDelivered.MakeSource(source, "mono");
        VideoAnalysisMedia media = new(6, 30, 1, 320, 180, "h264", "aac", AudioChannels: 1);
        VideoAnalysisArtifact artifact = new(
            1, media, [new VideoAnalysisShot("s0", 0, 6)], [], [], [], ["s0"], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: Guid.NewGuid())]);
        VoiceFamilyDelivered? delivered = null;

        // When the plan is rendered from its run timeline by real ffmpeg
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), VoiceFamilyOutputJson(),
            c => c with { Mode = RunTimelineMode.Reencode, EnableVoiceover = false, EnableMusic = true, MusicTrackProjectFileId = musicId },
            realSource: key => key.Contains(musicId.ToString("D"), StringComparison.Ordinal) ? music : source,
            seedRunDatabase: (db, context) => db.ProjectFiles.Update(new ProjectFile
            {
                Id = musicId,
                ProjectId = context.Execution.ProjectId,
                OriginalFileName = "music.wav",
                StorageKey = musicKey,
                MimeType = "audio/wav",
                SizeBytes = new FileInfo(music).Length
            }),
            configureWorkspace: w =>
            {
                w.Setup(x => x.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(
                [
                    new ProjectWorkspaceFile(musicId, ProjectId, "music.wav", null, "userFiles", musicKey, "audio/wav", new FileInfo(music).Length, DateTime.UtcNow, null)
                ]);
                w.Setup(x => x.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), musicKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns<Guid, string, string, CancellationToken>((_, _, dest, _) =>
                    {
                        File.Copy(music, dest, overwrite: true);
                        return Task.CompletedTask;
                    });
            },
            inspect: r =>
            {
                if (r.Delivered is not null) delivered = VoiceFamilyDelivered.Probe(r.Delivered);
            });

        // Then the plan carries no layout and the delivered film is stereo
        VoiceFamilyRenderCompleted(run);
        PlannedLayout(run).Should().BeNull("a bed mixed in is delivered as stereo, the default");
        delivered.Should().NotBeNull(run.Diagnostics);
        delivered!.Layout.Should().Be("stereo", delivered.ToString());
    }
}
