using System.Text.Json;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Shared.Analysis;

/// <summary>The roles a piece of on-screen text can have. The model chooses one per crop; any other word is stored as <see cref="Other"/>.</summary>
public static class OnScreenTextRoles
{
    public const string Caption = "caption";
    public const string Title = "title";
    public const string LowerThird = "lower-third";
    public const string SignInScene = "sign-in-scene";
    public const string Ui = "ui";
    public const string LogoOrWatermark = "logo-or-watermark";
    public const string Other = "other";
    public const string Unreadable = "unreadable";

    public static readonly IReadOnlyList<string> Readable = [Caption, Title, LowerThird, SignInScene, Ui, LogoOrWatermark, Other];

    public static string Normalise(string? role)
    {
        string word = (role ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
        return word == Unreadable ? Unreadable : Readable.Contains(word) ? word : Other;
    }
}

/// <summary>A box in fractions of the frame: x, y from the top left, w and h the size.</summary>
public sealed record OnScreenTextBox(double X, double Y, double W, double H)
{
    public double Right => X + W;

    public double Bottom => Y + H;

    public static OnScreenTextBox Union(OnScreenTextBox a, OnScreenTextBox b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        return new(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
    }

    public static double OverlapOfSmaller(OnScreenTextBox a, OnScreenTextBox b)
    {
        double w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
        double h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
        double smaller = Math.Min(a.W * a.H, b.W * b.H);
        return w <= 0 || h <= 0 || smaller <= 0 ? 0 : w * h / smaller;
    }
}

/// <summary>
/// One piece of on-screen text. <see cref="EndFrame"/> is the last frame the text is on screen and <see cref="EndSec"/> the end of that
/// frame. <see cref="PrecisionFrames"/> is the largest error in frames of either edge: 1 means each edge was found at full frame rate.
/// <see cref="Text"/> is null when the crop could not be read; <see cref="Confidence"/> is the model's own 0 to 1 figure or null.
/// </summary>
public sealed record AnalysisTextItem(
    string Id,
    double StartSec,
    double EndSec,
    int StartFrame,
    int EndFrame,
    int PrecisionFrames,
    string? Text,
    string Role,
    OnScreenTextBox Box,
    double? Confidence,
    string ReadFrom);

/// <summary>A stretch of the film whose text segments were found but not read.</summary>
public sealed record AnalysisTextNotRead(double StartSec, double EndSec, int StartFrame, int EndFrame, int Segments);

/// <summary>
/// What the pass measured. <see cref="BurnedInCaptions"/> is <c>yes</c>, <c>no</c> or <c>unknown</c>; <see cref="CaptionShare"/> is the
/// share of the film's duration covered by caption-role text. <see cref="MinSegmentSec"/> is the shortest text the sampling can see.
/// </summary>
public sealed record AnalysisTextSummary(
    int Segments,
    int Read,
    int NotRead,
    int Unreadable,
    IReadOnlyList<AnalysisTextNotRead> NotReadRanges,
    string BurnedInCaptions,
    double CaptionShare,
    OnScreenTextBox? CaptionBand,
    double DurationSec,
    double SampleFps,
    double MinSegmentSec,
    int SampleStepFrames,
    string Measured);

/// <summary>The stored <c>text</c> result.</summary>
public sealed record AnalysisTextResult(IReadOnlyList<AnalysisTextItem> Items, AnalysisTextSummary Summary);

/// <summary>The named words of the <c>text</c> kind.</summary>
public static class OnScreenTextCodes
{
    public const string ReadFromVision = "vis";
    public const string MeasuredNone = "none";
    public const string MeasuredSegments = "segments";
    public const string SourceTooLong = "The picture text pass only runs on files up to 10 minutes long, so nothing ran. You were not charged.";
    public const string SourceTooLongCode = "text_source_too_long";
    public const string NotAvailableLocallyCode = "text_not_available_locally";
    public const string NotAvailableLocallyNote = "On-screen text is read by a Vision model, which the local engine does not run, so there is nothing to read here.";
    public const string NoFrames = "The picture text pass could not decode this file's picture. Try again in a moment.";
    public const string NoReading = "No Vision model answered for the picture text, so nothing was stored. You were not charged for what did not run.";
    public const int MaxFenceChars = 400;
}

/// <summary>Reads a stored <c>text</c> result into the items both readers return, with the model-derived words fenced as untrusted.</summary>
public static class OnScreenTextView
{
    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    public sealed record Shaped(IReadOnlyList<JsonElement> Items, JsonElement? Summary, int StoredCount, bool Degraded);

    public static Shaped Shape(string resultJson, double fromSec, double toSec)
    {
        AnalysisTextResult result = StoredRowShape.Text(resultJson);

        List<JsonElement> items = [];
        bool degraded = false;
        foreach (AnalysisTextItem item in result.Items)
        {
            if (!double.IsFinite(item.StartSec) || !double.IsFinite(item.EndSec) || item.Box is null)
            {
                degraded = true;
                continue;
            }

            if (item.EndSec > fromSec && item.StartSec < toSec)
                items.Add(JsonSerializer.SerializeToElement(Fenced(item), Json));
        }

        JsonElement? summary = result.Summary is null ? null : JsonSerializer.SerializeToElement(result.Summary, Json);
        return new Shaped(items, summary, result.Items.Count, degraded);
    }

    public static AnalysisTextItem Fenced(AnalysisTextItem item) =>
        item with { Text = item.Text is null ? null : TimelineAnswers.Fence(item.Text, OnScreenTextCodes.MaxFenceChars) };
}

/// <summary>Builds the stored result from the read segments: merges identical neighbours and works out the summary.</summary>
public static class OnScreenTextResultBuilder
{
    public const double CaptionYesShare = 0.05;
    public const int CaptionYesCount = 3;

    public static IReadOnlyList<AnalysisTextItem> MergeIdenticalNeighbours(IReadOnlyList<AnalysisTextItem> ordered)
    {
        List<AnalysisTextItem> merged = [];
        foreach (AnalysisTextItem item in ordered.OrderBy(i => i.StartFrame))
        {
            int at = merged.FindLastIndex(m => OnScreenTextBox.OverlapOfSmaller(m.Box, item.Box) >= 0.5);
            if (at >= 0 && CanMerge(merged[at], item))
            {
                AnalysisTextItem previous = merged[at];
                merged[at] = previous with
                {
                    EndSec = Math.Max(previous.EndSec, item.EndSec),
                    EndFrame = Math.Max(previous.EndFrame, item.EndFrame),
                    PrecisionFrames = Math.Max(previous.PrecisionFrames, item.PrecisionFrames),
                    Box = OnScreenTextBox.Union(previous.Box, item.Box),
                    Confidence = previous.Confidence is { } a && item.Confidence is { } b ? Math.Min(a, b) : null
                };
            }
            else
            {
                merged.Add(item);
            }
        }

        return merged.Select((m, n) => m with { Id = IdOf(n) }).ToList();
    }

    public static string IdOf(int index) => "x" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string Normalised(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static bool CanMerge(AnalysisTextItem a, AnalysisTextItem b) =>
        a.Role == b.Role
        && a.Role != OnScreenTextRoles.Unreadable
        && a.Text is not null && b.Text is not null
        && Normalised(a.Text).Length > 0
        && Normalised(a.Text) == Normalised(b.Text)
        && b.StartFrame - a.EndFrame - 1 <= Math.Max(a.PrecisionFrames, b.PrecisionFrames);

    public static AnalysisTextSummary Summarise(
        IReadOnlyList<AnalysisTextItem> items, int segments, int read, IReadOnlyList<AnalysisTextNotRead> notRead,
        double durationSec, double sampleFps, double minSegmentSec, int stepFrames)
    {
        int notReadCount = notRead.Sum(r => r.Segments);
        List<AnalysisTextItem> captions = items.Where(i => i.Role == OnScreenTextRoles.Caption).ToList();
        double share = durationSec > 0 ? Math.Min(1, CoveredSeconds(captions) / durationSec) : 0;
        string burned = captions.Count >= CaptionYesCount || share >= CaptionYesShare
            ? "yes"
            : segments > 0 && notReadCount == 0 && read == segments && captions.Count == 0 ? "no"
            : segments == 0 ? "no"
            : "unknown";
        OnScreenTextBox? band = captions.Count == 0 ? null : captions.Select(c => c.Box).Aggregate(OnScreenTextBox.Union);
        return new AnalysisTextSummary(
            segments, read, notReadCount, items.Count(i => i.Role == OnScreenTextRoles.Unreadable), notRead, burned,
            Math.Round(share, 3), band is null ? null : Rounded(band), Math.Round(durationSec, 3), sampleFps, Math.Round(minSegmentSec, 3), stepFrames,
            segments == 0 ? OnScreenTextCodes.MeasuredNone : OnScreenTextCodes.MeasuredSegments);
    }

    public static OnScreenTextBox Rounded(OnScreenTextBox box) =>
        new(Math.Round(box.X, 4), Math.Round(box.Y, 4), Math.Round(box.W, 4), Math.Round(box.H, 4));

    private static double CoveredSeconds(IReadOnlyList<AnalysisTextItem> items)
    {
        double total = 0;
        double end = double.NegativeInfinity;
        foreach (AnalysisTextItem item in items.OrderBy(i => i.StartSec))
        {
            double start = Math.Max(item.StartSec, end);
            if (item.EndSec > start)
                total += item.EndSec - start;
            end = Math.Max(end, item.EndSec);
        }

        return total;
    }
}
