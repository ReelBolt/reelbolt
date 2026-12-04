#nullable enable
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>EnableMotion + MotionPlan: a stub plan becomes the primitives' own lists; off is byte-identical.</summary>
public partial class VideoCompileNarrationAndFormatTests
{
    // The fixture serves one extra history entry (the Voiceover slot, step 3); the plan rides in it, which is all
    // ResolveDecisionJson needs. EnableVoiceover stays off, so nothing reads it as audio.
    private const int MotionPlanStepOrder = VoiceoverStepOrder;

    private static string MotionPlanJson(params (string Id, string Action, string Intensity)[] cues) => JsonSerializer.Serialize(new
    {
        cues = cues.Select(c => new { eventId = c.Id, action = c.Action, intensity = c.Intensity, length = "", colour = "", kind = "", text = "", reason = "stub", reasonKind = "event", reasonRef = "" }),
        planRationale = "stub"
    });

    private static CompileFixture MotionFixture(string planJson, bool enable = true, int? maxCues = null) =>
        new(WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
        {
            Voiceover = planJson,
            Config = c => c with
            {
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                EnableMotion = enable,
                MotionPlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: MotionPlanStepOrder),
                MaxMotionCues = maxCues
            }
        };

    [Fact]
    public async Task Motion_plan_applies_through_the_primitives_and_reports_each_cue()
    {
        var on = MotionFixture(MotionPlanJson(("e0", "Flash", "Normal"), ("e1", "PunchIn", "Normal"), ("e1", "SlowMo", "Normal"), ("e2", "Flash", "Normal"), ("e8", "Shake", "Normal")));

        StepExecutionResult result = await on.RunAsync(BuildDecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        JsonObject motion = on.Output!["motion"]!.AsObject();
        motion["cuesApplied"]!.AsArray().Should().HaveCount(4);
        motion["dropped"]!.AsArray().Select(d => d!["reason"]!.GetValue<string>()).Should().Equal("event_not_offered");
        on.Output.ContainsKey("eventMoves").Should().BeTrue();
        on.Output.ContainsKey("speedRamps").Should().BeTrue();
        on.Output!["flashCues"]!["dropped"]!.AsArray().Select(d => d!["reason"]!.GetValue<string>()).Should().Equal("anchor_cut_away");
        on.Edl!.ContainsKey("motion").Should().BeTrue();
    }

    private const string MotionOffGoldenGraph =
        "[0:v]fps=30/1:start_time=0,tpad=stop=-1:stop_mode=clone,trim=end=10.066667,select='gte(t,0)*lt(t,10)',setpts=N/FRAME_RATE/TB[vout];[0:a]aselect='gte(t,0)*lt(t,10)',asetpts=N/SR/TB[aout]";

    [Fact]
    public async Task Hand_written_moves_ramps_and_flashes_are_exempt_from_reasons()
    {
        var hand = new CompileFixture(WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
        {
            Config = c => c with
            {
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                EnableMotion = false,
                EventMoves = [new EventMoveRequest("e1")],
                SpeedRamps = [new SpeedRampRequest("e1", SpeedRampKind.SlowMo)],
                FlashCues = [new FlashCueRequest("e0")]
            }
        };

        (await hand.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

        hand.Output!["eventMoves"]!["movesApplied"]!.AsArray().Should().HaveCount(1);
        hand.Output.ContainsKey("speedRamps").Should().BeTrue();
        hand.Output.ContainsKey("flashCues").Should().BeTrue();
    }

    private static string FollowPlanJson(params (string Kind, string Ref, string Action)[] cues) => JsonSerializer.Serialize(new
    {
        cues = cues.Select(c => new { eventId = "", action = c.Action, intensity = "Normal", length = "", colour = "", kind = "", text = "", reason = "stub", reasonKind = c.Kind, reasonRef = c.Ref }),
        planRationale = "stub"
    });

    private static VideoAnalysisArtifact FollowArtifact(double cursorFrom, double cursorTo) => WithEvents(SingleSourceArtifact(10.0), ("e1", 6.5)) with
    {
        Words = [new VideoAnalysisWord("w0", 3.5, 3.9, "never")],
        CursorTracks = [new VideoCursorTrack("u0", 0, cursorFrom, cursorTo,
            Enumerable.Range(0, 19).Select(i => new VideoCursorPoint(cursorFrom + i * (cursorTo - cursorFrom) / 18.0, 0.2 + i * 0.03, 0.5)).ToList())],
        InsertRegions = [new VideoInsertRegionTrack("r0", "s0", 0, 3,
            Enumerable.Range(0, 7).Select(i => new VideoInsertQuadKeyframe(i * 0.5, 0.3 + i * 0.02, 0.4, 0.38 + i * 0.02, 0.4, 0.3 + i * 0.02, 0.5, 0.38 + i * 0.02, 0.5)).ToList(),
            0.2, 0.01, 1, "Moving", "none", 0, Method: "feature")]
    };

    [Fact]
    public async Task One_subject_follow_one_cursor_follow_and_one_emphasis_cue_all_apply_through_the_compile()
    {
        var fx = new CompileFixture(FollowArtifact(5.0, 9.0))
        {
            Voiceover = FollowPlanJson(("followSubject", "r0", "PushIn"), ("followCursor", "u0", "PushIn"), ("emphasis", "w0", "PunchIn")),
            Config = c => c with
            {
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                EnableMotion = true,
                MotionPlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: MotionPlanStepOrder)
            }
        };

        StepExecutionResult result = await fx.RunAsync(BuildDecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        fx.Output!["motion"]!["cuesApplied"]!.AsArray().Should().HaveCount(3);
        fx.Output["motion"]!["dropped"]!.AsArray().Should().BeEmpty();
        fx.Output["followSubject"]!.AsArray().Select(e => (e!["trackId"]!.GetValue<string>(), e["applied"]!.GetValue<bool>()))
            .Should().BeEquivalentTo([("r0", true), ("u0", true)]);
        fx.Output["eventMoves"]!["movesApplied"]!.AsArray().Should().HaveCount(1, fx.Output["eventMoves"]!.ToJsonString());
    }

    [Fact]
    public async Task A_hand_written_event_move_wins_over_an_agent_follow_on_the_same_stretch()
    {
        var fx = new CompileFixture(FollowArtifact(5.0, 9.0))
        {
            Voiceover = FollowPlanJson(("followCursor", "u0", "PushIn")),
            Config = c => c with
            {
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                EnableMotion = true,
                MotionPlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: MotionPlanStepOrder),
                EventMoves = [new EventMoveRequest("e1")]
            }
        };

        (await fx.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

        fx.Output!["eventMoves"]!["movesApplied"]!.AsArray().Should().HaveCount(1, "the author's move is kept");
        fx.Output["motion"]!["dropped"]!.AsArray().Select(d => d!["reason"]!.GetValue<string>()).Should().Equal("overlaps_author_move");
        fx.Output.ContainsKey("followSubject").Should().BeFalse();
    }

    [Fact]
    public async Task With_motion_off_a_plan_renders_no_zoom_or_motion_filters()
    {
        var off = MotionFixture(MotionPlanJson(("e0", "Flash", "Normal"), ("e1", "PunchIn", "Normal"), ("e1", "SlowMo", "Normal")), enable: false);

        (await off.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

        // Pinned byte for byte; captured with this fixture on master d6683c3e9 (before S47), so motion off is the pre-change graph.
        off.FilterGraph.Should().Be(MotionOffGoldenGraph);
        off.FilterGraph.Should().NotContain("zoompan").And.NotContain("drawbox").And.NotContain("crop=").And.NotContain("scale=");
        off.Output!.ContainsKey("eventMoves").Should().BeFalse();
        off.Output.ContainsKey("speedRamps").Should().BeFalse();
    }

    [Fact]
    public async Task A_plan_cue_without_a_reason_renders_no_motion()
    {
        string json = JsonSerializer.Serialize(new { cues = new[] { new { eventId = "e1", action = "PunchIn", intensity = "Normal", length = "", colour = "", kind = "", text = "", reason = "stub", reasonKind = "", reasonRef = "" } }, planRationale = "x" });
        var on = MotionFixture(json);

        (await on.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

        on.Output!["motion"]!["dropped"]!.AsArray().Select(d => d!["reason"]!.GetValue<string>()).Should().Equal("motion_without_reason");
        on.Output.ContainsKey("eventMoves").Should().BeFalse();
    }

    [Fact]
    public async Task A_plan_flash_renders_the_same_graph_as_the_hand_written_flash()
    {
        var plan = MotionFixture(MotionPlanJson(("e0", "Flash", "Normal")));
        var hand = new CompileFixture(WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
        {
            Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, FlashCues = [new FlashCueRequest("e0")] }
        };

        (await plan.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);
        (await hand.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

        plan.FilterGraph.Should().Be(hand.FilterGraph).And.Contain("drawbox");
    }

    [Fact]
    public async Task The_cue_cap_drops_later_cues_with_a_reason()
    {
        var on = MotionFixture(MotionPlanJson(("e0", "Flash", "Normal"), ("e1", "PunchIn", "Normal")), maxCues: 1);

        (await on.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

        JsonObject motion = on.Output!["motion"]!.AsObject();
        motion["cuesApplied"]!.AsArray().Should().HaveCount(1);
        motion["dropped"]!.AsArray().Single()!["reason"]!.GetValue<string>().Should().Be("max_motion_cues");
    }

    [Fact]
    public async Task Motion_off_is_byte_identical_even_with_a_plan_configured()
    {
        var off = MotionFixture(MotionPlanJson(("e0", "Flash", "Strong"), ("e1", "PunchIn", "Strong")), enable: false);
        var plain = new CompileFixture(WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
        {
            Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 }
        };

        (await off.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);
        (await plain.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

        off.FilterGraph.Should().Be(plain.FilterGraph);
        off.Output!.ContainsKey("motion").Should().BeFalse();
        string json = JsonSerializer.Serialize(new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1));
        json.Should().NotContain("EnableMotion").And.NotContain("MotionPlan").And.NotContain("MaxMotionCues");
    }

    [Fact]
    public async Task An_unreadable_plan_applies_nothing_and_says_why()
    {
        foreach ((string plan, string reason) in new[] { ("not json at all", "plan_unresolved"), ("{\"cues\": 5}", "plan_invalid_json") })
        {
            var on = MotionFixture(plan);

            (await on.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);

            on.Output!["motion"]!["reason"]!.GetValue<string>().Should().Be(reason);
        }
    }
}
