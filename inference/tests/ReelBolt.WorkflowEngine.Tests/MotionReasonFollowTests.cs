using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Follow;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S47: a motion reason really drives the move: follow a cursor or subject, land on a word, and an event must justify motion.</summary>
public class MotionReasonFollowTests
{
    private static readonly VideoAnalysisMedia Wide = new(10, 30, 1, 1920, 1080);
    private static readonly VideoAnalysisMedia Vertical = new(10, 30, 1, 1080, 1920);

    private static VideoCompileStepConfig Config(IReadOnlyList<FollowSubjectRequest>? follow = null, IReadOnlyList<EventMoveRequest>? moves = null) =>
        new(1, new ExtractInputRef(ExtractInputSource.Previous), 1, FollowSubject: follow, EventMoves: moves);

    private static VideoAnalysisArtifact Artifact(IReadOnlyList<VideoCursorTrack>? cursors = null, IReadOnlyList<VideoAnalysisWord>? words = null) => new(
        Version: 2, Media: Wide, Shots: [new VideoAnalysisShot("s0", 0, 10)], SilenceSpans: [], Segments: [], Words: words ?? [],
        OfferedIds: ["s0"], Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        CursorTracks: cursors);

    private static VideoCursorTrack Cursor(double x0, double x1) =>
        new("u0", 0, 0, 9, Enumerable.Range(0, 19).Select(i => new VideoCursorPoint(i * 0.5, x0 + (x1 - x0) * i / 18.0, 0.5)).ToList());

    [Fact]
    public void Cursor_follow_keyframes_track_a_moving_cursor_and_a_still_cursor_does_not_pan()
    {
        FollowSubjectExpansion moving = FollowSubjectExpander.Expand(Config([new FollowSubjectRequest("u0", 0, 0, 9)]), Artifact([Cursor(0.2, 0.8)]), _ => Wide, Vertical, _ => true);
        moving.ErrorCode.Should().BeNull();
        moving.Report.Single().Applied.Should().BeTrue();
        double[] xs = moving.Reframes.SelectMany(r => r.Keyframes).Select(k => k.CenterX).ToArray();
        xs.Should().HaveCountGreaterThan(3);
        xs[^1].Should().BeGreaterThan(xs[0] + 0.1, "the crop travels with the cursor to the right");
        xs.Zip(xs.Skip(1), (a, b) => b - a).Should().OnlyContain(d => d >= -1e-6, "the crop never moves against the cursor");

        FollowSubjectExpansion still = FollowSubjectExpander.Expand(Config([new FollowSubjectRequest("u0", 0, 0, 9)]), Artifact([Cursor(0.5, 0.5)]), _ => Wide, Vertical, _ => true);
        still.Reframes.SelectMany(r => r.Keyframes).Select(k => k.CenterX).Distinct().Count().Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public void A_cursor_id_with_no_track_is_not_followed()
    {
        FollowSubjectExpansion e = FollowSubjectExpander.Expand(Config([new FollowSubjectRequest("u0", 0, 0, 9)]), Artifact(), _ => Wide, Vertical, _ => true);
        e.Reframes.Should().BeEmpty();
        e.Report.Where(r => r.Applied).Should().BeEmpty();
    }

    [Fact]
    public void An_emphasis_move_lands_on_the_named_words_frame_not_on_an_event()
    {
        var words = new[] { new VideoAnalysisWord("w2", 1.0, 1.3, "so"), new VideoAnalysisWord("w3", 4.2, 4.6, "never") };
        EventMoveExpansion e = EventMoveExpander.Expand(
            Config(moves: [new EventMoveRequest(string.Empty, EventMoveKind.PunchIn, WordId: "w3")]), Artifact(words: words), [(0, 0, 10)]);

        VideoReframe r = e.Reframes.Single();
        r.StartSec.Should().Be(4.2);
        int frame = (int)Math.Round(r.StartSec * 30);
        frame.Should().Be(MotionReasons.EmphasisFrame(words, "w3", 30)!.Value);
        r.Keyframes[0].CenterX.Should().Be(0.5);

        EventMoveExpander.Expand(Config(moves: [new EventMoveRequest(string.Empty, EventMoveKind.PunchIn, WordId: "w9")]), Artifact(words: words), [(0, 0, 10)])
            .Report.Single().Applied.Should().BeFalse();
        EventMoveExpander.Expand(Config(moves: [new EventMoveRequest(string.Empty, EventMoveKind.PunchIn, WordId: "w3")]), Artifact(words: words), [(0, 0, 3)])
            .Report.Single().Reason.Should().Be(EventMoveExpander.CutAwayReason);
    }

    private static MotionCue Cue(string kind, string reference, string action = "PushIn", string eventId = "") =>
        new() { EventId = eventId, Action = action, ReasonKind = kind, ReasonRef = reference, Reason = "r" };

    private static readonly MotionReasonContext Ctx = new(["e0"], ["r0", "g1"], ["u0"], ["w3"], ["e0"]);

    [Fact]
    public void The_translator_turns_follow_cues_into_follow_entries_and_emphasis_into_a_word_move()
    {
        var plan = new MotionPlanOutput { Cues = [Cue("followSubject", "g1"), Cue("followCursor", "u0"), Cue("emphasis", "w3", "PunchIn"), Cue("followCursor", "u0")] };
        MotionTranslation t = MotionPlanTranslator.Translate(plan, ["e0"], Config(), false, Ctx);

        t.Follows!.Select(f => f.TrackId).Should().Equal("g1", "u0");
        t.Moves.Should().ContainSingle().Which.WordId.Should().Be("w3");
        t.Report.Select(r => r.Reason).Should().Equal(null, null, null, MotionPlanTranslator.DuplicateReason);
    }

    [Fact]
    public void Speed_flash_and_graphic_need_an_event_reason()
    {
        var plan = new MotionPlanOutput { Cues = [Cue("followSubject", "r0", "SlowMo"), Cue("emphasis", "w3", "Flash"), Cue("followCursor", "u0", "Graphic")] };
        MotionPlanTranslator.Translate(plan, ["e0"], Config(), true, Ctx).Report.Should().OnlyContain(r => !r.Applied && r.Reason == MotionPlanTranslator.UnknownActionReason);
    }

    [Theory]
    [InlineData("Hit", 0.5, null, true)]
    [InlineData("Flash", 0.5, "footage", true)]
    [InlineData("Hit", 0.1, null, false)]
    [InlineData("Flash", 0.1, "footage", false)]
    [InlineData("Appear", 0.9, "graphic", true)]
    [InlineData("TextIn", 0.9, "text", true)]
    [InlineData("Appear", 0.3, "graphic", false)]
    [InlineData("TextIn", 0.5, "text", false)]
    [InlineData("CaptionTick", 0.95, "text", false)]
    [InlineData("MoveStart", 0.95, "footage", false)]
    [InlineData("CameraMoveStart", 0.9, "footage", false)]
    [InlineData("Transition", 0.9, null, true)]
    public void An_event_reason_counts_only_for_an_impact_or_a_strong_non_footage_moment(string type, double strength, string? kind, bool justifies)
    {
        var e = new VideoAnalysisRenderEvent("e0", "event", "event", 30, 1.0, 0, null, type, "Pixels", strength, null, null, null, null, null, kind);
        MotionReasons.EventJustifiesMotion(e).Should().Be(justifies);

        var plan = new MotionPlanOutput { Cues = [Cue("event", "", "PunchIn", "e0")] };
        MotionTranslation t = MotionPlanTranslator.Translate(plan, ["e0"], Config(), false,
            new MotionReasonContext(["e0"], [], [], [], MotionReasonContext.JustifyingFrom([e])));
        t.Moves.Count.Should().Be(justifies ? 1 : 0);
        if (!justifies)
            t.Report.Single().Reason.Should().Be(MotionReasons.WithoutReasonCode);
    }

    [Fact]
    public void A_talking_head_with_moving_face_and_hands_yields_no_cursor_track()
    {
        const int w = 32, h = 18, frames = 60;
        var px = new byte[w * h * frames];
        for (int f = 0; f < frames; f++)
        {
            // A face (5x6 cells) swaying by a cell, and a hand (3x3 cells) sweeping across: far more than a pointer.
            int fx = 12 + (f % 4 < 2 ? 0 : 1);
            for (int y = 3; y < 9; y++)
                for (int x = fx; x < fx + 5; x++)
                    px[f * w * h + y * w + x] = (byte)(120 + (f % 2) * 90);
            int hx = 2 + f % 20;
            for (int y = 11; y < 14; y++)
                for (int x = hx; x < hx + 3; x++)
                    px[f * w * h + y * w + x] = (byte)(200 - (f % 3) * 80);
        }

        var samples = CursorMotionSampler.Sample(px, frames, w, h, 30);
        CursorTrackDeriver.Derive(samples).Should().BeEmpty("a face and hands are not a pointer");
    }
}
