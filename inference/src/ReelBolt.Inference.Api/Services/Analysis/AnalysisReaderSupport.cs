using System.Globalization;
using System.Text.Json;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>The row and character bounds every analysis reader page obeys, and the cursor/window parsing they share.</summary>
public static class AnalysisReaderBounds
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    /// <summary>The most serialized characters one page carries, whether or not its row limit is reached.</summary>
    public const int MaxCharacters = 16000;

    public static bool TryWindow(double? fromSec, double? toSec, out double from, out double to, out string? refusal)
    {
        from = fromSec ?? double.NegativeInfinity;
        to = toSec ?? double.PositiveInfinity;
        refusal = null;
        if (fromSec is not null && (double.IsNaN(from) || double.IsInfinity(from)))
        {
            refusal = "fromSec must be a finite number.";
            return false;
        }

        if (toSec is not null && (double.IsNaN(to) || double.IsInfinity(to)))
        {
            refusal = "toSec must be a finite number.";
            return false;
        }

        if (!(to > from))
        {
            refusal = "toSec must be greater than fromSec.";
            return false;
        }

        return true;
    }

    public static bool TryLimit(int? requested, out int limit, out string? refusal)
    {
        refusal = null;
        if (requested is null)
        {
            limit = DefaultLimit;
            return true;
        }

        if (requested < 1)
        {
            limit = DefaultLimit;
            refusal = "limit must be at least 1.";
            return false;
        }

        limit = Math.Min(requested.Value, MaxLimit);
        return true;
    }

    public static bool TryCursor(string? cursor, out int offset, out string? refusal)
    {
        refusal = null;
        offset = 0;
        if (string.IsNullOrEmpty(cursor)) return true;
        if (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
        {
            offset = 0;
            refusal = "cursor is not a page cursor this reader gave.";
            return false;
        }

        return true;
    }

    public static (IReadOnlyList<T> Items, bool HasMore, string? NextCursor, bool OverCharacters) Take<T>(
        IReadOnlyList<T> items, int offset, int limit, Func<T, int> characters)
    {
        List<T> page = [];
        int used = 0;
        int index = Math.Min(offset, items.Count);
        while (index < items.Count && page.Count < limit)
        {
            int size = characters(items[index]);
            if (page.Count > 0 && used + size > MaxCharacters) break;
            page.Add(items[index]);
            used += size;
            index++;
        }

        bool overCharacters = used > MaxCharacters;
        bool hasMore = index < items.Count;
        return (page, hasMore, hasMore ? index.ToString(CultureInfo.InvariantCulture) : null, overCharacters);
    }

    public static int CharactersOf(JsonElement item) => item.GetRawText().Length;
}

/// <summary>The project access and media lookup both readers run before they answer, so a foreign project or media token is one notFound.</summary>
internal static class AnalysisReaderAccess
{
    internal sealed record Opening(string Status, MediaAnalysisAccess.Source? Source, Guid OrganizationId);

    internal static async Task<Opening> OpenAsync(
        InferenceApiDbContext db, IProjectAccessService projectAccess, Guid projectId, string mediaRef, CancellationToken ct)
    {
        ProjectAccessResult access = await projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Outcome == ProjectAccessOutcome.Forbidden)
            return new Opening(AnalysisAnswerStatus.Forbidden, null, Guid.Empty);
        if (access.Project?.OrganizationId is not { } organizationId)
            return new Opening(AnalysisAnswerStatus.NotFound, null, Guid.Empty);

        if (await MediaAnalysisAccess.IsHeldAsync(db, projectId, mediaRef, ct))
            return new Opening(AnalysisAnswerStatus.Unavailable, null, organizationId);
        MediaAnalysisAccess.SourceLookup lookup = await MediaAnalysisAccess.FindSourceAsync(db, projectId, mediaRef, ct);
        return lookup.Status == MediaAnalysisAccess.SourceStatus.Quarantined
            ? new Opening(AnalysisAnswerStatus.Unavailable, null, organizationId)
            : lookup.Source is null
                ? new Opening(AnalysisAnswerStatus.NotFound, null, organizationId)
                : new Opening("ok", lookup.Source, organizationId);
    }

    internal static bool IsInWindow(double startSec, double endSec, double from, double to) =>
        endSec > from && startSec < to;

    internal static bool IsInWindow(double timeSec, double from, double to) => timeSec >= from && timeSec < to;
}
