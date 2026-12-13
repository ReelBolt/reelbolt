using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>The captions and graphics-text family: a captioned line is a caption item, any other title a title clip.</summary>
public sealed partial class TimelineFold
{
    /// <summary>AddTitle [anchorId]: a caption (<c>role=caption</c>) or a title at the anchor's program range.</summary>
    private Step CompileAddTitle(EditTimeline document, TimelineAction action, string key)
    {
        if (string.IsNullOrWhiteSpace(action.Text)) return Step.Fail(TimelineDropReason.AnchorCutAway);
        if (RangeOfIds(document, action.Ids) is not { } range) return Step.Fail(TimelineDropReason.AnchorCutAway);

        bool caption = Word(action, "role") == "caption";
        // A graphic the compile drew carries its look: drawn the same way, from the compile's own resolved values.
        if (!caption && anchors.TitleLook(action.Ids.FirstOrDefault() ?? "") is { } look)
        {
            TitleClip drawn = new(
                ItemIdOf(key), Truncate(look.Text, 40), range.Start, range.End, CleanText(look.Text),
                FontSize: Math.Max(1, Math.Round(look.Band.TextHeight * document.Settings.Height)), Color: look.Color, Box: look.Box,
                Band: look.Band, Subtext: string.IsNullOrWhiteSpace(look.Subtext) ? null : CleanText(look.Subtext), FadeMs: look.FadeMs)
            {
                Intent = new ItemIntent("title", SafeId(action.Ids.FirstOrDefault()), Word(action, "kind"))
            };
            return PlaceFree(document, "Titles", TrackKind.Video, drawn) is { } placed
                ? Step.Ok(placed)
                : Step.Fail(TimelineDropReason.Overlap);
        }

        int spoken = int.TryParse(Word(action, "highlightWords"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) ? n : 0;
        string highlight = CleanText(string.Join(' ', CaptionCueBuilder.Tokenize(action.Text).Take(spoken)));
        Item item = caption
            ? WithCaptionLook(new Caption(ItemIdOf(key), Truncate(action.Text, 40), range.Start, range.End, CleanText(action.Text),
                Highlight: highlight.Length == 0 ? null : highlight), anchors.CaptionLook())
            : new TitleClip(ItemIdOf(key), Truncate(action.Text, 40), range.Start, range.End, CleanText(action.Text))
            {
                Intent = new ItemIntent("title", SafeId(action.Ids.FirstOrDefault()), Word(action, "kind"))
            };
        return PlaceFree(document, caption ? "Captions" : "Titles", TrackKind.Video, item) is { } next
            ? Step.Ok(next)
            : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>The caption laid exactly as the compile drew it when the compile kept its look; the clip's own look otherwise.</summary>
    private static Caption WithCaptionLook(Caption caption, AnchorCaptionLook? look) => look is null ? caption
        : new Caption(
            caption.Id, caption.Name, caption.RecordIn, caption.RecordOut, caption.Text, caption.Language, caption.Enabled, caption.Provenance,
            caption.Look ?? EditorLook(look.Style), caption.Position ?? EditorPosition(look.Position),
            look.Style, look.FontSizePx, look.FontColor, look.BoxColor, look.BoxX, look.BoxY, look.BoxW, look.BoxH, look.TextPadX,
            caption.Highlight, caption.Highlight is null ? null : look.HighlightColor, look.Font)
        { Intent = caption.Intent };

    private static string EditorLook(string compileStyle) => compileStyle switch
    {
        "Karaoke" => "spotlight",
        "Punch" or "Bold" => "bold",
        _ => "clean"
    };

    private static string EditorPosition(string compilePosition) => compilePosition switch
    {
        "Center" => "center",
        "Top" => "topCenter",
        _ => "bottomCenter"
    };
}
