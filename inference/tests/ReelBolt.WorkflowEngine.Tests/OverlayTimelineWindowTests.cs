#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A graphic on the run timeline sits over the stretch the compile drew it over (its duration word and hold), one title per resolved overlay.</summary>
public class OverlayTimelineWindowTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly VideoAnalysisRect Band = new(0, 0, 1, 1);

    private static ResolvedOverlay Overlay(string id, string text, double start, double end) =>
        new(id, "Title", text, "", (int)((end - start) * 1000), "Normal", start, end, Band, "white");

    private static FootageAnchors Anchors(IReadOnlyList<ResolvedOverlay>? overlays)
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 10), new("s2", 10, 20)], [], [new VideoAnalysisSegment("t1", null, 1, 4, "hello")], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        foreach ((string id, double start, double end) in GraphicsTranslator.ProgramWindows(overlays))
            anchors.AddSpan(id, new AnchorSpan(AnchorDomain.Program, start, end));
        return anchors;
    }

    private static List<TitleClip> Titles(IReadOnlyList<ResolvedOverlay> overlays)
    {
        FootageAnchors anchors = Anchors(overlays);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        List<TimelineAction> actions = [new(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1", "s2"], new Dictionary<string, string>(), "", "test", "agent", Author.Step)];
        actions.AddRange(GraphicsTranslator.Translate(Author, overlays).Actions);
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        r.Dropped.Should().BeEmpty();
        return [.. r.Document.Tracks.SelectMany(t => t.Items).OfType<TitleClip>().OrderBy(t => t.RecordIn)];
    }

    [Fact]
    public void Each_overlay_is_a_title_over_the_compiles_own_window()
    {
        // The compile drew the graphics 5..7 s and 12..13.5 s (30 fps: frames 150..210 and 360..405).
        List<TitleClip> titles = Titles([Overlay("p1", "First", 5, 7), Overlay("p2", "Second", 12, 13.5)]);
        titles.Select(t => (t.Text, t.RecordIn, t.RecordOut)).Should().Equal(("First", 150L, 210L), ("Second", 360L, 405L));
    }

    [Fact]
    public void No_overlays_means_no_windows_and_no_titles()
    {
        GraphicsTranslator.ProgramWindows(null).Should().BeEmpty();
        Titles([]).Should().BeEmpty();
    }

    [Fact]
    public void Windows_skip_an_empty_range_and_a_repeated_placement()
    {
        GraphicsTranslator.ProgramWindows([Overlay("p1", "a", 2, 2), Overlay("p1", "b", 3, 4), Overlay("p1", "c", 8, 9)])
            .Should().Equal(("p1", 3.0, 4.0));
    }
}
