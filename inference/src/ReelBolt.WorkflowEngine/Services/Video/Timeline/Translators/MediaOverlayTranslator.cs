using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

/// <summary>
/// The media-overlay family: each picture or video the compile placed over the film is one <c>PlaceOverlay</c> naming it by id, with its
/// form and anchor as words. Where, how large and how long come from the compile's kept record (<see cref="AnchorMediaOverlay"/>) the fold
/// reads, never from the action.
/// </summary>
public static class MediaOverlayTranslator
{
    public static TranslationResult Translate(TranslatorAuthor author, IReadOnlyList<AnchorMediaOverlay>? overlays)
    {
        List<TimelineAction> actions = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (AnchorMediaOverlay overlay in overlays ?? [])
        {
            if (overlay.Id.Length == 0 || !seen.Add(overlay.Id)) continue;
            actions.Add(TranslatorSupport.Make(
                author, TimelineActionKind.PlaceOverlay, [overlay.Id],
                TranslatorSupport.WordsOf(("form", overlay.Form), ("anchor", overlay.Anchor))));
        }

        return new TranslationResult(actions, []);
    }

    /// <summary>
    /// The kept record of one resolved picture or video: the compile's window, content file, form, anchor word, size fraction, opacity,
    /// border word, safe margin, own-audio word and level, card mute, play-once flag and canvas.
    /// </summary>
    public static AnchorMediaOverlay Describe(
        ResolvedMediaOverlay overlay, Guid contentFileId, bool isVideo, double contentDurationSec, MediaOverlayAnchor anchor, MediaOverlaySize size,
        MediaOverlayBorder border, double safeMargin, bool mixedAudio, MediaOverlayVolume volume, bool cardMute, bool playOnce, int canvasWidth, int canvasHeight) =>
        new(overlay.Token, overlay.OutputStartSec, overlay.OutputEndSec, contentFileId, isVideo, isVideo && contentDurationSec > 0 ? contentDurationSec : null,
            overlay.Form == MediaOverlayForm.Card ? "card" : "pictureInPicture",
            anchor switch
            {
                MediaOverlayAnchor.TopLeft => "topLeft",
                MediaOverlayAnchor.Top => "topCenter",
                MediaOverlayAnchor.TopRight => "topRight",
                MediaOverlayAnchor.Left => "middleLeft",
                MediaOverlayAnchor.Center => "center",
                MediaOverlayAnchor.Right => "middleRight",
                MediaOverlayAnchor.BottomLeft => "bottomLeft",
                MediaOverlayAnchor.Bottom => "bottomCenter",
                _ => "bottomRight"
            },
            size switch
            {
                MediaOverlaySize.Small => MediaOverlayFilterBuilder.SmallWidthFraction,
                MediaOverlaySize.Large => MediaOverlayFilterBuilder.LargeWidthFraction,
                _ => MediaOverlayFilterBuilder.MediumWidthFraction
            },
            overlay.Opacity,
            border switch { MediaOverlayBorder.Light => "light", MediaOverlayBorder.Dark => "dark", _ => "none" },
            safeMargin, mixedAudio ? "keep" : "mute", MediaOverlayFilterBuilder.VolumeDb(volume), cardMute, playOnce, canvasWidth, canvasHeight);
}
