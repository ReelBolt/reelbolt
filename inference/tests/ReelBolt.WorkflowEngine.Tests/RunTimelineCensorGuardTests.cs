using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Privacy, the guard: a censoring compile states its windows and the picture placements it produced; a run timeline renders only when its head
/// plays EXACTLY those placements, and only then does the renderer get a <see cref="CensorClearance"/> (the one type only the guard can make).
/// </summary>
public class RunTimelineCensorGuardTests
{
    private const string Censoring = """{"version":1,"censorLabels":["face"]}""";
    private static readonly Guid SourceA = Guid.NewGuid(), SourceB = Guid.NewGuid();

    private static WorkflowStep Compile(string config = Censoring, int order = 3) =>
        new() { Id = Guid.NewGuid(), StepOrder = order, StepType = StepType.VideoCompile, VideoCompileConfigJson = config };

    private static EditTimelineSettings Settings => new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    /// <summary>Two hard-cut spans: source 0 for 2 s, then source 1 for 2 s; the censored stretch is 1.0 s to 3.0 s of the program.</summary>
    private static readonly CensorPlacement[] Placements =
    [
        new(0, 0, 2, 0, 2, 1, new AssetRef(AssetRefKind.ProjectFile, SourceA)),
        new(1, 5, 7, 2, 4, 1, new AssetRef(AssetRefKind.ProjectFile, SourceB))
    ];

    private static string Output(
        IEnumerable<CensorPlacement>? placements = null, int regions = 1, bool complete = true, string? sha = null, double fps = 30,
        params (int Source, double Start, double End)[] windows)
    {
        CensorPlacement[] list = [.. placements ?? Placements];
        (int, double, double)[] w = windows.Length > 0 ? windows : [(0, 1.0, 3.0)];
        return new JsonObject
        {
            ["censorRegions"] = regions,
            ["censorWindows"] = new JsonArray([.. w.Select(x => (JsonNode)new JsonObject { ["sourceIndex"] = x.Item1, ["startSec"] = x.Item2, ["endSec"] = x.Item3 })]),
            ["censorPlacements"] = RunTimelineCensorGuard.PlacementsNode(list),
            ["censorPlacementsSha256"] = sha ?? RunTimelineCensorGuard.PlacementsSha(list),
            ["censorFps"] = fps,
            ["censorTimelineComplete"] = complete
        }.ToJsonString();
    }

    /// <summary>The head a compile's placements fold to: the two clips end to end, source 0 then source 1.</summary>
    private static EditTimeline Head(Action<List<Item>>? change = null, string extraTrack = "")
    {
        List<Item> clips =
        [
            new MediaClip(Guid.NewGuid(), "a", 0, 60, new AssetRef(AssetRefKind.ProjectFile, SourceA), SourceIn: 0),
            new MediaClip(Guid.NewGuid(), "b", 60, 120, new AssetRef(AssetRefKind.ProjectFile, SourceB), SourceIn: 150)
        ];
        change?.Invoke(clips);
        return new EditTimeline(Guid.NewGuid(), Guid.NewGuid(), "run", Settings,
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null, clips)], [], null, null);
    }

    private static TimelineBatch Batch(Guid author, TimelineActionKind kind, TimelineLane lane, string agent = "VideoCompile", long resultRevision = 1) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, resultRevision, 1, 0,
            [new TimelineAction(kind, lane, ["s1"], new Dictionary<string, string>(), "", "", agent, author)]);

    private const long CommittedRevision = 5;

    /// <summary>
    /// The guard's decision for a head. The censoring compile's own batch committed at revision 5, when the run timeline was <paramref name="committed"/>
    /// (default: the picture the placements fold to); the head being rendered is revision 7.
    /// </summary>
    private static CensorDecision Decide(WorkflowStep compile, string? output, EditTimeline head, params TimelineBatch[] batches) =>
        DecideAgainst(compile, output, head, null, batches);

    private static CensorDecision DecideAgainst(WorkflowStep compile, string? output, EditTimeline head, EditTimeline? committed, params TimelineBatch[] batches) =>
        RunTimelineCensorGuard.Decide(
            [compile], _ => output, head, 7,
            [Batch(compile.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision), .. batches],
            new Dictionary<long, EditTimeline> { [CommittedRevision] = committed ?? Head() });

    // ---- widening ----

    [Fact]
    public void A_window_is_widened_outward_to_whole_frames_at_an_exact_frame_boundary()
    {
        CensorWindow onBoundary = RunTimelineCensorGuard.Widen(0, 1.0, 3.0, 30, 1);
        Assert.Equal(1.0, onBoundary.StartSec, 6);
        Assert.Equal(91d / 30, onBoundary.EndSec, 6); // 30 fps: frame 90 starts at exactly 3.0 s and the inclusive window touches it

        CensorWindow inside = RunTimelineCensorGuard.Widen(2, 1.01, 2.99, 30, 1);
        Assert.Equal(1.0, inside.StartSec, 6);
        Assert.Equal(3.0, inside.EndSec, 6);
        Assert.Equal(2, inside.SourceIndex);

        CensorWindow ntsc = RunTimelineCensorGuard.Widen(0, 0.0, 0.01, 30000, 1001);
        Assert.Equal(0, ntsc.StartSec);
        Assert.Equal(1 / (30000d / 1001), ntsc.EndSec, 6);
    }

    [Fact]
    public void The_last_frame_the_compiles_inclusive_window_touches_is_inside_the_stored_window()
    {
        const double fps = 24;
        foreach (double end in new[] { 1.0, 1.5, 2.0 / 3, 3.3333333 })
        {
            CensorWindow w = RunTimelineCensorGuard.Widen(0, 0.5, end, 24, 1);
            long lastTouched = (long)Math.Floor(end * fps + 1e-6);
            Assert.True(lastTouched / fps < w.EndSec, $"frame {lastTouched} must start before the window ends ({end})");
            Assert.True(w.StartSec <= 0.5 + 1e-9);
        }
    }

    // ---- detection ----

    [Theory]
    [InlineData("""{"version":1,"censorLabels":["face"]}""")]
    [InlineData("""{"version":1,"CensorLabels":["face"]}""")]
    [InlineData("""{"version":1,"CENSORLABELS":["face"]}""")]
    [InlineData("""{"version":1,"censorLabels":[" ","*"]}""")]
    public void A_censoring_config_is_detected_whatever_the_case_of_its_key(string config)
    {
        Assert.True(RunTimelineCensorGuard.UsesCensor(config));
        Assert.True(RunTimelineCensorGuard.Resolve([Compile(config)], _ => null).Refused, "a censoring compile with no output refuses");
    }

    [Theory]
    [InlineData("""{"version":1}""")]
    [InlineData("""{"version":1,"censorLabels":[]}""")]
    [InlineData("""{"version":1,"censorLabels":[" "]}""")]
    [InlineData("")]
    public void A_config_without_labels_is_not_censoring(string config) => Assert.False(RunTimelineCensorGuard.UsesCensor(config));

    // ---- the positive check ----

    [Fact]
    public void A_compile_whose_config_names_labels_is_censoring_whatever_its_output_says()
    {
        WorkflowStep compile = Compile();
        foreach (string? output in new string?[] { null, "", "   ", "{}", """{"censorRegions":1}""", """{"censorWindows":[]}""" })
            Assert.True(Decide(compile, output, Head()).Refused, $"output {output ?? "null"}");
    }

    [Fact]
    public void Windows_that_do_not_cover_every_region_refuse()
    {
        Assert.True(Decide(Compile(), Output(regions: 2), Head()).Refused);
    }

    [Fact]
    public void A_head_that_plays_exactly_the_compiles_placements_is_cleared_with_the_stored_windows()
    {
        CensorDecision decision = Decide(Compile(), Output(), Head());

        Assert.False(decision.Refused);
        // The blank is computed from the head on its frame grid: frames 30..89 (the stored window 1.0..3.0 s), the box half a frame inside the neighbours.
        Assert.Equal([(0, 29.5 / 30, 89.5 / 30)], decision.Clearance!.Windows.Select(w => (w.SourceIndex, w.StartSec, w.EndSec)).ToArray());
    }

    [Fact]
    public void A_run_with_no_censoring_compile_is_cleared_with_no_windows()
    {
        CensorDecision decision = Decide(Compile("""{"version":1}"""), """{"x":1}""", Head());

        Assert.False(decision.Refused);
        Assert.Empty(decision.Clearance!.Windows);
    }

    [Fact]
    public void Every_gap_in_what_the_compile_stored_refuses()
    {
        WorkflowStep compile = Compile();
        Assert.True(Decide(compile, null, Head()).Refused, "a missing compile output");
        Assert.True(Decide(compile, "not json", Head()).Refused);
        Assert.True(Decide(compile, """{"outputStorageKey":"x"}""", Head()).Refused, "no windows field");
        Assert.True(Decide(compile, Output(regions: 2), Head()).Refused, "expected two windows, found one");
        Assert.True(Decide(compile, Output(regions: 0), Head()).Refused, "a window nothing reports");
        Assert.True(Decide(compile, Output(windows: (0, 2.0, 1.0)), Head()).Refused, "an inverted window");
        Assert.True(Decide(compile, Output(complete: false), Head()).Refused, "its shadow timeline was partial: something was dropped or refused");
        Assert.True(Decide(compile, Output(sha: new string('0', 64)), Head()).Refused, "the stored placements were changed after the compile wrote them");
        Assert.True(Decide(compile, """{"censorRegions":1,"censorWindows":[{"sourceIndex":0,"startSec":"x","endSec":2}]}""", Head()).Refused);
        Assert.True(Decide(Compile("{ not json"), """{"outputStorageKey":"x"}""", Head()).Refused, "an unreadable config may censor");
        Assert.Equal("CENSOR_NOT_CARRIED", RunTimelineCensorGuard.RefusalCode);
        Assert.False(Decide(compile, Output(regions: 1), Head()).Refused);
    }

    [Fact]
    public void A_head_that_differs_from_the_compiles_picture_refuses()
    {
        WorkflowStep compile = Compile();
        string output = Output();

        // A put-back: footage laid over the window on a second picture track.
        EditTimeline putBack = Head() with
        {
            Tracks = [.. Head().Tracks, new Track(Guid.NewGuid(), TrackKind.Video, "V2", null, 1, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "back", 30, 90, new AssetRef(AssetRefKind.ProjectFile, SourceA))])]
        };
        Assert.True(Decide(compile, output, putBack).Refused);

        // A RemoveItem ripple: the first clip is gone and the second slid earlier.
        EditTimeline rippled = Head(clips =>
        {
            MediaClip second = (MediaClip)clips[1];
            clips.Clear();
            clips.Add(new MediaClip(second.Id, "b", 0, 60, second.AssetRef, SourceIn: second.SourceIn));
        });
        Assert.True(Decide(compile, output, rippled).Refused);

        // A clip retimed by a ramp, a reverse or a hold, or one that plays other source frames.
        Assert.True(Decide(compile, output, Head(c => c[0] = new MediaClip(Guid.NewGuid(), "a", 0, 60, new AssetRef(AssetRefKind.ProjectFile, SourceA), SpeedRamp: new SpeedRamp(1, 0.5, "easeInOut")))).Refused);
        Assert.True(Decide(compile, output, Head(c => c[0] = new MediaClip(Guid.NewGuid(), "a", 0, 60, new AssetRef(AssetRefKind.ProjectFile, SourceA), Reverse: true))).Refused);
        Assert.True(Decide(compile, output, Head(c => c[0] = new MediaClip(Guid.NewGuid(), "a", 0, 60, new AssetRef(AssetRefKind.ProjectFile, SourceA), SourceIn: 3))).Refused);

        // A different frame rate, and a nested clip that could play footage the form cannot see.
        Assert.True(Decide(compile, output, Head() with { Settings = Settings with { Rate = new Rational(24, 1) } }).Refused);
        Assert.True(Decide(compile, output, Head(c => c.Add(new CompoundClip(Guid.NewGuid(), "n", 0, 10, Guid.NewGuid())))).Refused);
    }

    [Fact]
    public void A_compile_with_an_overlapping_seam_always_refuses_until_windows_are_mapped_through_the_clips()
    {
        // Transitions on: the second span starts 0.5 s before the first ends, so the program is shorter than the clips laid end to end.
        CensorPlacement[] overlapped = [new(0, 0, 2, 0, 2, 1, new AssetRef(AssetRefKind.ProjectFile, SourceA)), new(1, 5, 7, 1.5, 3.5, 1, new AssetRef(AssetRefKind.ProjectFile, SourceB))];

        Assert.True(Decide(Compile(), Output(overlapped), Head()).Refused);
        Assert.True(Decide(Compile(), Output(overlapped), Head(c => c[1] = new MediaClip(Guid.NewGuid(), "b", 45, 105, new AssetRef(AssetRefKind.ProjectFile, SourceB), SourceIn: 150))).Refused,
            "even a head that mimics the overlap refuses: the form is not reproduced");
    }

    [Fact]
    public void A_cut_written_by_anything_but_the_censoring_compile_refuses_and_a_title_does_not()
    {
        WorkflowStep compile = Compile();
        Guid other = Guid.NewGuid();
        string output = Output();

        Assert.False(Decide(compile, output, Head(), Batch(compile.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision)).Refused);
        Assert.True(Decide(compile, output, Head(), Batch(other, TimelineActionKind.KeepSpans, TimelineLane.Cut, "agent")).Refused);
        Assert.True(Decide(compile, output, Head(), Batch(other, TimelineActionKind.AddRamp, TimelineLane.Cut, "agent")).Refused);
        Assert.True(Decide(compile, output, Head(), Batch(compile.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut), Batch(Guid.NewGuid(), TimelineActionKind.RemoveSpan, TimelineLane.Cut, "agent")).Refused);
        Assert.False(Decide(compile, output, Head(), Batch(other, TimelineActionKind.AddTitle, TimelineLane.Captions, "agent")).Refused);
    }

    [Fact]
    public void A_batch_the_guard_cannot_trace_to_a_censoring_compile_of_the_run_refuses()
    {
        WorkflowStep compile = Compile();
        Guid unknown = Guid.NewGuid();

        // A withhold from a step that is not a censoring compile of this run (a fork or link whose compile is not in AllSteps).
        Assert.True(Decide(compile, Output(), Head(), Batch(unknown, TimelineActionKind.WithholdPicture, TimelineLane.Effects)).Refused);
        // A compile's batch from a step this run does not hold.
        Assert.True(Decide(compile, Output(), Head(), Batch(unknown, TimelineActionKind.AddTitle, TimelineLane.Captions)).Refused);
        // The same withhold from the censoring compile itself is fine.
        Assert.False(Decide(compile, Output(), Head(), Batch(compile.Id, TimelineActionKind.WithholdPicture, TimelineLane.Effects)).Refused);
        // With no censoring compile at all, a withhold still refuses.
        Assert.True(RunTimelineCensorGuard.Decide([Compile("""{"version":1}""")], _ => """{"x":1}""", Head(), 7,
            [Batch(unknown, TimelineActionKind.WithholdPicture, TimelineLane.Effects)], new Dictionary<long, EditTimeline>()).Refused);
    }

    [Fact]
    public void More_windows_than_the_cap_refuse_with_their_own_typed_code()
    {
        CensorPlacement[] placements = [.. Placements];
        (int, double, double)[] many = [.. Enumerable.Range(0, RunTimelineCensorGuard.MaxWindows + 1).Select(i => (0, i * 0.01, i * 0.01 + 0.005))];
        string output = Output(placements, regions: many.Length, windows: many);

        CensorDecision decision = Decide(Compile(), output, Head());

        Assert.True(decision.Refused);
        Assert.Equal(RunTimelineCensorGuard.TooManyCode, decision.Code);
    }

    [Fact]
    public void The_normal_path_a_head_with_the_compiles_own_withhold_splits_is_cleared_and_an_unsplit_one_is_not()
    {
        // What the compile's own commit leaves: the first clip split around the window, a hole where the picture is withheld.
        EditTimeline split = Head(c =>
        {
            c[0] = new MediaClip(Guid.NewGuid(), "a", 0, 30, new AssetRef(AssetRefKind.ProjectFile, SourceA), SourceIn: 0);
            c.Insert(1, new MediaClip(Guid.NewGuid(), "b2", 91, 120, new AssetRef(AssetRefKind.ProjectFile, SourceB), SourceIn: 181));
            c.RemoveAt(2);
        });

        Assert.False(DecideAgainst(Compile(), Output(), split, split).Refused);
        Assert.True(DecideAgainst(Compile(), Output(), Head(), split).Refused, "the head plays what the compile withheld");
    }

    [Fact]
    public void A_censored_clip_that_does_not_map_time_to_source_time_in_one_straight_line_refuses()
    {
        AssetRef a = new(AssetRefKind.ProjectFile, SourceA);
        foreach (MediaClip odd in new[]
        {
            new MediaClip(Guid.NewGuid(), "a", 0, 60, a, SourceIn: 0, Reverse: true),
            new MediaClip(Guid.NewGuid(), "a", 0, 60, a, SourceIn: 0, Hold: true),
            new MediaClip(Guid.NewGuid(), "a", 0, 60, a, SourceIn: 0, SpeedRamp: new SpeedRamp(0.5, 1.5)),
            new MediaClip(Guid.NewGuid(), "a", 0, 60, a, SourceIn: 0, PlaybackRate: 0)
        })
        {
            Assert.True(Decide(Compile(), Output(), Head(c => c[0] = odd)).Refused, $"{odd}");
        }
    }

    [Fact]
    public void Clips_are_tied_to_placements_by_file_so_nested_source_times_and_a_withheld_placement_cannot_swap_files()
    {
        AssetRef a = new(AssetRefKind.ProjectFile, SourceA), b = new(AssetRefKind.ProjectFile, SourceB);
        // A and B share source times 1..3 s. The first A placement is wholly withheld from the head; a later A placement plays 5..7 s of A, 5.2..5.5 s censored.
        CensorPlacement[] placements = [new(0, 1, 3, 0, 2, 1, a), new(1, 1, 3, 2, 4, 1, b), new(0, 5, 7, 4, 6, 1, a)];
        string output = Output(placements, windows: [(0, 4.2, 4.5)]);
        EditTimeline head = Head(c =>
        {
            c.Clear();
            c.Add(new MediaClip(Guid.NewGuid(), "b", 60, 120, b, SourceIn: 30));
            c.Add(new MediaClip(Guid.NewGuid(), "a2", 120, 180, a, SourceIn: 150));
        });

        CensorDecision decision = DecideAgainst(Compile(), output, head, head);

        Assert.False(decision.Refused);
        // Only A's censored frames, where A plays them (record 126..134); B, which plays the same source times, is untouched.
        Assert.Equal([(0, 125.5 / 30, 134.5 / 30)], decision.Clearance!.Windows.Select(w => (w.SourceIndex, w.StartSec, w.EndSec)).ToArray());

        // A surviving clip of a file no placement plays refuses, and so does a compile output without its source map.
        EditTimeline foreign = Head(c =>
        {
            c.Clear();
            c.Add(new MediaClip(Guid.NewGuid(), "b", 60, 120, b, SourceIn: 30));
            c.Add(new MediaClip(Guid.NewGuid(), "a2", 120, 180, a, SourceIn: 150));
            c.Add(new MediaClip(Guid.NewGuid(), "x", 180, 210, new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid()), SourceIn: 150));
        });
        Assert.True(DecideAgainst(Compile(), output, foreign, foreign).Refused);
        Assert.True(DecideAgainst(Compile(), Output([.. placements.Select(p => p with { Asset = null })], windows: [(0, 4.2, 4.5)]), head, head).Refused, "legacy output: fail closed");
        // The file is covered by the placements' SHA: swapping the files in a stored output is a tamper.
        string swapped = Output(placements, windows: [(0, 4.2, 4.5)], sha: RunTimelineCensorGuard.PlacementsSha([.. placements.Select(p => p with { Asset = p.Asset == a ? b : a })]));
        Assert.True(DecideAgainst(Compile(), swapped, head, head).Refused);
    }

    [Fact]
    public void A_graphics_clip_is_not_footage_and_is_never_mistaken_for_a_file_and_optical_flow_slow_motion_of_a_censored_file_refuses()
    {
        AssetRef a = new(AssetRefKind.ProjectFile, SourceA), b = new(AssetRefKind.ProjectFile, SourceB), graphic = new(AssetRefKind.ProjectFile, Guid.NewGuid());
        CensorPlacement[] placements = [new(0, 0, 2, 0, 2, 1, a), new(1, 0, 2, 2, 4, 1, b)];
        string output = Output(placements, windows: [(1, 2.5, 2.8)]);
        EditTimeline footage = Head(c =>
        {
            c[0] = new MediaClip(Guid.NewGuid(), "a", 0, 60, a, SourceIn: 0);
            c[1] = new MediaClip(Guid.NewGuid(), "b", 60, 120, b, SourceIn: 0);
        });
        // A graphics clip on another track, inside the first placement's stretch, drawing source frames 0..30 of its own file.
        Track overlay = new(Guid.NewGuid(), TrackKind.Video, "Graphics", null, 1, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "logo", 30, 60, graphic, SourceIn: 0)]);
        EditTimeline head = footage with { Tracks = [.. footage.Tracks, overlay] };

        CensorDecision decision = DecideAgainst(Compile(), output, head, head);

        Assert.False(decision.Refused);
        // File B's censored frames (source 0.5..0.8 s, record 75..83) are blanked; the graphics clip is not taken for B or A.
        Assert.Equal([(1, 74.5 / 30, 83.5 / 30)], decision.Clearance!.Windows.Select(w => (w.SourceIndex, w.StartSec, w.EndSec)).ToArray());

        // Slow motion by optical flow of a censored file refuses (the interpolation blends the first censored frame into the frame before); frame-duplicating slow motion does not.
        EditTimeline Slow(string quality) => Head(c => c[1] = new MediaClip(Guid.NewGuid(), "b", 60, 120, b, SourceIn: 0, PlaybackRate: 0.5, RetimeQuality: quality));
        Assert.True(DecideAgainst(Compile(), output, Slow("opticalFlow"), Slow("opticalFlow")).Refused);
        Assert.False(DecideAgainst(Compile(), output, Slow("frame"), Slow("frame")).Refused);
    }

    [Fact]
    public void A_range_that_reaches_a_placement_edge_extends_to_the_frame_the_clip_plays_beyond_it()
    {
        AssetRef a = new(AssetRefKind.ProjectFile, SourceA);
        // The placement is source 3..6 s (frames 90..180); the fold's rounding gave the clip one frame more (SourceOut 181). The label reaches the end edge.
        CensorPlacement[] placements = [new(0, 3, 6, 0, 3, 1, a)];
        string output = Output(placements, windows: [(0, 2.5, 3.0)]);
        EditTimeline head = Head(c =>
        {
            c.Clear();
            c.Add(new MediaClip(Guid.NewGuid(), "a", 0, 91, a, SourceIn: 90));
        });

        CensorDecision decision = DecideAgainst(Compile(), output, head, head);

        Assert.False(decision.Refused);
        // Source 5.5 s = frame 165 = record 75, through the extra frame 180 = record 90: the window ends after frame 90, not after frame 89.
        Assert.Equal([(0, 74.5 / 30, 90.5 / 30)], decision.Clearance!.Windows.Select(w => (w.SourceIndex, w.StartSec, w.EndSec)).ToArray());
    }

    [Fact]
    public void Every_picture_item_is_fingerprinted_and_an_unknown_kind_refuses()
    {
        WorkflowStep compile = Compile();
        string output = Output();
        AssetRef a = new(AssetRefKind.ProjectFile, SourceA);

        // A later insert of source footage, a transition added later, a swapped asset at identical placements.
        Assert.True(Decide(compile, output, Head(c => c.Add(new InsertClip(Guid.NewGuid(), "screen", 30, 90, a)))).Refused);
        Assert.True(Decide(compile, output, Head(c => c.Add(new Transition(Guid.NewGuid(), "x", 55, 65, "dissolve")))).Refused);
        Assert.True(Decide(compile, output, Head(c => c[0] = new MediaClip(Guid.NewGuid(), "a", 0, 60, new AssetRef(AssetRefKind.ProjectFile, SourceB), SourceIn: 0))).Refused,
            "another file at the same placements is another picture");
        // A title, a generator and a caption draw none of the footage: they do not refuse.
        Assert.False(Decide(compile, output, Head(c => c.Add(new TitleClip(Guid.NewGuid(), "t", 10, 40, "hi")))).Refused);

        Assert.Null(RunTimelineCensorGuard.PictureKeys(Head(c => c.Add(new CompoundClip(Guid.NewGuid(), "n", 0, 10, Guid.NewGuid())))));
        Assert.Null(RunTimelineCensorGuard.PictureKeys(Head(c => c.Add(new MulticamClip(Guid.NewGuid(), "m", 0, 10, [], Guid.NewGuid())))));
    }

    [Fact]
    public void A_run_whose_insert_plates_changed_since_the_censoring_compile_is_refused()
    {
        WorkflowStep compile = Compile();
        string output = Output();
        Guid insertId = Guid.NewGuid();
        InsertClip Insert(params AssetRef[] plates) =>
            new(insertId, "screen", 10, 40, null, Plates: [.. plates.Select(a => new InsertPlate(a))]);
        AssetRef clean = new(AssetRefKind.ProjectFile, Guid.NewGuid());
        AssetRef censoredFile = new(AssetRefKind.ProjectFile, SourceA);

        EditTimeline committed = Head(c => c.Add(Insert(clean)));

        Assert.False(DecideAgainst(compile, output, Head(c => c.Add(Insert(clean))), committed).Refused, "the same plates are the same picture");
        Assert.True(DecideAgainst(compile, output, Head(c => c.Add(Insert(censoredFile))), committed).Refused, "a plate swapped for the censored file");
        Assert.True(DecideAgainst(compile, output, Head(c => c.Add(Insert(clean, censoredFile))), committed).Refused, "a plate added");
    }

    // ---- the compile's side ----

    [Fact]
    public void The_compile_writes_its_windows_and_the_placements_fingerprint_and_the_guard_clears_what_it_wrote()
    {
        VideoCompileStepExecutor.ResolvedSpan[] spans =
        [
            new(0, 2, 0, 2, 0, 60, SourceIndex: 0),
            new(5, 7, 5, 7, 150, 210, SourceIndex: 1)
        ];
        OutputTimeline timeline = OutputTimeline.Build(spans, VideoCompileStepExecutor.BuildHardCutSeamsForFallback(2));
        VideoCompileStepConfig config = new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Previous), AnalysisStepOrder: 1) { CensorLabels = ["face"] };
        ResolvedCensorRegion[] censors =
        [
            new("r1", "face", 1.0, 2.0, [], 30, 1, 0.1, 0),
            new("r2", "face", 2.0, 3.0, [], 30, 1, 0.1, 1)
        ];
        JsonObject output = [];

        VideoCompileStepExecutor.AddCensorMembers(output, config, censors, timeline, spans, new VideoAnalysisMedia(4, 30, 1, 320, 180),
            [new VideoAnalysisSourceInfo(0, "k0", new VideoAnalysisMedia(4, 30, 1, 320, 180), ProjectFileId: SourceA), new VideoAnalysisSourceInfo(1, "k1", new VideoAnalysisMedia(4, 30, 1, 320, 180), ProjectFileId: SourceB)]);

        Assert.Equal(2, output["censorRegions"]!.GetValue<int>());
        JsonArray windows = output["censorWindows"]!.AsArray();
        Assert.Equal(2, windows.Count);
        CensorWindow first = RunTimelineCensorGuard.Widen(0, 1.0, 2.0, 30, 1);
        Assert.Equal(first.EndSec, windows[0]!["endSec"]!.GetValue<double>(), 9);
        Assert.Equal(1, windows[1]!["sourceIndex"]!.GetValue<int>());
        Assert.Equal(2, output["censorPlacements"]!.AsArray().Count);
        Assert.Equal(64, output["censorPlacementsSha256"]!.GetValue<string>().Length);
        Assert.Equal(30d, output["censorFps"]!.GetValue<double>());

        // What the compile wrote is exactly what the guard accepts for the head those placements fold to (plus its own "timeline whole" word).
        output["censorTimelineComplete"] = true;
        CensorDecision decision = Decide(Compile(), output.ToJsonString(), Head());
        Assert.False(decision.Refused);
        Assert.Single(decision.Clearance!.Windows); // the two regions touch at the seam: the head's blank is their union

        // A compile with no censor labels adds nothing to its output.
        JsonObject plain = [];
        VideoCompileStepExecutor.AddCensorMembers(plain, config with { CensorLabels = null }, censors, timeline, spans, new VideoAnalysisMedia(4, 30, 1, 320, 180));
        Assert.Empty(plain);
    }

    // ---- the clearance type ----

    [Fact]
    public void A_clearance_cannot_be_built_outside_the_guard()
    {
        Assert.DoesNotContain(typeof(CensorClearance).GetConstructors(), _ => true);
        Assert.DoesNotContain(typeof(CensorClearance).GetProperties(), p => p.SetMethod is { IsPublic: true });
    }

    [Fact]
    public void The_renderer_requires_a_clearance_with_no_default_and_no_null()
    {
        Type env = typeof(ReelBolt.WorkflowEngine.Services.Video.TimelineRender.TimelineRenderEnvironment);
        System.Reflection.PropertyInfo clearance = env.GetProperty("Clearance")!;

        Assert.Equal(typeof(CensorClearance), clearance.PropertyType);
        Assert.Contains(clearance.CustomAttributes, a => a.AttributeType.Name == "RequiredMemberAttribute");
        Assert.DoesNotContain(env.GetConstructors().SelectMany(c => c.GetParameters()), p => p.ParameterType == typeof(CensorClearance));
    }

    [Fact]
    public void A_stored_clearance_needs_an_edit_timelines_row_and_is_bound_to_its_document()
    {
        EditTimeline stored = Head() with { Name = "My edit" };
        CensorClearance clearance = StoredClearance.For(stored);
        Assert.Equal(stored.Id, clearance.DocumentId);
        Assert.Empty(clearance.Windows);

        // The factory takes the ROW: nothing loaded from the run timeline store (a RunTimelineHead) can be handed to it, whatever the document is called.
        System.Reflection.MethodInfo factory = typeof(CensorClearance).GetMethod(nameof(CensorClearance.ForStoredTimeline))!;
        Assert.Equal([typeof(EditTimelineEntity), typeof(EditTimeline)], factory.GetParameters().Select(p => p.ParameterType).ToArray());

        // A run-store document (it carries the run-timeline marker) wrapped in a hand-built row is refused, and so is a row that is not the document's.
        EditTimeline runHead = Head() with { Name = RunTimelineCensorGuard.RunTimelineDocumentName };
        Assert.Throws<InvalidOperationException>(() => StoredClearance.For(runHead));
        Assert.Throws<InvalidOperationException>(() => CensorClearance.ForStoredTimeline(new EditTimelineEntity { Id = Guid.NewGuid() }, stored));
        Assert.Empty(StoredClearance.For(Head() with { Name = "shadow timeline" }).Windows); // only the marker itself

        // A clearance for one document is not a clearance for another: the renderer checks the id.
        Assert.NotEqual(StoredClearance.For(stored).DocumentId, StoredClearance.For(stored with { Id = Guid.NewGuid() }).DocumentId);
    }

    [Fact]
    public void The_executor_gets_a_run_clearance_only_from_the_guard_and_a_stored_one_only_from_the_row_it_loaded()
    {
        string executor = File.ReadAllText(Directory.GetFiles(SourceRoot(), "TimelineRenderStepExecutor.cs", SearchOption.AllDirectories).Single());
        Assert.Contains("RunTimelineCensorGuard.Decide(", executor, StringComparison.Ordinal);
        Assert.Contains("CensorClearance.ForStoredTimeline(storedRow!, document)", executor, StringComparison.Ordinal);
        Assert.Contains("storedRow = timeline;", executor, StringComparison.Ordinal);
        Assert.Contains("Clearance = clearance!", executor, StringComparison.Ordinal);
        // No name, id or lookup of the id decides a clearance.
        Assert.DoesNotContain("IsRunTimelineDocument", executor, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkflowExecutions.AnyAsync(e => e.Id == document.Id", executor, StringComparison.Ordinal);
        string[] callers = [.. Directory.GetFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("CensorClearance.ForStoredTimeline(", StringComparison.Ordinal))
            .Select(Path.GetFileName)!];
        Assert.All(callers, f => Assert.Contains(f, new[] { "TimelineRenderStepExecutor.cs", "RunTimelineCensorGuard.cs" }));
    }

    [Fact]
    public void Every_reader_of_the_run_timeline_head_that_renders_goes_through_the_guards_decision()
    {
        string[] readers = [.. Directory.GetFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f =>
            {
                string text = File.ReadAllText(f);
                return text.Contains("GetHeadAsync(", StringComparison.Ordinal)
                    && (text.Contains("TimelineRenderer(", StringComparison.Ordinal) || text.Contains(".RenderAsync(", StringComparison.Ordinal));
            })];

        Assert.NotEmpty(readers);
        Assert.All(readers, f => Assert.Contains("RunTimelineCensorGuard.Decide(", File.ReadAllText(f), StringComparison.Ordinal));
    }

    [Fact]
    public void The_blank_is_one_black_whole_frame_box_per_window_enabled_over_it()
    {
        Assert.Equal(string.Empty, RunTimelineCensorGuard.BlankFilter(null));
        Assert.Equal(string.Empty, RunTimelineCensorGuard.BlankFilter([]));

        string filter = RunTimelineCensorGuard.BlankFilter([new CensorWindow(0, 1.0, 2.5), new CensorWindow(1, 4.0, 5.0)]);

        Assert.Equal(
            "drawbox=x=0:y=0:w=iw:h=ih:color=black@1:t=fill:enable='between(t,1,2.5)',drawbox=x=0:y=0:w=iw:h=ih:color=black@1:t=fill:enable='between(t,4,5)'",
            filter);
    }

    private static string SourceRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "src");
            if (Directory.Exists(Path.Combine(candidate, "ReelBolt.WorkflowEngine")))
                return candidate;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("The inference/src folder was not found above the test binaries.");
    }

    // ---- a recipe whose branches each end in a film: compiles that did not run on the branch taken ----

    private static CensorDecision DecideTwo(WorkflowStep first, WorkflowStep second, WorkflowStep ranOne, string? ranOutput, params Guid[] ran) =>
        RunTimelineCensorGuard.Decide(
            [first, second], step => step.Id == ranOne.Id ? ranOutput : null, Head(), 7,
            [Batch(ranOne.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision)],
            new Dictionary<long, EditTimeline> { [CommittedRevision] = Head() }, new HashSet<Guid>(ran));

    [Fact]
    public void A_compile_that_did_not_run_on_the_branch_taken_is_not_judged_whichever_branch_it_is()
    {
        WorkflowStep a = Compile(order: 4), b = Compile(order: 7);

        Assert.False(DecideTwo(a, b, a, Output(), a.Id).Refused);
        Assert.False(DecideTwo(a, b, b, Output(), b.Id).Refused);
        // The compile that ran still has to state its windows: a run of it with no output is refused, not passed.
        Assert.True(DecideTwo(a, b, a, null, a.Id).Refused);
        Assert.True(DecideTwo(a, b, b, null, b.Id).Refused);
    }

    [Fact]
    public void Without_the_set_of_compiles_that_ran_every_compile_is_judged_as_it_always_was()
    {
        WorkflowStep a = Compile(order: 4), b = Compile(order: 7);

        Assert.True(RunTimelineCensorGuard.Decide(
            [a, b], step => step.Id == a.Id ? Output() : null, Head(), 7,
            [Batch(a.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision)],
            new Dictionary<long, EditTimeline> { [CommittedRevision] = Head() }).Refused);
    }

    [Fact]
    public void The_compile_of_another_branch_that_ran_is_still_judged_and_a_foreign_cut_still_refuses()
    {
        WorkflowStep a = Compile(order: 4), b = Compile(order: 7);
        TimelineBatch foreignCut = Batch(b.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: 6);

        Assert.True(RunTimelineCensorGuard.Decide(
            [a, b], step => step.Id == a.Id ? Output() : null, Head(), 7,
            [Batch(a.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision), foreignCut],
            new Dictionary<long, EditTimeline> { [CommittedRevision] = Head() }, new HashSet<Guid> { a.Id }).Refused);
    }

    // ---- languages: each branch run alone, the other two compiles skipped ----

    private const string NotCensoring = """{"version":1}""";

    /// <summary>The three compiles of a languages run, each with the given config; only <paramref name="ran"/> ran, with <paramref name="ranOutput"/>.</summary>
    private static CensorDecision DecideBranch(string[] configs, int ran, string? ranOutput)
    {
        WorkflowStep[] compiles = [.. configs.Select((c, i) => Compile(c, order: 4 + (3 * i)))];
        return RunTimelineCensorGuard.Decide(
            compiles, step => step.Id == compiles[ran].Id ? ranOutput : null, Head(), 7,
            [Batch(compiles[ran].Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision)],
            new Dictionary<long, EditTimeline> { [CommittedRevision] = Head() }, new HashSet<Guid> { compiles[ran].Id });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_languages_branch_that_asked_for_censoring_still_blanks_its_windows_and_refuses_without_them(int ran)
    {
        string[] allCensoring = [Censoring, Censoring, Censoring];

        CensorDecision ok = DecideBranch(allCensoring, ran, Output());
        Assert.False(ok.Refused);
        Assert.NotEmpty(ok.Clearance!.Windows);

        Assert.True(DecideBranch(allCensoring, ran, null).Refused, "no output: the windows are unknown");
        Assert.True(DecideBranch(allCensoring, ran, """{"x":1}""").Refused, "an output with no windows stated");
        Assert.True(DecideBranch(allCensoring, ran, Output(complete: false)).Refused, "a timeline that is not whole");
        Assert.True(DecideBranch(allCensoring, ran, Output(sha: "00")).Refused, "placements that were changed");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void The_branch_that_ran_asked_for_censoring_and_the_skipped_ones_did_not_so_the_footage_is_still_blanked_or_refused(int ran)
    {
        string[] configs = [.. Enumerable.Range(0, 3).Select(i => i == ran ? Censoring : NotCensoring)];

        CensorDecision ok = DecideBranch(configs, ran, Output());
        Assert.False(ok.Refused);
        Assert.NotEmpty(ok.Clearance!.Windows);
        Assert.True(DecideBranch(configs, ran, null).Refused);
        Assert.True(DecideBranch(configs, ran, """{"x":1}""").Refused);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void The_branch_that_ran_did_not_ask_for_censoring_and_the_skipped_ones_did_so_the_skipped_ones_do_not_block_it(int ran)
    {
        string[] configs = [.. Enumerable.Range(0, 3).Select(i => i == ran ? NotCensoring : Censoring)];

        CensorDecision decision = DecideBranch(configs, ran, """{"x":1}""");

        Assert.False(decision.Refused);
        Assert.Empty(decision.Clearance!.Windows);
    }

    // ---- the compiles that ran, and what a skipped censoring compile may leave behind ----

    [Fact]
    public void A_censoring_compile_with_no_row_and_no_history_that_left_a_withhold_on_the_timeline_is_refused()
    {
        // The taken branch's censoring compile has no result row and no history entry; the other branch's compile ran and is judged.
        WorkflowStep censoring = Compile(order: 4), other = Compile(NotCensoring, order: 7);
        TimelineBatch withhold = Batch(censoring.Id, TimelineActionKind.WithholdPicture, TimelineLane.Effects);

        CensorDecision decision = RunTimelineCensorGuard.Decide(
            [censoring, other, Compile(NotCensoring, order: 10)], step => null, Head(), 7,
            [Batch(other.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision), withhold],
            new Dictionary<long, EditTimeline> { [CommittedRevision] = Head() }, new HashSet<Guid> { other.Id });

        Assert.True(decision.Refused);
    }

    [Fact]
    public void Only_a_running_or_completed_current_row_or_a_history_entry_says_a_compile_ran()
    {
        WorkflowStep done = Compile(order: 1), running = Compile(order: 2), failed = Compile(order: 3), skipped = Compile(order: 4), old = Compile(order: 5), pending = Compile(order: 6), inHistory = Compile(order: 7), none = Compile(order: 8);
        RunTimelineCensorGuard.StepResultFact[] rows =
        [
            new(done.Id, StepStatus.Completed, null), new(running.Id, StepStatus.Running, null), new(failed.Id, StepStatus.Failed, null),
            new(skipped.Id, StepStatus.Skipped, null), new(old.Id, StepStatus.Completed, DateTime.UtcNow), new(pending.Id, StepStatus.Pending, null),
        ];

        IReadOnlySet<Guid> ran = RunTimelineCensorGuard.RanCompiles([done, running, failed, skipped, old, pending, inHistory, none], rows, [7]);

        Assert.Equal(new[] { done.Id, running.Id, inHistory.Id }.Order(), ran.Order());
    }

    [Fact]
    public void A_stale_row_of_the_other_branch_does_not_block_the_branch_that_ran_but_a_real_censoring_compile_is_still_enforced()
    {
        WorkflowStep ranCompile = Compile(order: 4), staleCensoring = Compile(order: 7);
        RunTimelineCensorGuard.StepResultFact[] rows =
        [
            new(ranCompile.Id, StepStatus.Completed, null),
            new(staleCensoring.Id, StepStatus.Failed, null),
            new(staleCensoring.Id, StepStatus.Completed, DateTime.UtcNow),
        ];
        IReadOnlySet<Guid> ran = RunTimelineCensorGuard.RanCompiles([ranCompile, staleCensoring], rows, []);

        CensorDecision Judge(string? output) => RunTimelineCensorGuard.Decide(
            [ranCompile, staleCensoring], step => step.Id == ranCompile.Id ? output : null, Head(), 7,
            [Batch(ranCompile.Id, TimelineActionKind.KeepSpans, TimelineLane.Cut, resultRevision: CommittedRevision)],
            new Dictionary<long, EditTimeline> { [CommittedRevision] = Head() }, ran);

        Assert.False(Judge(Output()).Refused, "the stale rows of the other branch do not refuse the branch that ran");
        Assert.NotEmpty(Judge(Output()).Clearance!.Windows);
        Assert.True(Judge(null).Refused, "the compile that ran and asked for censoring is still enforced");
        Assert.True(Judge("""{"x":1}""").Refused);
    }
}
