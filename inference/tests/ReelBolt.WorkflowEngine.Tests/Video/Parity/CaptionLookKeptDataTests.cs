#nullable enable
using System;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>The caption look a timeline-edition compile resolved, kept in its output and laid by the fold as the compile drew it.</summary>
public class CaptionLookKeptDataTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly VideoCompileStepConfig Captions = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableCaptions = true };

    private static ResolvedCaptionCue Cue(string text, double start = 1.0, double end = 3.0) => new("l1", 0, text, start, end);

    private static Caption? FoldCaption(ResolvedCaptionCue cue, AnchorCaptionLook? look, VideoCompileStepConfig? config = null, CaptionStyle? style = null)
    {
        VideoAnalysisMedia media = new(8, 30, 1, 320, 180, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 8)], [], [], [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddSpan(cue.LineId, new AnchorSpan(AnchorDomain.Program, cue.OutputStartSec, cue.OutputEndSec));
        if (style == CaptionStyle.Karaoke)
            anchors.AddSpan(CaptionsTranslator.CueAnchorId(cue), new AnchorSpan(AnchorDomain.Program, cue.OutputStartSec, cue.OutputEndSec));
        if (look is not null) anchors.SetCaptionLook(look);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. CaptionsTranslator.Translate(Author, [cue], style).Actions]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty();
        return fold.Document.Tracks.SelectMany(t => t.Items).OfType<Caption>().SingleOrDefault();
    }

    [Fact]
    public void The_compile_keeps_the_default_caption_look_it_draws_with()
    {
        AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions, 320, 180)!;
        look.Style.Should().Be("Subtitle");
        look.FontSizePx.Should().Be(12);
        look.FontColor.Should().Be("white");
        look.BoxColor.Should().Be("black@0.6");
        (look.BoxX, look.BoxY, look.BoxW, look.BoxH, look.TextPadX).Should().Be((26, 142, 268, 20, 6));
        look.Position.Should().Be("Bottom");
    }

    [Fact]
    public void A_compile_that_burns_no_caption_keeps_no_look() =>
        VideoCompileStepExecutor.BuildCaptionLook(Captions with { EnableCaptions = false }, 320, 180).Should().BeNull();

    [Fact]
    public void An_unset_colour_keeps_the_compile_default()
    {
        AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions with { CaptionBoxColor = "not-a-colour" }, 320, 180)!;
        look.BoxColor.Should().Be("black@0.6");
    }

    [Fact]
    public void The_kept_look_reads_back_unchanged()
    {
        AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions, 320, 180)!;
        JsonObject output = [];
        RunTimelineCaptionLook.Write(output, look);
        RunTimelineCaptionLook.Read(output.ToJsonString()).Should().BeEquivalentTo(look);
    }

    [Fact]
    public void The_fold_lays_a_caption_with_the_compiles_look()
    {
        AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions, 320, 180)!;
        Caption caption = FoldCaption(Cue("Hello there"), look)!;
        caption.Text.Should().Be("Hello there");
        caption.Style.Should().Be("Subtitle");
        caption.FontSizePx.Should().Be(12);
        caption.FontColor.Should().Be("white");
        caption.BoxColor.Should().Be("black@0.6");
        (caption.BoxX, caption.BoxY, caption.BoxW, caption.BoxH, caption.TextPadX).Should().Be((26, 142, 268, 20, 6));
        caption.Look.Should().Be("Subtitle");
        caption.Position.Should().Be("Bottom");
    }

    [Fact]
    public void Without_the_kept_look_the_fold_lays_a_plain_caption()
    {
        Caption caption = FoldCaption(Cue("Hello there"), look: null)!;
        (caption.Style, caption.FontSizePx, caption.FontColor, caption.BoxColor, caption.BoxY).Should().Be((null, null, null, null, null));
    }

    [Fact]
    public void The_compile_keeps_the_caption_font_and_highlight_colour()
    {
        AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(
            Captions with { CaptionFont = CaptionFont.Anton, CaptionHighlightColor = "#FF8800" }, 320, 180)!;
        look.Font.Should().Be("Anton");
        look.HighlightColor.Should().Be("#FF8800");
    }

    [Theory]
    [InlineData(CaptionStyle.Subtitle, "Inter")]
    [InlineData(CaptionStyle.Karaoke, "Montserrat")]
    [InlineData(CaptionStyle.Punch, "Anton")]
    [InlineData(CaptionStyle.Bold, "Poppins")]
    public void An_automatic_font_keeps_the_face_of_the_caption_style(CaptionStyle style, string font) =>
        VideoCompileStepExecutor.BuildCaptionLook(Captions with { CaptionStyle = style }, 320, 180)!.Font.Should().Be(font);

    [Fact]
    public void The_fold_lays_the_kept_font()
    {
        AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions with { CaptionFont = CaptionFont.Anton }, 320, 180)!;
        FoldCaption(Cue("Hello there"), look)!.Font.Should().Be("Anton");
    }

    [Fact]
    public void A_karaoke_cue_is_a_caption_with_its_spoken_prefix_and_the_compiles_font_and_highlight_colour()
    {
        VideoCompileStepConfig config = Captions with
        {
            CaptionStyle = CaptionStyle.Karaoke,
            CaptionFont = CaptionFont.Montserrat,
            CaptionHighlightColor = "#00FF00"
        };
        ResolvedCaptionCue cue = new("l1", 0, "hello world", 1, 2, HighlightPrefix: "hello");
        Caption caption = FoldCaption(cue, VideoCompileStepExecutor.BuildCaptionLook(config, 320, 180), style: CaptionStyle.Karaoke)!;
        (caption.Text, caption.Highlight, caption.HighlightColor, caption.Font, caption.Style).Should()
            .Be(("hello world", "hello", "#00FF00", "Montserrat", "Karaoke"));
    }
}
