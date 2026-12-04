using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Privacy, fail closed: a timeline render must never show what a censoring VideoCompile obscured. The compile's censor windows
/// fold into the run timeline as withheld picture, and a render of a run timeline whose windows were not all carried refuses.
/// </summary>
public class TimelineRenderCensorTests
{
    private sealed class WindowAnchors(Dictionary<string, AnchorSpan> spans) : ITimelineAnchors
    {
        public EditTimelineSettings? Settings => null;

        public AnchorSpan? Resolve(string id) => spans.GetValueOrDefault(id);

        public AnchorAsset? SourceAsset(int sourceIndex) => null;

        public AnchorAsset? Asset(string id) => null;

        public IReadOnlyList<AnchorAsset> KnownAssets => [];
    }

    private static readonly Guid Source = Guid.NewGuid();

    private static EditTimeline Cut(params (long In, long Out)[] clips)
    {
        AssetRef asset = new(AssetRefKind.ProjectFile, Source);
        Track video = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null,
            [.. clips.Select((c, i) => (Item)new MediaClip(Guid.NewGuid(), "cut " + i, c.In, c.Out, asset, SourceIn: c.In, LinkId: "l" + i))]);
        return new EditTimeline(Guid.NewGuid(), Guid.NewGuid(), "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [video], []);
    }

    private static TimelineFoldResult FoldWindows(EditTimeline cut, Dictionary<string, AnchorSpan> spans, params string[] windowIds)
    {
        TranslatorAuthor author = new(Guid.NewGuid());
        TimelineAction[] actions = [.. windowIds.Select(id => TranslatorSupport.Make(author, TimelineActionKind.WithholdPicture, [id]))];
        TimelineBatch batch = new(Guid.NewGuid(), cut.Id, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        return new TimelineFold(new TimelinePrimitives(), new WindowAnchors(spans)).Fold(cut, [batch]);
    }

    [Fact]
    public void A_censor_window_leaves_no_original_picture_in_the_folded_document()
    {
        EditTimeline cut = Cut((0, 300));
        string id = CensorTranslator.WindowId("r1", 0);

        TimelineFoldResult r = FoldWindows(cut, new() { [id] = new AnchorSpan(AnchorDomain.Program, 2.0, 4.0) }, id);

        Assert.Empty(r.Dropped);
        MediaClip[] clips = [.. r.Document.Tracks.Single().Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        Assert.Equal([(0L, 60L), (120L, 300L)], clips.Select(c => (c.RecordIn, c.RecordOut)).ToArray());
        Assert.All(clips, c => Assert.False(c.RecordIn < 120 && c.RecordOut > 60));
        Assert.Equal(120, clips[1].SourceIn); // the right piece still lines up with its footage
        Assert.NotEqual(clips[0].LinkId, clips[1].LinkId);
    }

    [Fact]
    public void A_censored_split_keeps_its_outer_whips_and_has_none_at_the_new_interior_cut()
    {
        AssetRef asset = new(AssetRefKind.ProjectFile, Source);
        MediaClip clip = new(Guid.NewGuid(), "whip", 0, 300, asset,
            Whips:
            [
                new ClipWhip(ClipWhip.SideIn, 5, -0.5, -0.1, 14, ClipWhip.EasingLinear),
                new ClipWhip(ClipWhip.SideOut, 5, 0.1, 0.5, 14, ClipWhip.EasingLinear)
            ]);
        Track video = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null, [clip]);
        EditTimeline cut = new(Guid.NewGuid(), Guid.NewGuid(), "run",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [video], []);
        string id = CensorTranslator.WindowId("r1", 0);

        TimelineFoldResult r = FoldWindows(cut, new() { [id] = new AnchorSpan(AnchorDomain.Program, 2.0, 4.0) }, id);

        Assert.Empty(r.Dropped);
        MediaClip[] clips = [.. r.Document.Tracks.Single().Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        Assert.Equal([(0L, 60L), (120L, 300L)], clips.Select(c => (c.RecordIn, c.RecordOut)).ToArray());
        Assert.Single(clips[0].Whips!);
        Assert.Equal(ClipWhip.SideIn, clips[0].Whips![0].Side);
        Assert.Single(clips[1].Whips!);
        Assert.Equal(ClipWhip.SideOut, clips[1].Whips![0].Side);
    }

    [Fact]
    public void Every_window_is_withheld_across_several_clips_and_windows()
    {
        EditTimeline cut = Cut((0, 90), (90, 300));
        string a = CensorTranslator.WindowId("r1", 0), b = CensorTranslator.WindowId("r2", 0);

        TimelineFoldResult r = FoldWindows(cut, new()
        {
            [a] = new AnchorSpan(AnchorDomain.Program, 1.0, 4.0),   // frames 30..120, over both clips
            [b] = new AnchorSpan(AnchorDomain.Program, 8.0, 9.0)    // frames 240..270
        }, a, b);

        Assert.Empty(r.Dropped);
        MediaClip[] clips = [.. r.Document.Tracks.Single().Items.OfType<MediaClip>()];
        Assert.DoesNotContain(clips, c => c.RecordIn < 120 && c.RecordOut > 30);
        Assert.DoesNotContain(clips, c => c.RecordIn < 270 && c.RecordOut > 240);
        Assert.Contains(clips, c => c.RecordIn == 0 && c.RecordOut == 30);
        Assert.Contains(clips, c => c.RecordIn == 270 && c.RecordOut == 300);
    }

    [Fact]
    public void A_window_the_anchors_do_not_know_drops_and_is_reported()
    {
        TimelineFoldResult r = FoldWindows(Cut((0, 300)), [], CensorTranslator.WindowId("gone", 0));

        Assert.Contains(r.Dropped, d => d.Reason == TimelineDropReason.AnchorCutAway);
        Assert.Equal(300, r.Document.Tracks.Single().Items.Single().RecordOut);
    }

    [Fact]
    public void An_insert_over_a_window_is_dropped_and_a_title_stays()
    {
        AssetRef asset = new(AssetRefKind.ProjectFile, Source);
        EditTimeline cut = Cut((0, 300));
        Track over = new(Guid.NewGuid(), TrackKind.Video, "Inserts", null, 1, false, true, false, false, null,
            [new InsertClip(Guid.NewGuid(), "screen", 70, 100, asset)]);
        cut = cut with { Tracks = [.. cut.Tracks, over] };
        string id = CensorTranslator.WindowId("r1", 0);

        TimelineFoldResult r = FoldWindows(cut, new() { [id] = new AnchorSpan(AnchorDomain.Program, 2.0, 4.0) }, id);

        Assert.Empty(r.Document.Tracks.Single(t => t.Name == "Inserts").Items);
    }

    [Fact]
    public void The_censor_translator_names_one_window_per_resolved_stretch()
    {
        ResolvedCensorRegion[] regions =
        [
            new("r1", "face", 1.0, 2.0, [], 30, 1, 0.1),
            new("r1", "face", 5.0, 6.0, [], 30, 1, 0.1),
            new("r2", "plate", 3.0, 4.0, [], 30, 1, 0.1)
        ];

        TranslationResult result = CensorTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), regions);

        Assert.Equal(["censor:r1:0", "censor:r1:1", "censor:r2:0"], result.Actions.Select(a => a.Ids[0]).ToArray());
        Assert.All(result.Actions, a => Assert.Equal(TimelineActionKind.WithholdPicture, a.Kind));
        Assert.Contains(ShadowTimelineFamilies.All, f => f.Name == "censor");
        Assert.Equal("censor", ShadowTimelineFamilies.All[^1].Name);
    }

    /// <summary>A value that is not the default of <paramref name="type"/>, so a property that is not copied shows up as a difference.</summary>
    private static object? NonDefault(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(bool)) return true;
        if (t == typeof(long)) return 7L;
        if (t == typeof(int)) return 7;
        if (t == typeof(double)) return 1.5;
        if (t == typeof(string)) return "x";
        if (t == typeof(Guid)) return Guid.NewGuid();
        if (t.IsEnum) return Enum.GetValues(t).GetValue(Enum.GetValues(t).Length - 1);
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)) return Array.CreateInstance(t.GetGenericArguments()[0], 0);
        if (t.IsInterface || t.IsAbstract) return null;
        return System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t);
    }

    /// <summary>The reflection guard of the censor trim: a property added to MediaClip later must be copied by the trim, or this fails; the range, source in-point, fades, link and the edge whips are the properties a trim changes.</summary>
    [Fact]
    public void A_trimmed_piece_carries_every_property_of_the_clip_but_its_range_and_link()
    {
        System.Reflection.ConstructorInfo ctor = typeof(MediaClip).GetConstructors().Single();
        object?[] args = [.. ctor.GetParameters().Select(p => NonDefault(p.ParameterType))];
        args[Array.FindIndex(ctor.GetParameters(), p => p.Name == "RecordIn")] = 0L;
        args[Array.FindIndex(ctor.GetParameters(), p => p.Name == "RecordOut")] = 300L;
        args[Array.FindIndex(ctor.GetParameters(), p => p.Name == "SourceIn")] = 0L;
        args[Array.FindIndex(ctor.GetParameters(), p => p.Name == "PlaybackRate")] = 1.0;
        MediaClip clip = (MediaClip)ctor.Invoke(args);
        clip = clip with { Intent = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ItemIntent)) as ItemIntent };

        string[] changesByDesign = ["Id", "RecordIn", "RecordOut", "SourceIn", "FadeInFrames", "FadeOutFrames", "LinkId", "Whips"];
        System.Reflection.PropertyInfo[] copied = [.. typeof(MediaClip).GetProperties().Where(p => !changesByDesign.Contains(p.Name) && p.GetIndexParameters().Length == 0)];
        Assert.All(copied, p =>
        {
            object? value = p.GetValue(clip);
            if (p.PropertyType.IsValueType)
                Assert.NotEqual(Activator.CreateInstance(p.PropertyType), value);
            else
                Assert.NotNull(value); // set to a real value, or this guard means nothing for the property
        });

        Guid newId = Guid.NewGuid();
        MediaClip piece = TimelineFold.Rebuilt(clip, newId, 90, 300, 55, 0, 3, null);

        Assert.Equal(newId, piece.Id);
        Assert.Equal((90L, 300L, 55L, 0L, 3L), (piece.RecordIn, piece.RecordOut, piece.SourceIn, piece.FadeInFrames, piece.FadeOutFrames));
        Assert.Null(piece.LinkId);
        foreach (System.Reflection.PropertyInfo p in copied)
            Assert.True(Equals(p.GetValue(clip), p.GetValue(piece)), $"a trimmed piece must carry {p.Name}");
    }

    [Fact]
    public void A_ramped_reversed_or_held_clip_over_a_window_drops_instead_of_being_split_on_a_guess()
    {
        AssetRef asset = new(AssetRefKind.ProjectFile, Source);
        string id = CensorTranslator.WindowId("r1", 0);
        foreach (MediaClip clip in new MediaClip[]
        {
            new(Guid.NewGuid(), "ramp", 0, 300, asset, SpeedRamp: new SpeedRamp(1, 0.25, "easeInOut")),
            new(Guid.NewGuid(), "reverse", 0, 300, asset, Reverse: true),
            new(Guid.NewGuid(), "hold", 0, 300, asset, Hold: true)
        })
        {
            EditTimeline cut = Cut((0, 10)) with { Tracks = [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null, [clip])] };

            TimelineFoldResult r = FoldWindows(cut, new() { [id] = new AnchorSpan(AnchorDomain.Program, 2.0, 4.0) }, id);

            Assert.Contains(r.Dropped, d => d.Reason == TimelineDropReason.ValidatorRefused);
            Assert.Equal(clip.Id, r.Document.Tracks.Single().Items.Single().Id); // untouched in the (display-only) document
        }
    }

    [Fact]
    public void A_censor_feature_is_never_graded_faithful_in_the_parity_list()
    {
        ParityFacts facts = new(30, 30, new ReelBolt.WorkflowEngine.Services.Video.Quality.LoudnessFacts(-16, -2, 8, [], 30, true, true), [], 7, [5.0]);

        ParityReport report = ParityComparer.Compare("run", facts, facts);

        ParityFeatureRow[] censor = [.. report.Features.Where(f => f.Feature.StartsWith("Censor", StringComparison.Ordinal))];
        Assert.NotEmpty(censor);
        Assert.All(censor, f =>
        {
            Assert.Equal(ParityVerdict.Approximate, f.Verdict);
            Assert.Contains("whole frame", f.Detail, StringComparison.Ordinal);
            Assert.Contains("per-label", f.Detail, StringComparison.Ordinal);
        });
    }

}
