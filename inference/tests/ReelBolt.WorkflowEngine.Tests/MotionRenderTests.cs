#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class MotionRenderTests
{
    private const string PlainFilmGraph =
        "color=c=black:s=1920x1080:r=30/1:d=10[base];[0:v]trim=duration=10,setpts=PTS-STARTPTS,fps=30/1,scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p[l0];[base][l0]overlay=eof_action=pass[v0];[v0]format=yuv420p[vout]";

    private static VideoAnalysisArtifact WithEvents(VideoAnalysisArtifact a, params (string Id, double Sec)[] events) => a with
    {
        Events = events.Select(e => new VideoAnalysisRenderEvent(e.Id, "event", "event", (int)Math.Round(e.Sec * 30), e.Sec, 0, null, "Flash", "local", 0.9, null)).ToList(),
        OfferedEventIds = events.Select(e => e.Id).ToList()
    };

    private static string MotionPlanJson(params (string Id, string Action, string Intensity)[] cues) => JsonSerializer.Serialize(new
    {
        cues = cues.Select(c => new { eventId = c.Id, action = c.Action, intensity = c.Intensity, length = "", colour = "", kind = "", text = "", reason = "stub", reasonKind = "event", reasonRef = "" }),
        planRationale = "stub"
    });

    private static FamilyRenderFixture MotionFixture(string planJson, bool enable = true, int? maxCues = null) =>
        new(WithEvents(ReelCompileFixture.SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
        {
            Voiceover = planJson,
            Config = c => c with
            {
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                EnableMotion = enable,
                MotionPlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: RunTimelineReelFeatureTests.VoiceoverStepOrder),
                MaxMotionCues = maxCues
            }
        };

    private static async Task<PlanToRenderRun> RenderAsync(FamilyRenderFixture fixture)
    {
        PlanToRenderRun run = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics + string.Join("\n", fixture.PlannerLog));
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        return run;
    }

    private static string VideoGraphs(PlanToRenderRun run) =>
        string.Join("\n", FamilyRenderFixture.Graphs(run).Where(g => !g.Contains("[aout]", StringComparison.Ordinal)));

    [Fact]
    public async Task Motion_plan_applies_through_the_primitives_and_renders_each_applied_cue()
    {
        // Given a plan of five cues, one at an unoffered event
        using FamilyRenderFixture on = MotionFixture(MotionPlanJson(("e0", "Flash", "Normal"), ("e1", "PunchIn", "Normal"), ("e1", "SlowMo", "Normal"), ("e2", "Flash", "Normal"), ("e8", "Shake", "Normal")));

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(on);

        // Then four apply and the render draws them
        JsonElement motion = run.PlanOutput.GetProperty("motion");
        motion.GetProperty("cuesApplied").GetArrayLength().Should().Be(4);
        motion.GetProperty("dropped").EnumerateArray().Select(d => d.GetProperty("reason").GetString()).Should().Equal("event_not_offered");
        run.PlanOutput.TryGetProperty("eventMoves", out _).Should().BeTrue();
        run.PlanOutput.TryGetProperty("speedRamps", out _).Should().BeTrue();
        run.PlanOutput.GetProperty("flashCues").GetProperty("dropped").EnumerateArray().Select(d => d.GetProperty("reason").GetString()).Should().Equal("anchor_cut_away");
        string video = VideoGraphs(run);
        video.Should().Contain("color=c=#FFFFFF").And.Contain("geq=");
        video.Should().MatchRegex("zoompan|crop=|scale=");
    }

    [Fact]
    public async Task With_motion_off_a_plan_renders_no_zoom_or_motion_filters()
    {
        // Given motion off and a plan configured
        using FamilyRenderFixture off = MotionFixture(MotionPlanJson(("e0", "Flash", "Normal"), ("e1", "PunchIn", "Normal"), ("e1", "SlowMo", "Normal")), enable: false);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(off);

        // Then the render draws the plain film
        string video = VideoGraphs(run);
        video.Should().NotContain("zoompan").And.NotContain("geq=").And.NotContain("crop=");
        video.Should().Be(PlainFilmGraph);
        run.PlanOutput.TryGetProperty("eventMoves", out _).Should().BeFalse();
        run.PlanOutput.TryGetProperty("speedRamps", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_plan_flash_renders_the_same_graph_as_the_hand_written_flash()
    {
        // Given a plan flash and a hand-written flash at one event
        using FamilyRenderFixture plan = MotionFixture(MotionPlanJson(("e0", "Flash", "Normal")));
        using FamilyRenderFixture hand = new(WithEvents(ReelCompileFixture.SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
        {
            Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, FlashCues = [new FlashCueRequest("e0")] }
        };

        // When both are planned and rendered
        PlanToRenderRun planned = await RenderAsync(plan);
        PlanToRenderRun written = await RenderAsync(hand);

        // Then the two renders draw the same graph
        VideoGraphs(planned).Should().Be(VideoGraphs(written)).And.Contain("color=c=#FFFFFF").And.Contain("geq=");
    }

    [Fact]
    public async Task Motion_off_renders_byte_identical_even_with_a_plan_configured()
    {
        // Given motion off with a plan, and a plain run
        using FamilyRenderFixture off = MotionFixture(MotionPlanJson(("e0", "Flash", "Strong"), ("e1", "PunchIn", "Strong")), enable: false);
        using FamilyRenderFixture plain = new(WithEvents(ReelCompileFixture.SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
        {
            Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 }
        };

        // When both are planned and rendered
        PlanToRenderRun offRun = await RenderAsync(off);
        PlanToRenderRun plainRun = await RenderAsync(plain);

        // Then the render graphs are identical
        VideoGraphs(offRun).Should().Be(VideoGraphs(plainRun));
        offRun.PlanOutput.TryGetProperty("motion", out _).Should().BeFalse();
        JsonSerializer.Serialize(new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1)).Should()
            .NotContain("EnableMotion").And.NotContain("MotionPlan").And.NotContain("MaxMotionCues");
    }

    [Fact]
    public async Task Hand_written_moves_ramps_and_flashes_render_without_reasons()
    {
        // Given a hand-written move, ramp and flash with motion off
        using FamilyRenderFixture hand = new(WithEvents(ReelCompileFixture.SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 6.5), ("e2", 12.0)))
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

        // When it is planned and rendered
        PlanToRenderRun run = await RenderAsync(hand);

        // Then all three are reported and the render draws the flash
        run.PlanOutput.GetProperty("eventMoves").GetProperty("movesApplied").GetArrayLength().Should().Be(1);
        run.PlanOutput.TryGetProperty("speedRamps", out _).Should().BeTrue();
        run.PlanOutput.TryGetProperty("flashCues", out _).Should().BeTrue();
        VideoGraphs(run).Should().Contain("color=c=#FFFFFF").And.Contain("geq=");
    }
}
