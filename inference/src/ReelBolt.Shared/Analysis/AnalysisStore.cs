using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Analysis;

/// <summary>
/// The one address of a media source's analysis: its media token (<c>file:guid</c> or <c>step_result:guid</c>) plus the
/// lower-case hex SHA-256 of its bytes. A run (VideoAnalyze) and the editor's on-demand kinds name a source this one way,
/// so a pass written by either is the same entry for both. Pure; nothing here touches storage.
/// </summary>
public readonly record struct AnalysisAddress(string MediaRef, string Digest)
{
    /// <summary>True when the digest is 64 lower-case hex characters and the media token has a known prefix.</summary>
    public bool IsValid => IsDigest(Digest) && IsMediaRef(MediaRef);

    /// <summary>
    /// The stable storage-side key of one kind of this source: <c>analysis/{digest}/{kind}[.{language}]</c>. The digest
    /// leads, so the same bytes reached by another token still find the entry (the digest-keyed
    /// <see cref="MediaAnalysisResult"/> rows already work that way).
    /// </summary>
    public string KeyFor(string kind, string? language = null)
    {
        if (!IsValid) throw new InvalidOperationException("The analysis address is not valid.");
        string k = (kind ?? string.Empty).Trim().ToLowerInvariant();
        string lang = (language ?? string.Empty).Trim().ToLowerInvariant();
        return lang.Length == 0 || lang == "detect"
            ? FormattableString.Invariant($"analysis/{Digest}/{k}")
            : FormattableString.Invariant($"analysis/{Digest}/{k}.{lang}");
    }

    /// <summary>The one short alias of this source in tool answers (see <see cref="AnalysisAlias"/>).</summary>
    public string Alias => AnalysisAlias.For(this);

    public static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool IsMediaRef(string? value) =>
        value is not null
        && (value.StartsWith("file:", StringComparison.Ordinal) || value.StartsWith("step_result:", StringComparison.Ordinal))
        && Guid.TryParse(value[(value.IndexOf(':') + 1)..], out _);
}

/// <summary>
/// One alias scheme per source: <c>src-</c> plus the first eight hex characters of the digest. It depends on the bytes
/// only, so a tool answer in a run and in the editor name the same footage the same way, whichever token reached it.
/// </summary>
public static class AnalysisAlias
{
    public const string Prefix = "src-";
    public const int HexLength = 8;

    public static string For(AnalysisAddress address)
    {
        if (!AnalysisAddress.IsDigest(address.Digest)) throw new ArgumentException("A source needs a digest to have an alias.", nameof(address));
        return Prefix + address.Digest[..HexLength];
    }

    /// <summary>The alias of a digest, or null when the digest is not a SHA-256 hex string.</summary>
    public static string? ForDigest(string? digest) =>
        AnalysisAddress.IsDigest(digest) ? Prefix + digest![..HexLength] : null;

    /// <summary>The digest of the first of <paramref name="digests"/> that carries <paramref name="alias"/>; null when none or when the alias is ambiguous.</summary>
    public static string? Resolve(string? alias, IEnumerable<string> digests)
    {
        if (alias is null || !alias.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        string[] hits = digests.Where(d => ForDigest(d) == alias).Distinct(StringComparer.Ordinal).ToArray();
        return hits.Length == 1 ? hits[0] : null;
    }

    /// <summary>Lower-case hex SHA-256 of <paramref name="bytes"/>: the one digest function every writer uses.</summary>
    public static string DigestOf(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

/// <summary>
/// Which analysis kinds are on demand and free (they may start by themselves) and which is metered (never without the
/// person's agreement.
/// </summary>
public static class AnalysisStoreKinds
{
    /// <summary>Per-shot colour and brightness words (free).</summary>
    public const string ShotLook = MediaAnalysisKinds.ShotLook;

    /// <summary>The caption lines the file carries as a subtitle track (free).</summary>
    public const string SubtitleTrack = MediaAnalysisKinds.SubtitleTrack;

    /// <summary>Vision shot descriptions (metered: needs the person's agreement).</summary>
    public const string ShotCaptions = MediaAnalysisKinds.ShotCaptions;

    /// <summary>Every kind the store knows: now the same list as <see cref="MediaAnalysisKinds.All"/>.</summary>
    public static readonly IReadOnlyList<string> AllWithExtras = MediaAnalysisKinds.All;

    public static bool IsKnown(string kind) => AllWithExtras.Contains(kind);

    /// <summary>Free kinds may start themselves; the metered transcript never does.</summary>
    public static bool MayAutoStart(string kind) => IsKnown(kind) && !MediaAnalysisKinds.IsMetered(kind);

    /// <summary>
    /// Splits the missing kinds into the ones that may start by themselves (free) and the ones that need the person's
    /// agreement first (metered). Without <paramref name="consent"/> the transcript is never in <c>Start</c>; unknown words are dropped.
    /// </summary>
    public static (IReadOnlyList<string> Start, IReadOnlyList<string> NeedsConsent) PlanStart(IEnumerable<string> missing, bool consent)
    {
        List<string> start = [];
        List<string> ask = [];
        foreach (string kind in missing.Where(IsKnown).Distinct(StringComparer.Ordinal))
        {
            if (MayAutoStart(kind) || consent) start.Add(kind);
            else ask.Add(kind);
        }

        return (start, ask);
    }
}

/// <summary>
/// A missing analysis is a tool answer, not an exception: <c>{"ok":false,"reason":"no_analysis","kinds":[...]}</c>. The
/// editor host turns it into the existing 409 <c>PROPOSAL_NEEDS_ANALYSIS</c> prompt.
/// </summary>
public static class NoAnalysisAnswer
{
    public const string Reason = "no_analysis";
    public const string HostCode = "PROPOSAL_NEEDS_ANALYSIS";

    /// <summary>The tool answer naming the kinds that are missing (distinct, in the order given, unknown words dropped).</summary>
    public static string Json(IEnumerable<string> kinds, string? message = null, string? sourceDigest = null)
    {
        string[] named = kinds.Select(k => (k ?? string.Empty).Trim().ToLowerInvariant())
            .Where(AnalysisStoreKinds.IsKnown).Distinct(StringComparer.Ordinal).ToArray();
        JsonObject answer = new()
        {
            ["ok"] = false,
            ["reason"] = Reason,
            ["kinds"] = new JsonArray(named.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray())
        };
        // A metered kind never starts by itself: the answer names the ones that need the person's agreement first.
        string[] consent = named.Where(MediaAnalysisKinds.IsMetered).ToArray();
        // The one alias of the source (see AnalysisAlias), so the answer names the footage the same way in a run and in the editor.
        if (AnalysisAlias.ForDigest(sourceDigest) is { } alias) answer["source"] = alias;
        if (consent.Length > 0) answer["needsConsent"] = new JsonArray(consent.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
        if (!string.IsNullOrWhiteSpace(message)) answer["message"] = message;
        return answer.ToJsonString();
    }

    /// <summary>True, with the kinds, when <paramref name="toolAnswer"/> is a no-analysis answer. Any other text is not.</summary>
    public static bool TryParse(string? toolAnswer, out IReadOnlyList<string> kinds) => TryParse(toolAnswer, out kinds, out _);

    /// <summary>As above, with the plain message the tool gave (null when it gave none).</summary>
    public static bool TryParse(string? toolAnswer, out IReadOnlyList<string> kinds, out string? message)
    {
        kinds = [];
        message = null;
        if (string.IsNullOrWhiteSpace(toolAnswer)) return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(toolAnswer);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ok", out JsonElement ok) || ok.ValueKind != JsonValueKind.False
                || !root.TryGetProperty("reason", out JsonElement reason) || reason.GetString() != Reason)
                return false;
            List<string> found = [];
            if (root.TryGetProperty("kinds", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (JsonElement e in arr.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s && AnalysisStoreKinds.IsKnown(s)) found.Add(s);
            kinds = found;
            if (root.TryGetProperty("message", out JsonElement m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The 409 body the editor host answers with: the code and the kinds to analyse first.</summary>
    public static object HostBody(IReadOnlyList<string> kinds, string? message = null) => new
    {
        code = HostCode,
        message = (string.IsNullOrWhiteSpace(message) ? "Analyse this footage first (" + string.Join(", ", kinds) + ")." : message) + " You were not charged.",
        analysis = new { kinds, needsConsent = kinds.Where(MediaAnalysisKinds.IsMetered).ToArray() }
    };
}

/// <summary>
/// The gate at the store: an analysis of an output the project holds, or of content quarantined, is not read. Pure
/// decision over the stamps the caller already read; the caller keeps the marker read (<c>OutputGate</c>) and passes the
/// result.
/// </summary>
public static class AnalysisStoreGate
{
    /// <summary>
    /// True when a stored analysis may be served. <paramref name="quarantineMarker"/> is the project's marker (null when
    /// none); <paramref name="producedAt"/> are the stamps of the source and the analysis row. A missing stamp, or one at
    /// or before the marker plus the skew margin, may predate it and is not served.
    /// </summary>
    public static bool MayServe(bool outputHeld, DateTime? quarantineMarker, params DateTime?[] producedAt) =>
        !outputHeld && !ReelBolt.Shared.Storage.ContentQuarantineRule.Predates(quarantineMarker, producedAt);
}
