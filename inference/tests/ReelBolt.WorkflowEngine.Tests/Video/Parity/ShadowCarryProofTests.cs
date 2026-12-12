#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// Proof that each compile setting the inventory marks Parity and that reaches the run timeline through resolved lists or the
/// compile's own look reaches the folded document: the compile's resolved data goes through the shadow's own translators and the
/// fold, and the document must hold it. Removing a carry (a translator, a kept look or window) fails the test named for it.
/// </summary>
public class ShadowCarryProofTests
{
    private static readonly TranslatorAuthor Author = ShadowTimelineTests.Author;
    private static readonly RunTimelineStepConfig Config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0);

    private static TimelineAction Keep(string from, string to) =>
        new(TimelineActionKind.KeepSpans, TimelineActionKinds.DefaultLane(TimelineActionKind.KeepSpans) ?? TimelineLane.Notes, [from, to], new Dictionary<string, string>(), "", "test", "agent", Author.Step);

    private static ShadowTimelineInputs Inputs(
        ResolvedMusic? music = null, IReadOnlyList<ResolvedSfxCue>? sfx = null, IReadOnlyList<ResolvedCaptionCue>? captions = null,
        IReadOnlyList<ResolvedOverlay>? overlays = null, ITimelineAnchors? anchors = null) =>
        new(null, Config, null, music, sfx, captions, overlays, null, anchors);

    private static TimelineFoldResult Folded(FootageAnchors anchors, ShadowTimelineInputs inputs, params string[] families)
    {
        List<TimelineAction> actions = [Keep("s1", "s2"), Keep("s4", "s4")];
        foreach (string family in families)
            actions.AddRange(ShadowTimelineFamilies.All.Single(f => f.Name == family).Translate(Author, inputs).Actions);
        return ShadowTimelineTests.Fold(anchors, [.. actions]);
    }

    private static ResolvedMusic Music(string trackId) =>
        new(trackId, ShadowTimelineTests.MusicFile, "bed", "/tmp/bed.mp3", 40, 10, 10, false, 1, 1, 0, 0, 0, []);

    private static IEnumerable<Item> Items(TimelineFoldResult r, string track) =>
        r.Document.Tracks.SingleOrDefault(t => t.Name == track)?.Items ?? [];

    [Fact]
    public void The_chosen_music_track_is_a_clip_of_its_own_file_on_the_music_track_and_no_music_leaves_no_track()
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        MediaClip clip = Items(Folded(anchors, Inputs(music: Music("m1")), "audio"), "Music").Should().ContainSingle().Which.Should().BeOfType<MediaClip>().Subject;
        clip.AssetRef.Should().Be(anchors.Asset("m1")!.Ref);
        clip.AssetRef.ProjectFileId.Should().Be(ShadowTimelineTests.MusicFile);
        Items(Folded(anchors, Inputs(), "audio"), "Music").Should().BeEmpty();
    }

    [Fact]
    public void Every_resolved_sound_effect_cue_is_a_clip_on_the_sfx_track_at_its_anchor()
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        ResolvedSfxCue first = new("x1", "e1", Guid.NewGuid(), "w", "/tmp/w", 1.0, 0.5, 1, 0.1, "exact");
        ResolvedSfxCue second = first with { AnchorId = "e2", OutputStartSec = 3 };
        Items(Folded(anchors, Inputs(sfx: [first]), "audio"), "Sfx").Should().HaveCount(1);
        List<Item> two = Items(Folded(anchors, Inputs(sfx: [first, second]), "audio"), "Sfx").ToList();
        two.Should().HaveCount(2);
        two.Select(i => i.Intent!.AnchorId).Should().Equal("e1", "e2");
        Items(Folded(anchors, Inputs(), "audio"), "Sfx").Should().BeEmpty();
    }

    [Fact]
    public void Every_resolved_caption_line_is_a_caption_with_its_words_in_its_window()
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        ResolvedCaptionCue[] cues =
        [
            new("vo0", 0, "hello", 1, 2), new("vo0", 1, "world", 2, 3),
            new("c2", 0, "second line", 4, 5)
        ];
        foreach (ResolvedCaptionCue cue in cues)
            anchors.AddSpan(CaptionsTranslator.CueAnchorId(cue), new AnchorSpan(AnchorDomain.Program, cue.OutputStartSec, cue.OutputEndSec));
        List<Caption> captions = Items(Folded(anchors, Inputs(captions: cues), "captions"), "Captions").Cast<Caption>().OrderBy(c => c.RecordIn).ToList();
        captions.Select(c => c.Text).Should().Equal("hello", "world", "second line");
        captions.Select(c => (c.RecordIn, c.RecordOut)).Should().Equal((30L, 60L), (60L, 90L), (120L, 150L));
        Items(Folded(anchors, Inputs(captions: cues.Take(1).ToArray()), "captions"), "Captions").Should().HaveCount(1);
        Items(Folded(anchors, Inputs(), "captions"), "Captions").Should().BeEmpty();
    }

    private static ResolvedOverlay Overlay(string id, string text, string subtext, double start, double end) =>
        new(id, "LowerThird", text, subtext, (int)((end - start) * 1000), "Normal", start, end, new VideoAnalysisRect(0, 0.6, 1, 0.4), "white", PlacementRegion: "LowerThird");

    private static FootageAnchors AnchorsWithGraphics(IReadOnlyList<ResolvedOverlay> overlays, RunTimelineStepConfig config)
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        foreach ((string id, double start, double end) in GraphicsTranslator.ProgramWindows(overlays))
            anchors.AddSpan(id, new AnchorSpan(AnchorDomain.Program, start, end));
        foreach ((string id, AnchorTitleLook look) in GraphicsTranslator.TitleLooks(overlays, config, 1920, 1080))
            anchors.AddTitleLook(id, look);
        return anchors;
    }

    [Fact]
    public void Every_resolved_overlay_is_a_title_in_the_window_the_compile_drew_with_its_text_and_subtext()
    {
        ResolvedOverlay[] overlays = [Overlay("g1", "Opening", "Sub", 1, 2.5), Overlay("g2", "Closing", "", 3, 4)];
        FootageAnchors anchors = AnchorsWithGraphics(overlays, Config);
        List<TitleClip> titles = Items(Folded(anchors, Inputs(overlays: overlays, anchors: anchors), "graphics"), "Titles").Cast<TitleClip>().OrderBy(t => t.RecordIn).ToList();
        titles.Select(t => (t.Text, t.Subtext, t.RecordIn, t.RecordOut)).Should().Equal(("Opening", "Sub", 30L, 75L), ("Closing", null, 90L, 120L));
        Items(Folded(anchors, Inputs(overlays: overlays.Take(1).ToArray(), anchors: anchors), "graphics"), "Titles").Should().HaveCount(1);
    }

    public static IEnumerable<object[]> LookMembers() =>
    [
        ["OverlayFontColor"], ["OverlayBoxColor"], ["OverlayBoxWidthPct"], ["OverlayBoxHeightPct"], ["OverlayFadeMs"], ["OverlayFontSizePct"],
        ["MinOverlayCapHeightPct"], ["ClampedMinOverlayCapHeightPct"]
    ];

    private static RunTimelineStepConfig WithMember(string member) => member switch
    {
        "OverlayFontColor" => Config with { OverlayFontColor = "yellow" },
        "OverlayBoxColor" => Config with { OverlayBoxColor = "black@0.35" },
        "OverlayBoxWidthPct" => Config with { OverlayBoxWidthPct = 61 },
        "OverlayBoxHeightPct" => Config with { OverlayBoxHeightPct = 23 },
        "OverlayFadeMs" => Config with { OverlayFadeMs = 777 },
        "OverlayFontSizePct" => Config with { OverlayFontSizePct = 9 },
        "MinOverlayCapHeightPct" or "ClampedMinOverlayCapHeightPct" => Config with { OverlayFontSizePct = 2, MinOverlayCapHeightPct = 9 },
        _ => throw new ArgumentOutOfRangeException(nameof(member), member, null)
    };

    [Theory]
    [MemberData(nameof(LookMembers))]
    public void A_graphics_setting_changes_the_title_the_folded_document_draws(string member)
    {
        ResolvedOverlay[] overlays = [Overlay("g1", "Opening", "Sub", 1, 2.5)];
        TitleClip Drawn(RunTimelineStepConfig config)
        {
            FootageAnchors anchors = AnchorsWithGraphics(overlays, config);
            return (TitleClip)Items(Folded(anchors, Inputs(overlays: overlays, anchors: anchors), "graphics"), "Titles").Single();
        }

        TitleClip baseline = Drawn(Config);
        TitleClip changed = Drawn(WithMember(member));
        changed.Should().NotBe(baseline, member);
        (member switch
        {
            "OverlayFontColor" => changed.Color != baseline.Color,
            "OverlayBoxColor" => changed.Box!.Color != baseline.Box!.Color || changed.Box.Opacity != baseline.Box.Opacity,
            "OverlayBoxWidthPct" => changed.Box!.WidthPct != baseline.Box!.WidthPct,
            "OverlayBoxHeightPct" => changed.Box!.HeightPct != baseline.Box!.HeightPct,
            "OverlayFadeMs" => changed.FadeMs != baseline.FadeMs,
            _ => changed.Band!.TextHeight != baseline.Band!.TextHeight
        }).Should().BeTrue(member);
    }
}
