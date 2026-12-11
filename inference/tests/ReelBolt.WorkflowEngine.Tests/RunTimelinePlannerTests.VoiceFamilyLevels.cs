#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const int LevelsWidth = 320, LevelsHeight = 180, LevelsSeconds = 5;
    private const double LevelsFps = 30;

    private sealed record LevelsMedia(string Dir, string Film, string Voice, string Pickup);

    private static LevelsMedia MakeLevelsMedia(string dir) => new(
        dir,
        VoiceFamilyRealMedia.Film(Path.Combine(dir, "film.mp4"), LevelsWidth, LevelsHeight, LevelsSeconds, $"sine=frequency=440:sample_rate=48000:duration={LevelsSeconds}"),
        VoiceFamilyRealMedia.Sine(Path.Combine(dir, "voice.wav"), 880, 1.0),
        VoiceFamilyRealMedia.Sine(Path.Combine(dir, "pickup.wav"), 660, 0.6));

    private static string LevelsRealSource(LevelsMedia media, string key) =>
        key.Contains(VoiceFamilyDigest(VoiceFamilyLineKeyA), StringComparison.Ordinal) ? media.Voice
        : key.Contains(VoiceFamilyDigest(VoiceFamilyLineKeyB), StringComparison.Ordinal) ? media.Pickup
        : media.Film;

    private static async Task<PlanToRenderRun> RunLevelsAsync(LevelsMedia media, Action<PlanToRenderRun> inspect, bool placeLines = true)
    {
        VideoAnalysisMedia filmMedia = new(LevelsSeconds, 30, 1, LevelsWidth, LevelsHeight, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            LevelsSeconds, filmMedia, [new("s1", 0, LevelsSeconds)], [], [new VideoAnalysisSegment("t0", "s1", 3.0, 3.6, "pickup target")], [], ["s1", "t0"],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", filmMedia, ProjectFileId: Guid.NewGuid())]);
        string voiceover = VoiceFamilyOutputJson(placeLines ? [VoiceLine("L1", 1.0, 1.0, VoiceFamilyLineKeyA)] : []);
        string pickups = VoiceFamilyOutputJson(placeLines ? [VoiceLine("p1", 3.0, 0.6, VoiceFamilyLineKeyB, anchorId: "t0")] : []);
        return await RunVoiceFamilyAsync(
            artifact, BuildDecisionJson(("s1", "s1", "keep")), voiceover,
            c => c with
            {
                VoiceoverMode = VoiceoverMode.DuckDialogue,
                VoiceoverDuckDb = -12,
                VoiceoverDuckRampMs = 300,
                EnablePickups = true,
                PickupVoiceoverStepOrder = 5,
                Mode = RunTimelineMode.Reencode
            },
            realSource: key => LevelsRealSource(media, key),
            extraHistory: [new StepOutputHistoryEntry(5, "Voiceover", pickups)], inspect: inspect);
    }

    private sealed record Levels(double FilmAlone, double Ducked, double PickupAlone, double FilmAgain, double NarrationFirstFrames, double BeforeNarration, double Film, double Voice, double Pickup);

    private static async Task<Levels> MeasureLevelsAsync(bool placeLines = true)
    {
        using TempDir dir = new("voice-levels-");
        LevelsMedia media = MakeLevelsMedia(dir.Path);
        Levels? levels = null;
        PlanToRenderRun run = await RunLevelsAsync(media, r =>
        {
            if (r.Delivered is null) return;
            string d = r.Delivered;
            levels = new Levels(
                VoiceFamilyRealMedia.Mean(d, 0.2, 0.8), VoiceFamilyRealMedia.Mean(d, 1.4, 1.6), VoiceFamilyRealMedia.Mean(d, 3.28, 3.32),
                VoiceFamilyRealMedia.Mean(d, 4.2, 4.8), VoiceFamilyRealMedia.Mean(d, 1.0, 1.0 + (2 / LevelsFps)), VoiceFamilyRealMedia.Mean(d, 1.0 - (2 / LevelsFps), 1.0),
                VoiceFamilyRealMedia.Mean(media.Film, 0.2, 0.8), VoiceFamilyRealMedia.Mean(media.Voice, 0.4, 0.6), VoiceFamilyRealMedia.Mean(media.Pickup, 0.28, 0.32));
        }, placeLines);
        VoiceFamilyRenderCompleted(run);
        levels.Should().NotBeNull(run.Diagnostics);
        return levels!;
    }

    private const double ProgramMixGainDb = -3.0;

    [X264Fact]
    public async Task Voice_levels_the_lines_sit_in_the_mix_film_sound_ducked_voice_alone_under_a_pickup_and_the_edges()
    {
        // Given a film sound (440 Hz), a narration line (880 Hz) ducking it, and a pickup line (660 Hz) replacing the film sound
        // When the plan is rendered from its run timeline by real ffmpeg
        Levels l = await MeasureLevelsAsync();

        // Then the film sound is heard alone, the narration dominates its window, the pickup is heard alone, and the narration starts on its own first frames
        string numbers = l.ToString();
        l.FilmAlone.Should().BeApproximately(l.Film + ProgramMixGainDb, 1.5, numbers);
        l.FilmAgain.Should().BeApproximately(l.Film + ProgramMixGainDb, 1.5, numbers);
        l.Ducked.Should().BeApproximately(l.Voice + ProgramMixGainDb, 1.5, numbers);
        l.PickupAlone.Should().BeApproximately(l.Pickup + ProgramMixGainDb, 1.5, "under the pick-up only the voice is heard: " + numbers);
        l.PickupAlone.Should().BeGreaterThan(-20, numbers);
        l.NarrationFirstFrames.Should().BeApproximately(l.Voice + ProgramMixGainDb, 1.5, "the voice starts on its own frame: " + numbers);
        l.BeforeNarration.Should().BeApproximately(l.Film + ProgramMixGainDb, 1.5, "no voice sounds in the frames before the line: " + numbers);
    }

    [X264Fact]
    public async Task Voice_levels_a_plan_that_was_given_no_lines_has_no_voice_under_the_pickup()
    {
        // Given the same film with no narration and no pickup
        // When the plan is rendered from its run timeline by real ffmpeg
        Levels l = await MeasureLevelsAsync(placeLines: false);

        // Then the pickup window carries the film sound only
        l.PickupAlone.Should().BeApproximately(l.Film + ProgramMixGainDb, 1.5, l.ToString());
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir(string prefix) => Path = Directory.CreateTempSubdirectory(prefix).FullName;

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
