using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Workflows.VideoEvents;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// The one catalogue of every point a thing can attach to: the document's markers, and each clip's source media read
/// through the same on-demand analysis rows and the same <see cref="MediaAnalysisAccess"/> hold/quarantine gates every
/// other consumer uses. The document is flattened first, so media played inside a compound or multicam clip gets the
/// same output window a root clip gets. Output times are the mapping through the cut, one placement per enabled clip
/// playing the source; an anchor no clip plays is unplaced (<c>output: null</c>), never a guessed time.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ids are namespaced and permanent.</b> Every media anchor is <c>kind:{mediaKey}:{localId}</c>, where the media key
/// is the first sixteen hex of the media's analysis digest (or of a SHA-256 of the media token when no digest exists),
/// so the id never depends on what else the timeline plays. The internal id is kept (<c>e1</c>, <c>s3</c>, <c>w17</c>,
/// <c>g2</c>); silence and segmentation both use <c>g{n}</c> internally and the kind prefix namespaces them. A document
/// marker stays <c>marker:guid</c>. A published id is retired, never reused: a re-analysis that changes the digest
/// yields a new namespace rather than reviving the old id for different bytes.
/// </para>
/// <para>
/// <b>Honesty over emptiness.</b> A kind nobody analysed is reported <c>notAnalysed</c> with the call that would
/// produce it, a partial or older result is <c>degraded</c>, and a ready kind with no anchors is genuinely empty. The
/// state words are the engine's fixed wire strings, never a snake_case variant.
/// </para>
/// <para>
/// <b>One GET is bounded.</b> The project marker is read once, the result metadata for every row of a media is read in
/// one query, and at most <see cref="MaxMediaPerRequest"/> distinct media are read and reported; a timeline with more
/// sources reports the first ones only.
/// </para>
/// </remarks>
public static class TimelineAnchorCatalogue
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    /// <summary>The most distinct media one timeline GET reads and reports; the rest are left for a narrower request.</summary>
    public const int MaxMediaPerRequest = 32;

    /// <summary>Hex digits of the media key: 64 bits, so two files cannot share a namespace by accident.</summary>
    public const int MediaKeyHexLength = 16;

    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    /// <summary>Whether a media route could speak about the token at all.</summary>
    public enum MediaStatus
    {
        Ok,
        NotFound,
        Unavailable
    }

    public sealed record MediaAnchorsResult(MediaStatus Status, TimelineAnchorsResponse? Response);

    /// <summary>Every anchor on a timeline, mapped through its enabled clips, with the per-media honesty states.</summary>
    public static async Task<TimelineAnchorsResponse> ForTimelineAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, TimelineAnchorQuery query, CancellationToken ct)
    {
        double fps = FramesPerSecond(document.Settings);
        EditTimeline flattened = TimelineFlattener.Flatten(document);
        List<MediaClipWindow> windows = EnabledClipWindows(flattened, fps, out List<string> mediaRefs);
        ProjectOutputHoldState marker = await OutputGate.ReadAsync(db, projectId, ct);

        List<TimelineAnchor> anchors = [];
        List<TimelineAnchorMediaReport> media = [];
        foreach (string mediaRef in mediaRefs)
        {
            (MediaStatus status, MediaRead? read) = await ReadMediaAsync(db, projectId, mediaRef, marker, ct);
            if (status != MediaStatus.Ok || read is null) continue;

            List<MediaClipWindow> forMedia = windows.Where(w => w.MediaRef == mediaRef).ToList();
            foreach (TimelineAnchor anchor in read.Anchors)
            {
                IReadOnlyList<TimelineAnchorOutput> placements = MapPlacements(anchor.Source, forMedia);
                anchors.Add(anchor with
                {
                    Output = placements.Count > 0 ? placements[0] : null,
                    Placements = placements
                });
            }

            media.Add(new TimelineAnchorMediaReport(mediaRef, read.Kinds));
        }

        List<TimelineAnchor> markers = document.Markers.Select(m => MarkerAnchor(m, fps)).ToList();
        if (document.Markers.Count > 0)
            media.Add(new TimelineAnchorMediaReport(
                TimelineAnchorSource.TimelineRef,
                new Dictionary<string, TimelineAnchorKindState>
                {
                    [TimelineAnchorKinds.Marker] = new(TimelineAnchorKinds.Marker, TimelineAnchorStates.Ready)
                }));
        anchors.AddRange(markers);

        return Page(anchors, query, media);
    }

    /// <summary>Source-only anchors for one media token (no placements): the media's own analysis and its honesty states.</summary>
    public static async Task<MediaAnchorsResult> ForMediaAsync(
        InferenceApiDbContext db, Guid projectId, string mediaRef, TimelineAnchorQuery query, CancellationToken ct)
    {
        ProjectOutputHoldState marker = await OutputGate.ReadAsync(db, projectId, ct);
        (MediaStatus status, MediaRead? read) = await ReadMediaAsync(db, projectId, mediaRef, marker, ct);
        if (status != MediaStatus.Ok || read is null)
            return new MediaAnchorsResult(status, null);

        List<TimelineAnchor> anchors = read.Anchors
            .Select(a => a with { Output = null, Placements = [] })
            .ToList();
        Dictionary<string, TimelineAnchorKindState> kinds = new(read.Kinds)
        {
            [TimelineAnchorKinds.Marker] = NotAnalysed(
                TimelineAnchorKinds.Marker, "Markers live on a timeline document, not on a media file.")
        };

        return new MediaAnchorsResult(
            MediaStatus.Ok,
            Page(anchors, query, [new TimelineAnchorMediaReport(mediaRef, kinds)]));
    }

    /// <summary>The cursor token is the base64 of the page offset, so a page is stable for the same filter set.</summary>
    public static string EncodeCursor(int offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"o:{offset}"));

    public static bool TryDecodeCursor(string? cursor, out int offset)
    {
        offset = 0;
        if (string.IsNullOrEmpty(cursor)) return true;
        try
        {
            string text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            if (!text.StartsWith("o:", StringComparison.Ordinal) ||
                !int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed) ||
                parsed < 0)
                return false;
            offset = parsed;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed record MediaRead(IReadOnlyList<TimelineAnchor> Anchors, IReadOnlyDictionary<string, TimelineAnchorKindState> Kinds);

    private sealed record AnalysisResultMeta(string Digest, string? SummaryJson, DateTime CreatedAt);

    private sealed record KindReadContext(
        InferenceApiDbContext Db,
        Guid ProjectId,
        ProjectOutputHoldState Marker,
        IReadOnlyDictionary<Guid, AnalysisResultMeta> Results,
        DateTime Now);

    private sealed record MediaClipWindow(
        string MediaRef,
        double RecordInSec,
        double RecordOutSec,
        double SourceInSec,
        double SourceOutSec,
        double Rate,
        bool Reverse,
        bool Hold);

    private static async Task<(MediaStatus Status, MediaRead? Read)> ReadMediaAsync(
        InferenceApiDbContext db, Guid projectId, string mediaRef, ProjectOutputHoldState marker, CancellationToken ct)
    {
        MediaAnalysisAccess.SourceLookup lookup = await MediaAnalysisAccess.FindSourceAsync(db, projectId, mediaRef, ct);
        if (lookup.Status != MediaAnalysisAccess.SourceStatus.Found || lookup.Source is null)
            return (MediaStatus.NotFound, null);
        if (await MediaAnalysisAccess.IsHeldAsync(db, projectId, mediaRef, ct))
            return (MediaStatus.Unavailable, null);

        DateTime now = DateTime.UtcNow;
        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(db, projectId, mediaRef, ct);
        Dictionary<Guid, AnalysisResultMeta> results = await LoadResultMetaAsync(db, rows, ct);
        string mediaKey = MediaKey(rows, results, mediaRef);
        KindReadContext ctx = new(db, projectId, marker, results, now);
        List<TimelineAnchor> anchors = [];
        Dictionary<string, TimelineAnchorKindState> kinds = [];

        MediaAnalysisRequest? Row(string kind) =>
            rows.Where(r => r.Kind == kind).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();

        await AddEventsAsync(ctx, mediaRef, mediaKey, Row(MediaAnalysisKinds.Events), anchors, kinds, ct);
        await AddShotsAsync(ctx, mediaRef, mediaKey, Row(MediaAnalysisKinds.Shots), anchors, kinds, ct);
        await AddSilenceAsync(ctx, mediaRef, mediaKey, Row(MediaAnalysisKinds.Silence), anchors, kinds, ct);
        await AddBeatsAsync(ctx, mediaRef, mediaKey, Row(MediaAnalysisKinds.Beats), anchors, kinds, ct);
        await AddTranscriptAsync(ctx, mediaRef, mediaKey, Row(MediaAnalysisKinds.Transcript), anchors, kinds, ct);

        kinds[TimelineAnchorKinds.Gap] = NotAnalysed(
            TimelineAnchorKinds.Gap,
            "Explicit spacing gaps are not kept by the transcriber yet; use silence anchors, or re-run once the engine records gaps.");

        foreach (string kind in TimelineAnchorKinds.ArtifactBacked)
            kinds[kind] = NotAnalysed(
                kind,
                "This anchor kind comes from the run's VideoAnalyze artifact, not from the per-file analysis rows.");

        return (MediaStatus.Ok, new MediaRead(anchors, kinds));
    }

    private static async Task<Dictionary<Guid, AnalysisResultMeta>> LoadResultMetaAsync(
        InferenceApiDbContext db, IReadOnlyList<MediaAnalysisRequest> rows, CancellationToken ct)
    {
        Guid[] resultIds = rows.Where(r => r.ResultId is not null).Select(r => r.ResultId!.Value).Distinct().ToArray();
        if (resultIds.Length == 0) return [];

        Guid organizationId = rows[0].OrganizationId;
        var found = await db.MediaAnalysisResults.AsNoTracking()
            .Where(r => resultIds.Contains(r.Id) && r.OrganizationId == organizationId)
            .Select(r => new { r.Id, r.Digest, r.SummaryJson, r.CreatedAt })
            .ToListAsync(ct);

        return found.ToDictionary(r => r.Id, r => new AnalysisResultMeta(r.Digest, r.SummaryJson, r.CreatedAt));
    }

    private static async Task AddEventsAsync(
        KindReadContext ctx, string mediaRef, string mediaKey, MediaAnalysisRequest? row,
        List<TimelineAnchor> anchors, Dictionary<string, TimelineAnchorKindState> kinds, CancellationToken ct)
    {
        const string kind = TimelineAnchorKinds.Event;
        if (row is null)
        {
            kinds[kind] = NotAnalysed(kind, AnalysisHint(ctx.ProjectId, mediaRef, MediaAnalysisKinds.Events));
            return;
        }

        (TimelineAnchorKindState state, string? json) = await ReadKindAsync(ctx, row, kind, ct);
        if (json is null)
        {
            kinds[kind] = state;
            return;
        }

        AnalysisEventsResult? result;
        try
        {
            result = JsonSerializer.Deserialize<AnalysisEventsResult>(json, Json);
        }
        catch (JsonException)
        {
            kinds[kind] = new(kind, TimelineAnchorStates.Degraded, "The stored events result could not be read; run event detection again.", true);
            return;
        }

        if (result is null)
        {
            kinds[kind] = new(kind, TimelineAnchorStates.Degraded, "The stored events result is empty; run event detection again.", true);
            return;
        }

        if (result.Version != MediaAnalysisJson.EventsVersion)
        {
            kinds[kind] = new(
                kind,
                TimelineAnchorStates.Degraded,
                "The stored events came from an older detector; run event detection again to publish current anchors.",
                true);
            return;
        }

        double fps = result.Fps > 0 ? result.Fps : 1;
        for (int i = 0; i < result.Events.Count; i++)
        {
            AnalysisEvent e = result.Events[i];
            string id = string.IsNullOrWhiteSpace(e.Id) ? $"e{i + 1}" : e.Id;
            VideoEventType? type = VideoEventWords.ParseType(e.Type);
            string? what = type is null
                ? null
                : VideoEventWords.What(
                    type.Value, e.Frame, e.EndFrame,
                    e.Region is null ? null : new VideoEventRegion(e.Region.X, e.Region.Y, e.Region.W, e.Region.H),
                    e.Direction, e.Speed);

            double end = e.EndFrame is { } endFrame && endFrame > e.Frame ? endFrame / fps : e.TimeSec;
            anchors.Add(new TimelineAnchor(
                Particular(kind, mediaKey, id),
                kind,
                what ?? (type is null ? e.Type : VideoEventWords.TypeWord(type.Value)),
                new TimelineAnchorSource(mediaRef, e.TimeSec, Math.Max(e.TimeSec, end), e.Frame),
                null,
                e.Confidence,
                e.Strength,
                result.Degraded));
        }

        kinds[kind] = result.Degraded
            ? new(kind, TimelineAnchorStates.Degraded, "Part of the event detection failed; some events are missing.", true)
            : new(kind, TimelineAnchorStates.Ready);
    }

    private static async Task AddShotsAsync(
        KindReadContext ctx, string mediaRef, string mediaKey, MediaAnalysisRequest? row,
        List<TimelineAnchor> anchors, Dictionary<string, TimelineAnchorKindState> kinds, CancellationToken ct)
    {
        const string kind = TimelineAnchorKinds.Shot;
        if (row is null)
        {
            kinds[kind] = NotAnalysed(kind, AnalysisHint(ctx.ProjectId, mediaRef, MediaAnalysisKinds.Shots));
            return;
        }

        (TimelineAnchorKindState state, string? json) = await ReadKindAsync(ctx, row, kind, ct);
        if (json is null)
        {
            kinds[kind] = state;
            return;
        }

        AnalysisShotsResult? result;
        try
        {
            result = JsonSerializer.Deserialize<AnalysisShotsResult>(json, Json);
        }
        catch (JsonException)
        {
            kinds[kind] = new(kind, TimelineAnchorStates.Degraded, "The stored shots result could not be read; run shot detection again.", true);
            return;
        }

        if (result is null)
        {
            kinds[kind] = new(kind, TimelineAnchorStates.Degraded, "The stored shots result is empty; run shot detection again.", true);
            return;
        }

        for (int i = 0; i < result.Shots.Count; i++)
        {
            AnalysisRange shot = result.Shots[i];
            anchors.Add(new TimelineAnchor(
                Particular(kind, mediaKey, $"s{i + 1}"),
                kind,
                $"Shot {i + 1}",
                new TimelineAnchorSource(mediaRef, Math.Min(shot.StartSec, shot.EndSec), Math.Max(shot.StartSec, shot.EndSec)),
                null));
        }

        kinds[kind] = result.Truncated
            ? new(kind, TimelineAnchorStates.Degraded, "Only the first shots were kept; the result was cut short.", true)
            : new(kind, TimelineAnchorStates.Ready);
    }

    private static async Task AddSilenceAsync(
        KindReadContext ctx, string mediaRef, string mediaKey, MediaAnalysisRequest? row,
        List<TimelineAnchor> anchors, Dictionary<string, TimelineAnchorKindState> kinds, CancellationToken ct)
    {
        const string kind = TimelineAnchorKinds.Silence;
        if (row is null)
        {
            kinds[kind] = NotAnalysed(kind, AnalysisHint(ctx.ProjectId, mediaRef, MediaAnalysisKinds.Silence));
            return;
        }

        (TimelineAnchorKindState state, string? json) = await ReadKindAsync(ctx, row, kind, ct);
        if (json is null)
        {
            kinds[kind] = state;
            return;
        }

        AnalysisSilenceResult? result;
        try
        {
            result = JsonSerializer.Deserialize<AnalysisSilenceResult>(json, Json);
        }
        catch (JsonException)
        {
            kinds[kind] = new(kind, TimelineAnchorStates.Degraded, "The stored silence result could not be read; run silence detection again.", true);
            return;
        }

        if (result is null)
        {
            kinds[kind] = new(kind, TimelineAnchorStates.Degraded, "The stored silence result is empty; run silence detection again.", true);
            return;
        }

        for (int i = 0; i < result.Ranges.Count; i++)
        {
            AnalysisRange range = result.Ranges[i];
            anchors.Add(new TimelineAnchor(
                Particular(kind, mediaKey, $"g{i + 1}"),
                kind,
                $"Silence {i + 1}",
                new TimelineAnchorSource(mediaRef, Math.Min(range.StartSec, range.EndSec), Math.Max(range.StartSec, range.EndSec)),
                null));
        }

        kinds[kind] = result.Truncated
            ? new(kind, TimelineAnchorStates.Degraded, "Only the first silences were kept; the result was cut short.", true)
            : new(kind, TimelineAnchorStates.Ready);
    }

    private static async Task AddBeatsAsync(
        KindReadContext ctx, string mediaRef, string mediaKey, MediaAnalysisRequest? row,
        List<TimelineAnchor> anchors, Dictionary<string, TimelineAnchorKindState> kinds, CancellationToken ct)
    {
        string beatKind = TimelineAnchorKinds.Beat;
        string downbeatKind = TimelineAnchorKinds.Downbeat;
        if (row is null)
        {
            string hint = AnalysisHint(ctx.ProjectId, mediaRef, MediaAnalysisKinds.Beats);
            kinds[beatKind] = NotAnalysed(beatKind, hint);
            kinds[downbeatKind] = NotAnalysed(downbeatKind, hint);
            return;
        }

        (TimelineAnchorKindState state, string? json) = await ReadKindAsync(ctx, row, beatKind, ct);
        if (json is null)
        {
            kinds[beatKind] = state;
            kinds[downbeatKind] = state with { Kind = downbeatKind };
            return;
        }

        AnalysisBeatsResult? result;
        try
        {
            result = JsonSerializer.Deserialize<AnalysisBeatsResult>(json, Json);
        }
        catch (JsonException)
        {
            TimelineAnchorKindState failed = new(beatKind, TimelineAnchorStates.Degraded, "The stored beat result could not be read; run beat detection again.", true);
            kinds[beatKind] = failed;
            kinds[downbeatKind] = failed with { Kind = downbeatKind };
            return;
        }

        if (result is null)
        {
            TimelineAnchorKindState failed = new(beatKind, TimelineAnchorStates.Degraded, "The stored beat result is empty; run beat detection again.", true);
            kinds[beatKind] = failed;
            kinds[downbeatKind] = failed with { Kind = downbeatKind };
            return;
        }

        int beatsPerBar = Math.Max(1, result.BeatsPerBar);
        int firstDown = result.FirstDownbeatIndex;
        int downbeats = 0;
        for (int i = 0; i < result.BeatTimesSec.Count; i++)
        {
            double time = result.BeatTimesSec[i];
            double confidence = double.IsFinite(result.Confidence) ? result.Confidence : double.NaN;
            double? score = double.IsNaN(confidence) ? null : confidence;
            anchors.Add(new TimelineAnchor(
                Particular(beatKind, mediaKey, $"{i + 1}"),
                beatKind,
                $"Beat {i + 1}",
                new TimelineAnchorSource(mediaRef, time, time),
                null,
                score));

            if (i >= firstDown && (i - firstDown) % beatsPerBar == 0)
            {
                downbeats++;
                anchors.Add(new TimelineAnchor(
                    Particular(downbeatKind, mediaKey, $"{downbeats}"),
                    downbeatKind,
                    $"Downbeat {downbeats}",
                    new TimelineAnchorSource(mediaRef, time, time),
                    null,
                    score));
            }
        }

        string? beatHint = result.Steady ? null : "The tempo is not steady; beats are approximate.";
        kinds[beatKind] = beatHint is null
            ? new(beatKind, TimelineAnchorStates.Ready)
            : new(beatKind, TimelineAnchorStates.Degraded, beatHint, false);
        kinds[downbeatKind] = beatHint is null
            ? new(downbeatKind, TimelineAnchorStates.Ready)
            : new(downbeatKind, TimelineAnchorStates.Degraded, beatHint, false);
    }

    private static async Task AddTranscriptAsync(
        KindReadContext ctx, string mediaRef, string mediaKey, MediaAnalysisRequest? row,
        List<TimelineAnchor> anchors, Dictionary<string, TimelineAnchorKindState> kinds, CancellationToken ct)
    {
        string speechKind = TimelineAnchorKinds.Speech;
        string wordKind = TimelineAnchorKinds.Word;
        kinds[speechKind] = NotAnalysed(speechKind, SpeechHint);

        if (row is null)
        {
            kinds[wordKind] = NotAnalysed(wordKind, AnalysisHint(ctx.ProjectId, mediaRef, MediaAnalysisKinds.Transcript));
            return;
        }

        (TimelineAnchorKindState state, string? json) = await ReadKindAsync(ctx, row, wordKind, ct);
        if (json is null)
        {
            kinds[wordKind] = state;
            return;
        }

        AnalysisTranscriptResult? result;
        try
        {
            result = JsonSerializer.Deserialize<AnalysisTranscriptResult>(json, Json);
        }
        catch (JsonException)
        {
            kinds[wordKind] = new(wordKind, TimelineAnchorStates.Degraded, "The stored transcript could not be read; transcribe the file again.", true);
            return;
        }

        if (result is null)
        {
            kinds[wordKind] = new(wordKind, TimelineAnchorStates.Degraded, "The stored transcript is empty; transcribe the file again.", true);
            return;
        }

        List<AnalysisWord> words = result.Words
            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .OrderBy(w => w.StartSec)
            .ToList();

        for (int i = 0; i < words.Count; i++)
        {
            AnalysisWord word = words[i];
            anchors.Add(new TimelineAnchor(
                Particular(wordKind, mediaKey, $"w{i + 1}"),
                wordKind,
                word.Text.Trim(),
                new TimelineAnchorSource(mediaRef, Math.Min(word.StartSec, word.EndSec), Math.Max(word.StartSec, word.EndSec)),
                null,
                Degraded: word.Estimated));
        }

        kinds[wordKind] = result.Truncated
            ? new(wordKind, TimelineAnchorStates.Degraded, "Only part of the transcript was kept; the rest was cut short.", true)
            : new(wordKind, TimelineAnchorStates.Ready);
    }

    private const string NoStoredResult = "none";

    private static async Task<(TimelineAnchorKindState State, string? Json)> ReadKindAsync(
        KindReadContext ctx, MediaAnalysisRequest row, string publicKind, CancellationToken ct)
    {
        AnalysisResultMeta? meta = row.ResultId is { } id && ctx.Results.TryGetValue(id, out AnalysisResultMeta? found)
            ? found
            : null;

        string state = row.State;
        string? reason = row.Reason;
        bool outdated = false;
        if (state is MediaAnalysisStates.Queued or MediaAnalysisStates.Running && ctx.Now - row.UpdatedAt >= MediaAnalysisAccess.StaleAfter)
        {
            state = MediaAnalysisStates.Failed;
            reason = MediaAnalysisAccess.TimedOutReason;
        }
        else if (state == MediaAnalysisStates.Ready)
        {
            if (meta?.SummaryJson is null)
                state = NoStoredResult;
            else if (row.Kind == MediaAnalysisKinds.Events && !MediaAnalysisJson.EventsAreCurrent(meta.SummaryJson))
                outdated = true;
        }

        if (state != MediaAnalysisStates.Ready)
            return (new(publicKind, WireState(state), reason, outdated), null);

        if (!MediaAnalysisAccess.MayServe(false, ctx.Marker, row, meta?.CreatedAt))
            return (new(publicKind, TimelineAnchorStates.Degraded, "The stored analysis is withheld; nothing is served from it.", true), null);

        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(ctx.Db, row, ct);
        if (json is null)
            return (new(publicKind, TimelineAnchorStates.NotFound, "The stored result is gone; run the analysis again."), null);

        return (new(publicKind, TimelineAnchorStates.Ready, null, outdated), json);
    }

    private static string WireState(string state) => state switch
    {
        MediaAnalysisStates.Queued or MediaAnalysisStates.Running or MediaAnalysisStates.Pending or MediaAnalysisStates.Claimed =>
            TimelineAnchorStates.Working,
        MediaAnalysisStates.Failed => TimelineAnchorStates.Failed,
        MediaAnalysisStates.Ready => TimelineAnchorStates.Ready,
        NoStoredResult => TimelineAnchorStates.NotFound,
        _ => TimelineAnchorStates.Unavailable
    };

    private const string SpeechHint =
        "Speech units carry the run's VideoAnalyze artifact ids (VideoAnalysisSegment t{n}); the per-file transcript has words only. Run a video analysis to publish them.";

    private static string Particular(string kind, string mediaKey, string localId) => $"{kind}:{mediaKey}:{localId}";

    private static string MediaKey(
        IReadOnlyList<MediaAnalysisRequest> rows, IReadOnlyDictionary<Guid, AnalysisResultMeta> results, string mediaRef)
    {
        string? digest = rows.Select(r => r.Digest)
            .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && d.Length >= MediaKeyHexLength);
        if (digest is null)
        {
            digest = rows
                .Where(r => r.ResultId is { } id && results.TryGetValue(id, out AnalysisResultMeta? meta) &&
                            !string.IsNullOrWhiteSpace(meta.Digest) && meta.Digest.Length >= MediaKeyHexLength)
                .OrderByDescending(r => results[r.ResultId!.Value].CreatedAt)
                .Select(r => results[r.ResultId!.Value].Digest)
                .FirstOrDefault();
        }

        if (!string.IsNullOrWhiteSpace(digest) && digest.Length >= MediaKeyHexLength)
            return digest[..MediaKeyHexLength].ToLowerInvariant();
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(mediaRef)))[..MediaKeyHexLength].ToLowerInvariant();
    }

    private static string AnalysisHint(Guid projectId, string mediaRef, string analysisKind) =>
        $"Run it: POST /api/v1/projects/{projectId}/media/{mediaRef}/analysis with {{\"kinds\":[\"{analysisKind}\"]}}.";

    private static TimelineAnchorKindState NotAnalysed(string kind, string hint) =>
        new(kind, TimelineAnchorStates.NotAnalysed, hint);

    private static double FramesPerSecond(EditTimelineSettings settings)
    {
        Rational rate = settings.Rate;
        double fps = rate.Den > 0 ? (double)rate.Num / rate.Den : 0;
        return fps > 0 ? fps : 30;
    }

    private static TimelineAnchor MarkerAnchor(Marker marker, double fps)
    {
        double start = marker.Frame / fps;
        double end = (marker.Frame + Math.Max(0, marker.DurationFrames ?? 0)) / fps;
        TimelineAnchorOutput output = new(start, end);
        return new TimelineAnchor(
            $"{TimelineAnchorKinds.Marker}:{marker.Id}",
            TimelineAnchorKinds.Marker,
            string.IsNullOrWhiteSpace(marker.Name) ? marker.Note ?? "Marker" : marker.Name,
            new TimelineAnchorSource(TimelineAnchorSource.TimelineRef, start, end, marker.Frame),
            output,
            Placements: [output]);
    }

    private static string? MediaRefOf(AssetRef? asset) => asset switch
    {
        { Kind: AssetRefKind.ProjectFile, ProjectFileId: { } fileId } => $"file:{fileId}",
        { Kind: AssetRefKind.StepResult, StepResultId: { } stepResultId } => $"step_result:{stepResultId}",
        _ => null
    };

    private static List<MediaClipWindow> EnabledClipWindows(EditTimeline document, double fps, out List<string> mediaRefs)
    {
        List<string> refs = [];
        List<MediaClipWindow> windows = [];
        HashSet<MediaClipWindow> seen = [];
        foreach (Track track in document.Tracks)
        {
            foreach (MediaClip clip in track.Items.OfType<MediaClip>())
            {
                if (MediaRefOf(clip.AssetRef) is not { } mediaRef) continue;
                if (refs.Count < MaxMediaPerRequest && !refs.Contains(mediaRef)) refs.Add(mediaRef);
                if (!track.Enabled || !clip.Enabled) continue;

                double rate = clip.PlaybackRate > 0 && double.IsFinite(clip.PlaybackRate) ? clip.PlaybackRate : 1;
                double sourceIn = clip.SourceIn / fps;
                double sourceOut = sourceIn + (clip.RecordOut - clip.RecordIn) / fps * rate;
                MediaClipWindow window = new(
                    mediaRef,
                    clip.RecordIn / fps,
                    clip.RecordOut / fps,
                    sourceIn,
                    sourceOut,
                    rate,
                    clip.Reverse,
                    clip.Hold);
                if (seen.Add(window)) windows.Add(window);
            }
        }

        mediaRefs = refs;
        return windows;
    }

    private static IReadOnlyList<TimelineAnchorOutput> MapPlacements(
        TimelineAnchorSource source, IReadOnlyList<MediaClipWindow> windows)
    {
        double sourceStart = Math.Min(source.StartSec, source.EndSec);
        double sourceEnd = Math.Max(source.StartSec, source.EndSec);
        List<TimelineAnchorOutput> placements = [];
        foreach (MediaClipWindow window in windows)
        {
            double from = Math.Max(sourceStart, window.SourceInSec);
            double to = Math.Min(sourceEnd, window.SourceOutSec);
            if (to < from) continue;

            if (window.Hold)
            {
                if (window.SourceInSec >= sourceStart - 1e-9 && window.SourceInSec <= sourceEnd + 1e-9)
                    placements.Add(new TimelineAnchorOutput(window.RecordInSec, window.RecordOutSec));
                continue;
            }

            double offset = window.Rate > 0 ? window.Rate : 1;
            double first = window.Reverse
                ? window.RecordOutSec - (from - window.SourceInSec) / offset
                : window.RecordInSec + (from - window.SourceInSec) / offset;
            double second = window.Reverse
                ? window.RecordOutSec - (to - window.SourceInSec) / offset
                : window.RecordInSec + (to - window.SourceInSec) / offset;

            double start = Math.Clamp(Math.Min(first, second), window.RecordInSec, window.RecordOutSec);
            double end = Math.Clamp(Math.Max(first, second), window.RecordInSec, window.RecordOutSec);
            placements.Add(new TimelineAnchorOutput(start, end));
        }

        return placements;
    }

    private static TimelineAnchorsResponse Page(
        List<TimelineAnchor> anchors,
        TimelineAnchorQuery query,
        IReadOnlyList<TimelineAnchorMediaReport>? media = null)
    {
        IEnumerable<TimelineAnchor> filtered = ApplyFilters(anchors, query);
        List<TimelineAnchor> ordered = filtered
            .OrderBy(a => a.Source.StartSec)
            .ThenBy(a => a.Kind, StringComparer.Ordinal)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToList();

        TryDecodeCursor(query.Cursor, out int offset);
        int limit = Math.Clamp(query.Limit ?? DefaultLimit, 1, MaxLimit);
        List<TimelineAnchor> page = ordered.Skip(offset).Take(limit).ToList();
        string? next = offset + page.Count < ordered.Count ? EncodeCursor(offset + page.Count) : null;

        return new TimelineAnchorsResponse(page, media ?? [], next);
    }

    private static IEnumerable<TimelineAnchor> ApplyFilters(IEnumerable<TimelineAnchor> anchors, TimelineAnchorQuery query)
    {
        HashSet<string>? kinds = query.Kinds is { Count: > 0 }
            ? query.Kinds.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        bool byOutput = string.Equals(query.Clock, TimelineAnchorQuery.OutputClock, StringComparison.OrdinalIgnoreCase);
        bool hasWindow = query.FromSec is not null || query.ToSec is not null;
        double from = query.FromSec ?? double.NegativeInfinity;
        double to = query.ToSec ?? double.PositiveInfinity;
        if (from > to) (from, to) = (to, from);

        foreach (TimelineAnchor anchor in anchors)
        {
            if (kinds is not null && !kinds.Contains(anchor.Kind)) continue;
            if (query.MinConfidence is { } min && (anchor.Confidence is not { } confidence || confidence < min)) continue;
            if (!string.IsNullOrWhiteSpace(query.Q) &&
                !anchor.Label.Contains(query.Q, StringComparison.OrdinalIgnoreCase)) continue;

            if (hasWindow)
            {
                bool overlaps = byOutput
                    ? (anchor.Placements ?? []).Any(p => Overlaps(p.StartSec, p.EndSec, from, to))
                    : Overlaps(anchor.Source.StartSec, anchor.Source.EndSec, from, to);
                if (!overlaps) continue;
            }

            yield return anchor;
        }
    }

    private static bool Overlaps(double start, double end, double from, double to) =>
        Math.Max(start, end) >= from && Math.Min(start, end) <= to;
}
