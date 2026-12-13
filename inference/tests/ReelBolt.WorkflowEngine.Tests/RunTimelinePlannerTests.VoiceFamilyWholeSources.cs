#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Voiceover;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const double WholeSeconds = 6;
    private static readonly (string Id, double StartSec, double DurationSec, int Frequency)[] WholeLines = [("vo0", 0.2, 4.45, 880), ("vo1", 4.8, 0.8, 660)];

    private static VideoAnalysisArtifact WholeSourcesArtifact()
    {
        VideoAnalysisMedia media = new(WholeSeconds, 30, 1, 320, 180, "h264", "aac");
        return new VideoAnalysisArtifact(
            2, media, [new("s0", 0, WholeSeconds)], [], [], [], ["s0"], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: Guid.NewGuid())]);
    }

    private static string WholeSourcesVoiceover() => VoiceFamilyOutputJson(
        VoiceLine(WholeLines[0].Id, WholeLines[0].StartSec, WholeLines[0].DurationSec, VoiceFamilyLineKeyA),
        VoiceLine(WholeLines[1].Id, WholeLines[1].StartSec, WholeLines[1].DurationSec, VoiceFamilyLineKeyB));

    private static Func<RunTimelineStepConfig, RunTimelineStepConfig> WholeSourcesConfig() => c => c with
    {
        KeepWholeSources = true,
        MuteSourceAudio = true,
        Mode = RunTimelineMode.Reencode
    };

    [X264Fact]
    public async Task Voice_whole_sources_a_muted_whole_sources_plan_lays_every_line_at_its_second_and_films_the_picture_with_only_the_lines_audible()
    {
        // Given a whole 6s source with its sound muted and two spoken lines
        using TempDir dir = new("whole-");
        string source = VoiceFamilyRealMedia.Film(Path.Combine(dir.Path, "source.mp4"), 320, 180, WholeSeconds,
            $"sine=frequency=300:sample_rate=48000:duration={WholeSeconds},volume=0.25,pan=stereo|c0=c0|c1=0.6*c0");
        string line1 = VoiceFamilyRealMedia.Sine(Path.Combine(dir.Path, "line1.wav"), WholeLines[0].Frequency, WholeLines[0].DurationSec);
        string line2 = VoiceFamilyRealMedia.Sine(Path.Combine(dir.Path, "line2.wav"), WholeLines[1].Frequency, WholeLines[1].DurationSec);
        double[] levels = [];
        double line1Level = VoiceFamilyRealMedia.Mean(line1, 0.5, 1.5), line2Level = VoiceFamilyRealMedia.Mean(line2, 0.1, 0.6);

        // When the plan is rendered from its run timeline by real ffmpeg
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            WholeSourcesArtifact(), "{}", WholeSourcesVoiceover(), WholeSourcesConfig(),
            realSource: key => key.Contains(VoiceFamilyDigest(VoiceFamilyLineKeyA), StringComparison.Ordinal) ? line1
                : key.Contains(VoiceFamilyDigest(VoiceFamilyLineKeyB), StringComparison.Ordinal) ? line2 : source,
            inspect: r =>
            {
                if (r.Delivered is null) return;
                levels =
                [
                    VoiceFamilyRealMedia.Seconds(r.Delivered),
                    VoiceFamilyRealMedia.Mean(r.Delivered, 0.02, 0.15),
                    VoiceFamilyRealMedia.Mean(r.Delivered, 1.0, 2.0),
                    VoiceFamilyRealMedia.Mean(r.Delivered, 4.65, 4.75),
                    VoiceFamilyRealMedia.Mean(r.Delivered, 5.0, 5.5)
                ];
            });

        // Then every line is on the run timeline at its own output frame and the film is as long as the source with only the lines audible
        VoiceFamilyRenderCompleted(run);
        run.Document.Should().NotBeNull();
        Guid sourceFile = run.Document!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Select(c => c.AssetRef.ProjectFileId).First(id => id is not null)!.Value;
        MediaClip[] voice = [.. run.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>()
            .Where(c => c.AssetRef.ProjectFileId is { } id && id != sourceFile && c.AssetRef.Kind == AssetRefKind.ProjectFile && c.RecordIn >= 0 && c.RecordOut - c.RecordIn < 150)
            .OrderBy(c => c.RecordIn)];
        voice.Should().HaveCount(WholeLines.Length, "every spoken line is on the run timeline");
        for (int i = 0; i < WholeLines.Length; i++)
            voice[i].RecordIn.Should().Be((long)Math.Round(WholeLines[i].StartSec * 30), $"line {WholeLines[i].Id} starts at its own output second");

        levels.Should().NotBeEmpty(run.Diagnostics);
        levels[0].Should().BeApproximately(WholeSeconds, 0.1, "the film is as long as the source");
        levels[1].Should().BeLessThan(-50, "the source sound is muted and no line has started");
        levels[2].Should().BeApproximately(line1Level - 3.0, 1.5, "the first line is heard alone");
        levels[3].Should().BeLessThan(-50, "the gap between the lines is silent");
        levels[4].Should().BeApproximately(line2Level - 3.0, 1.5, "the second line is heard alone");
    }

    [Fact]
    public async Task Voice_whole_sources_lines_that_cannot_be_registered_refuse_by_name_and_place_no_empty_asset()
    {
        // Given a whole-sources plan whose spoken lines cannot be filed as project files
        VoiceFamilyRegistrar registrar = new(_ => new Dictionary<string, VoiceLineRegistration>(StringComparer.Ordinal));

        // When the plan runs
        PlanToRenderRun run = await RunVoiceFamilyAsync(WholeSourcesArtifact(), "{}", WholeSourcesVoiceover(), WholeSourcesConfig(), registrar: registrar);

        // Then it fails by name, nothing is rendered, and nothing the customer changed is blamed
        run.Plan.Status.Should().Be(StepStatus.Failed, run.Plan.Output + " " + run.Diagnostics);
        run.Plan.FailureCode.Should().Be(VoiceLineFiles.NoAudioFileCode);
        run.Plan.ErrorDetails.Should().Contain("Nothing you changed needs fixing").And.NotContain("Remove or change");
        run.Render.Should().BeNull();
    }
}
