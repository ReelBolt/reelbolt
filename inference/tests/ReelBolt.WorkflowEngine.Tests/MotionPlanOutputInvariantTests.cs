using System;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using ReelBolt.Shared.Data.OutputSchemas;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The rushcut invariant for the motion director (docs/design/video-events-analysis.md section 5): its output is
/// structurally incapable of expressing a time, a zoom factor, a speed multiplier or a coordinate. Every member is a string
/// (an offered event id or an enum word, or prose), so a numeric property added later fails here.
/// </summary>
public class MotionPlanOutputInvariantTests
{
    [Fact]
    public void Every_cue_property_is_a_string()
    {
        PropertyInfo[] nonString = typeof(MotionCue).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType != typeof(string)).ToArray();

        nonString.Should().BeEmpty("a MotionCue is ids and words only; found: " + string.Join(", ", nonString.Select(p => $"{p.PropertyType.Name} {p.Name}")));
    }

    [Fact]
    public void The_plan_has_only_cues_and_a_rationale()
    {
        typeof(MotionPlanOutput).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name)
            .Should().BeEquivalentTo(["Cues", "PlanRationale"]);
        typeof(MotionPlanOutput).GetProperty(nameof(MotionPlanOutput.Cues))!.PropertyType.Should().Be(typeof(System.Collections.Generic.List<MotionCue>));
    }

    [Fact]
    public void Cue_shape_is_pinned_so_it_never_silently_gains_a_property()
    {
        typeof(MotionCue).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name)
            .Should().BeEquivalentTo(["EventId", "Action", "Intensity", "Length", "Colour", "Kind", "Text", "Reason", "ReasonKind", "ReasonRef"]);
    }

    private static readonly ReelBolt.Shared.Workflows.MotionReasonContext Ctx = new(["e0"], ["r0", "g1"], ["u0"], ["w3"], ["e0"]);

    [Theory]
    [InlineData("event", "", true)]
    [InlineData("event", "e0", true)]
    [InlineData("event", "e5", false)]
    [InlineData("followSubject", "r0", true)]
    [InlineData("followSubject", "g1", true)]
    [InlineData("followSubject", "r9", false)]
    [InlineData("followCursor", "u0", true)]
    [InlineData("followCursor", "u1", false)]
    [InlineData("emphasis", "w3", true)]
    [InlineData("emphasis", "w4", false)]
    [InlineData("", "", false)]
    [InlineData("because", "e0", false)]
    public void Each_reason_kind_resolves_only_against_the_analysis(string kind, string reference, bool expected) =>
        ReelBolt.Shared.Workflows.MotionReasons.Resolves(kind, reference, "e0", Ctx).Should().Be(expected);

    [Fact]
    public void A_cue_without_a_reason_is_dropped_with_motion_without_reason()
    {
        var cfg = new ReelBolt.Shared.Workflows.VideoCompileStepConfig(1, new ReelBolt.Shared.Workflows.ExtractInputRef(ReelBolt.Shared.Workflows.ExtractInputSource.Previous), 1);
        var plan = new MotionPlanOutput
        {
            Cues =
            [
                new MotionCue { EventId = "e0", Action = "PunchIn" },
                new MotionCue { EventId = "e0", Action = "PushIn", ReasonKind = "emphasis", ReasonRef = "w3" },
                new MotionCue { EventId = "e0", Action = "PanLeft", ReasonKind = "followCursor", ReasonRef = "u7" }
            ]
        };
        var t = ReelBolt.WorkflowEngine.Services.Video.MotionPlanTranslator.Translate(plan, ["e0"], cfg, false, Ctx);
        t.Report.Select(r => (r.Applied, r.Reason)).Should().Equal((false, "motion_without_reason"), (true, (string?)null), (false, "motion_without_reason"));
        t.Moves.Should().ContainSingle();
    }

    [Fact]
    public void Cursor_follow_tracks_the_cursor_and_no_cursor_means_no_track()
    {
        var moving = Enumerable.Range(0, 20).Select(i => new ReelBolt.Shared.Workflows.Follow.CursorFrameSample(i / 10.0, 0.1 + i * 0.03, 0.5)).ToList();
        var pts = ReelBolt.Shared.Workflows.Follow.CursorTrackDeriver.Derive(moving);
        pts.Should().HaveCount(20);
        pts[^1].X.Should().BeApproximately(0.67, 1e-9);
        var track = new ReelBolt.Shared.Workflows.VideoCursorTrack("u0", 0, 0, 1.9, pts);
        var samples = ReelBolt.Shared.Workflows.Follow.CursorTrackDeriver.ToSubjectSamples(track);
        samples.Select(s => s.X + s.Width / 2).Last().Should().BeApproximately(0.67, 1e-9);

        var none = Enumerable.Range(0, 20).Select(i => new ReelBolt.Shared.Workflows.Follow.CursorFrameSample(i / 10.0, null, null)).ToList();
        ReelBolt.Shared.Workflows.Follow.CursorTrackDeriver.Derive(none).Should().BeEmpty();
        var still = Enumerable.Range(0, 20).Select(i => new ReelBolt.Shared.Workflows.Follow.CursorFrameSample(i / 10.0, 0.4, 0.4)).ToList();
        ReelBolt.Shared.Workflows.Follow.CursorTrackDeriver.Derive(still).Should().BeEmpty();
    }

    [Fact]
    public void Emphasis_lands_on_the_named_words_frame()
    {
        var words = new[]
        {
            new ReelBolt.Shared.Workflows.VideoAnalysisWord("w2", 1.0, 1.3, "so"),
            new ReelBolt.Shared.Workflows.VideoAnalysisWord("w3", 2.2, 2.6, "never")
        };
        ReelBolt.Shared.Workflows.MotionReasons.EmphasisFrame(words, "w3", 30).Should().Be(66);
        ReelBolt.Shared.Workflows.MotionReasons.EmphasisFrame(words, "w9", 30).Should().BeNull();
    }

    [Fact]
    public void Grid_sampler_finds_a_small_travelling_point_and_ignores_wide_change()
    {
        const int w = 32, h = 18, frames = 20;
        var px = new byte[w * h * frames];
        for (int f = 0; f < frames; f++)
        {
            int x = 3 + f, y = 9;
            px[f * w * h + y * w + x] = 255;
        }

        var samples = ReelBolt.Shared.Workflows.Follow.CursorMotionSampler.Sample(px, frames, w, h, 10);
        var pts = ReelBolt.Shared.Workflows.Follow.CursorTrackDeriver.Derive(samples);
        pts.Should().NotBeEmpty();
        pts[^1].X.Should().BeGreaterThan(pts[0].X);

        var wide = new byte[w * h * frames];
        for (int f = 0; f < frames; f++)
            for (int i = 0; i < w * h; i++) wide[f * w * h + i] = (byte)(f % 2 == 0 ? 0 : 200);
        ReelBolt.Shared.Workflows.Follow.CursorMotionSampler.Sample(wide, frames, w, h, 10).Should().BeEmpty();
    }
}
