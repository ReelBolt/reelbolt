using System.Text.Json;

namespace ReelBolt.Shared.Inference;

/// <summary>
/// fal.ai hosted ElevenLabs Scribe v2 speech-to-text over the shared queue contract
/// (<see cref="FalQueueClient"/>), endpoint <c>fal-ai/elevenlabs/speech-to-text/scribe-v2</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Wire format provenance.</b> The request and response shapes below are taken from fal's own queue
/// OpenAPI document, <c>https://fal.ai/api/openapi/queue/openapi.json?endpoint_id=fal-ai/elevenlabs/speech-to-text/scribe-v2</c>
/// (OpenAPI 3.1.0, category <c>speech-to-text</c>), read 2026-11-29. The submit is
/// <c>POST https://queue.fal.run/fal-ai/elevenlabs/speech-to-text/scribe-v2</c>; the result document
/// carries <c>text</c>, <c>language_code</c>, <c>language_probability</c> and <c>words[]</c>, where a word
/// entry is <c>{type, text, start?, end?, speaker_id?}</c> and <c>type</c> is <c>word</c>, <c>spacing</c>
/// or <c>audio_event</c>.
/// </para>
/// <para>
/// <b>The source is a presigned GET URL.</b> The caller mints it and owns its lifetime; this client sends
/// it as <c>audio_url</c> and never logs it or puts it in an error message. <see cref="FalQueueClient"/>
/// pins every vendor-supplied tracking URL to the configured queue origin and only follows an https,
/// public host, so a hostile response cannot redirect the fetch.
/// </para>
/// <para>
/// <b>What is sent.</b> <c>diarize</c> and <c>tag_audio_events</c> are both sent <c>false</c>: neither
/// speaker labels nor audio-event tags are part of <see cref="TranscriptResult"/>, and Scribe defaults
/// both to <c>true</c>. <c>language_code</c> is <see cref="ToLanguageCode"/> of the caller's locale, or
/// omitted so the vendor detects the language.
/// </para>
/// <para>
/// <b>The pipeline reaches this through <see cref="FalScribeStreamTranscriptionClient"/>.</b>
/// <see cref="TranscriptionClientFactory"/> builds that adapter for a <c>FalAi</c> row: it uploads the WAV to fal's
/// CDN and passes the resulting URL here. This class itself stays URL-based, so a caller that already holds a
/// presigned GET (the video arm's caller) can use it directly. The production default remains whisper-1 until the
/// platform's Transcription default is changed.
/// </para>
/// </remarks>
public sealed class FalAiScribeTranscriptionClient
{
    /// <summary>The one endpoint this client calls.</summary>
    public const string DefaultModel = "fal-ai/elevenlabs/speech-to-text/scribe-v2";

    /// <summary>Poll budget: transcription of a long recording can wait behind other jobs.</summary>
    public static readonly TimeSpan DefaultPollTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Absolute ceiling on word/spacing/event entries in one result document.</summary>
    public const int MaxEntries = 200_000;

    /// <summary>Entries allowed per second of the document's own timed span; speech is far below this.</summary>
    public const int MaxEntriesPerAudioSecond = 20;

    /// <summary>Entries always allowed regardless of span, so short or untimed answers are not rejected.</summary>
    public const int EntrySlack = 200;

    private readonly string _apiKey;
    private readonly FalQueueClient _queue;

    /// <param name="httpClient">The queue transport; <see cref="HttpClient.BaseAddress"/> defaults to <see cref="FalQueueClient.DefaultEndpoint"/>.</param>
    /// <param name="apiKey">The fal key. A blank key THROWS: there is no ambient fallback.</param>
    /// <param name="pollInterval">The first poll interval; doubles up to the queue client's cap.</param>
    /// <param name="pollTimeout">The whole-job poll budget.</param>
    /// <param name="delay">The wait between polls, injectable for tests.</param>
    public FalAiScribeTranscriptionClient(
        HttpClient httpClient,
        string apiKey,
        TimeSpan? pollInterval = null,
        TimeSpan? pollTimeout = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException(
                "A fal.ai key is required for Scribe transcription; a blank key is refused rather than read from the environment.",
                nameof(apiKey));
        }

        _apiKey = apiKey.Trim();
        _queue = new FalQueueClient(
            httpClient,
            _apiKey,
            downloadClient: null,
            pollInterval ?? FalQueueClient.DefaultPollInterval,
            pollTimeout ?? DefaultPollTimeout,
            delay ?? ((duration, ct) => Task.Delay(duration, ct)));
    }

    /// <summary>
    /// Transcribes one audio file fal can fetch from <paramref name="audioUrl"/>.
    /// </summary>
    /// <param name="audioUrl">An absolute https presigned GET URL without embedded credentials.</param>
    /// <param name="language">The caller's locale or language name; mapped by <see cref="ToLanguageCode"/>, null = detect.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<TranscriptResult> TranscribeAsync(string audioUrl, string? language, CancellationToken ct)
    {
        string source = RequirePresignedUrl(audioUrl);

        Dictionary<string, object?> body = new()
        {
            ["audio_url"] = source,
            ["diarize"] = false,
            ["tag_audio_events"] = false
        };

        if (ToLanguageCode(language) is { } languageCode)
        {
            body["language_code"] = languageCode;
        }

        FalQueueResult result = await _queue.SubmitAndPollAsync(DefaultModel, body, ct);
        return MapOutput(result.Output);
    }

    /// <summary>
    /// Maps a Scribe v2 result document onto <see cref="TranscriptResult"/>: every <c>word</c> entry becomes
    /// a <see cref="TranscriptWord"/> with its own bounds, every <c>spacing</c> entry becomes a
    /// <see cref="TranscriptGap"/> in <see cref="TranscriptResult.Gaps"/> (never a word), <c>audio_event</c>
    /// entries are dropped, and the full <c>text</c> becomes one segment spanning the earliest word start to
    /// the latest word end. Text is never altered, so punctuation and unpunctuated runs both survive verbatim.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every word entry is kept in both Text and Words.</b> A word whose <c>start</c> or <c>end</c> is
    /// missing is bounded by its neighbours rather than dropped: a missing start takes the nearest preceding
    /// timed entry's end (else the nearest following timed entry's start, else 0), and a missing end takes
    /// the nearest following timed entry's start (else the preceding end, else the start). That keeps the
    /// timing layer and the text layer describing the same words.
    /// </para>
    /// <para>
    /// <b>Bounds are normalised, never trusted as given.</b> Non-finite values fall back as above, an
    /// inverted pair (<c>end &lt; start</c>) is swapped, and a negative bound is clamped to zero. A segment is
    /// therefore always a forward, non-negative span. A document with no words, or empty text, yields no
    /// segment: there is no span to report, and a zero-length segment would read as a confident empty result.
    /// </para>
    /// <para>
    /// <b>The fill is linear and the input is bounded.</b> Two sweep arrays carry the nearest previous end and
    /// next start, so a vendor-controlled list costs O(n) rather than a rescan per word. A document with more
    /// than <see cref="MaxEntries"/> entries, or more than <see cref="MaxEntriesPerAudioSecond"/> per second of
    /// its own timed span plus <see cref="EntrySlack"/>, is refused as an unreadable answer, and the exception
    /// names the count; it is never silently truncated.
    /// </para>
    /// </remarks>
    internal static TranscriptResult MapOutput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("fal.ai returned a Scribe transcription that is not a JSON object.");
        }

        string text = FalQueueClient.ReadString(root, "text") ?? string.Empty;
        string? language = FalQueueClient.ReadString(root, "language_code");

        List<ScribeEntry> entries = [];
        if (root.TryGetProperty("words", out JsonElement wordsElement) && wordsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in wordsElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                string? type = FalQueueClient.ReadString(entry, "type");
                if (type is not ("word" or "spacing" or "audio_event")) continue;
                entries.Add(new ScribeEntry(
                    type,
                    FalQueueClient.ReadString(entry, "text"),
                    Finite(FalQueueClient.ReadDouble(entry, "start")),
                    Finite(FalQueueClient.ReadDouble(entry, "end")),
                    FalQueueClient.ReadString(entry, "speaker_id")));
            }
        }

        RequireEntryBudget(entries);

        double?[] previousEnds = new double?[entries.Count];
        double? lastEnd = null;
        for (int index = 0; index < entries.Count; index++)
        {
            previousEnds[index] = lastEnd;
            if (entries[index].End is { } end) lastEnd = end;
        }

        double?[] nextStarts = new double?[entries.Count];
        double? nextStart = null;
        for (int index = entries.Count - 1; index >= 0; index--)
        {
            nextStarts[index] = nextStart;
            if (entries[index].Start is { } start) nextStart = start;
        }

        List<TranscriptWord> words = [];
        List<TranscriptGap> gaps = [];
        for (int index = 0; index < entries.Count; index++)
        {
            ScribeEntry entry = entries[index];
            if (entry.Type == "spacing")
            {
                if (entry.Start is { } gapStart && entry.End is { } gapEnd)
                {
                    gaps.Add(Normalised(new TranscriptGap(gapStart, gapEnd)));
                }

                continue;
            }

            if (entry.Type != "word" || entry.Text is null) continue;

            double start = entry.Start ?? previousEnds[index] ?? nextStarts[index] ?? 0;
            double end = entry.End ?? nextStarts[index] ?? previousEnds[index] ?? start;
            words.Add(Normalised(new TranscriptWord(entry.Text, start, end, entry.Speaker)));
        }

        List<TranscriptSegment> segments = [];
        if (text.Length > 0 && words.Count > 0)
        {
            segments.Add(new TranscriptSegment(
                text,
                words.Min(w => w.StartSec),
                words.Max(w => w.EndSec)));
        }

        return new TranscriptResult(text, segments, words, language, gaps);
    }

    private static TranscriptGap Normalised(TranscriptGap gap)
    {
        double start = gap.StartSec;
        double end = gap.EndSec;

        if (!double.IsFinite(start)) start = 0;
        if (!double.IsFinite(end)) end = start;
        if (end < start) (start, end) = (end, start);
        if (start < 0) start = 0;
        if (end < 0) end = 0;

        return gap with { StartSec = start, EndSec = end };
    }

    private static TranscriptWord Normalised(TranscriptWord word)
    {
        double start = word.StartSec;
        double end = word.EndSec;

        if (!double.IsFinite(start)) start = 0;
        if (!double.IsFinite(end)) end = start;
        if (end < start) (start, end) = (end, start);
        if (start < 0) start = 0;
        if (end < 0) end = 0;

        return word with { StartSec = start, EndSec = end };
    }

    private static double? Finite(double? value) =>
        value is { } number && double.IsFinite(number) ? number : null;

    private static void RequireEntryBudget(List<ScribeEntry> entries)
    {
        double latestBound = 0;
        foreach (ScribeEntry entry in entries)
        {
            latestBound = Math.Max(latestBound, Math.Max(entry.Start ?? 0, entry.End ?? 0));
        }

        double spanSeconds = Math.Clamp(latestBound, 0, 86_400);
        long budget = Math.Min((long)MaxEntries, (long)Math.Ceiling(spanSeconds * MaxEntriesPerAudioSecond) + EntrySlack);
        if (entries.Count > budget)
        {
            throw new InvalidOperationException(
                "fal.ai returned a Scribe transcription with " + entries.Count + " word entries, over the " +
                budget + "-entry ceiling for its " + spanSeconds + " s timed span. The answer is refused rather " +
                "than truncated, because a truncated transcript would read as missing speech.");
        }
    }

    private readonly record struct ScribeEntry(
        string Type, string? Text, double? Start, double? End, string? Speaker);

    /// <summary>
    /// Maps a locale or language name to Scribe's ISO 639-3 <c>language_code</c> (<c>en</c>/<c>en-US</c>/<c>English</c>
    /// to <c>eng</c>, <c>it</c>/<c>it-IT</c>/<c>Italiano</c> to <c>ita</c>). An explicit three-letter code is
    /// passed through; a blank or unmapped value returns null, which means "let Scribe detect it" rather
    /// than sending a code the vendor does not know.
    /// </summary>
    public static string? ToLanguageCode(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;

        string value = language.Trim();
        string primary = value.Split(['-', '_'], 2)[0];

        if (LeadingTags.TryGetValue(primary, out string? code)) return code;
        if (value.Length == 3 && value.All(char.IsLetter)) return value.ToLowerInvariant();
        if (DisplayNames.TryGetValue(value, out string? named)) return named;
        return null;
    }

    private static string RequirePresignedUrl(string audioUrl)
    {
        if (string.IsNullOrWhiteSpace(audioUrl)
            || !Uri.TryCreate(audioUrl.Trim(), UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException(
                "The audio source must be an absolute https URL (a presigned GET) without embedded credentials.",
                nameof(audioUrl));
        }

        return audioUrl.Trim();
    }

    private static readonly Dictionary<string, string> LeadingTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "eng",
        ["it"] = "ita",
        ["es"] = "spa",
        ["fr"] = "fra",
        ["de"] = "deu",
        ["pt"] = "por",
        ["nl"] = "nld",
        ["pl"] = "pol",
        ["ru"] = "rus",
        ["uk"] = "ukr",
        ["ja"] = "jpn",
        ["ko"] = "kor",
        ["zh"] = "zho",
        ["ar"] = "ara",
        ["hi"] = "hin",
        ["tr"] = "tur",
        ["sv"] = "swe",
        ["da"] = "dan",
        ["fi"] = "fin",
        ["no"] = "nob",
        ["nb"] = "nob",
        ["el"] = "ell",
        ["cs"] = "ces",
        ["ro"] = "ron",
        ["hu"] = "hun",
        ["he"] = "heb",
        ["id"] = "ind",
        ["vi"] = "vie",
        ["th"] = "tha",
        ["ms"] = "msa",
        ["fa"] = "fas",
        ["bg"] = "bul",
        ["hr"] = "hrv",
        ["sk"] = "slk",
        ["sl"] = "slv",
        ["lt"] = "lit",
        ["lv"] = "lav",
        ["et"] = "est",
        ["ca"] = "cat"
    };

    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["english"] = "eng",
        ["italiano"] = "ita",
        ["italian"] = "ita",
        ["spanish"] = "spa",
        ["french"] = "fra",
        ["german"] = "deu",
        ["portuguese"] = "por",
        ["dutch"] = "nld",
        ["polish"] = "pol",
        ["russian"] = "rus",
        ["ukrainian"] = "ukr",
        ["japanese"] = "jpn",
        ["korean"] = "kor",
        ["chinese"] = "zho",
        ["arabic"] = "ara",
        ["hindi"] = "hin"
    };
}
