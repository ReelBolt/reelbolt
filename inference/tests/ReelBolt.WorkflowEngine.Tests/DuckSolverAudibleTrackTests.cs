#nullable enable
using System;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>#1726: the duck solver hears a voice-over track only when the mix does (enabled, not muted, not silenced by a solo).</summary>
public sealed class DuckSolverAudibleTrackTests
{
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);

    private static MediaClip Clip(long from, long to) => new(Guid.NewGuid(), "v", from, to, AssetA, 0);

    private static Track Audio(string name, bool enabled, bool mute, bool solo, params MediaClip[] clips) =>
        new(Guid.NewGuid(), TrackKind.Audio, name, null, 48, false, enabled, mute, solo, null, clips);

    private static EditTimeline Doc(params Track[] tracks) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "d",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0,
                new ProgramIntent(VoiceOverMode: "duckDialogue")),
            tracks, []);

    private static Track Dialogue() => Audio("A1", enabled: true, mute: false, solo: false, Clip(0, 240));

    private static Keyframed<double>? DialogDuck(EditTimeline solved) =>
        solved.Tracks.Single(t => t.Name == "A1").Duck;

    [Fact]
    public void A_muted_voice_track_ducks_nothing_and_is_not_counted_as_heard()
    {
        DuckSolver.Solution solved = DuckSolver.Solve(Doc(Dialogue(), Audio("Voice", true, mute: true, solo: false, Clip(60, 120))));

        DialogDuck(solved.Document).Should().BeNull("a muted voice line is never heard, so it never lowers the dialogue");
        solved.UncoveredWindows.Should().Be(0);
    }

    [Fact]
    public void A_disabled_voice_track_ducks_nothing()
    {
        DuckSolver.Solution solved = DuckSolver.Solve(Doc(Dialogue(), Audio("Voice", enabled: false, mute: false, solo: false, Clip(60, 120))));

        DialogDuck(solved.Document).Should().BeNull();
        solved.UncoveredWindows.Should().Be(0);
    }

    [Fact]
    public void A_soloed_other_track_silences_the_voice_so_it_ducks_nothing()
    {
        Track soloed = Audio("Sfx", enabled: true, mute: false, solo: true, Clip(0, 240));
        DuckSolver.Solution solved = DuckSolver.Solve(Doc(Dialogue(), soloed, Audio("Voice", true, mute: false, solo: false, Clip(60, 120))));

        DialogDuck(solved.Document).Should().BeNull("the mix silences a non-soloed voice track while another track is soloed");
        solved.UncoveredWindows.Should().Be(0);
    }

    [Fact]
    public void An_enabled_voice_with_no_mute_or_solo_still_ducks()
    {
        DuckSolver.Solution solved = DuckSolver.Solve(Doc(Dialogue(), Audio("Voice", true, mute: false, solo: false, Clip(60, 120))));

        DialogDuck(solved.Document).Should().NotBeNull("the unchanged audible case still derives its duck");
        solved.UncoveredWindows.Should().Be(0);
    }

    [Fact]
    public void A_soloed_voice_track_still_ducks()
    {
        DuckSolver.Solution solved = DuckSolver.Solve(Doc(Dialogue(), Audio("Voice", true, mute: false, solo: true, Clip(60, 120))));

        DialogDuck(solved.Document).Should().NotBeNull("a soloed voice track is heard, so it lowers the dialogue");
    }
}
