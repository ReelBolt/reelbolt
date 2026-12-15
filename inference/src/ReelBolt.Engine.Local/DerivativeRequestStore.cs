namespace ReelBolt.Engine.Local;

/// <summary>The derivative kinds an editor may ask for; the local engine makes the ones in <see cref="ProducedDerivativeKinds"/> and answers the others as not needed.</summary>
public static class DerivativeKinds
{
    public static readonly IReadOnlyList<string> Default =
        ["proxy", "waveform", "waveformPeaks", "thumbnail", "filmstrip", "keyframeIndex", "stills"];

    public static readonly IReadOnlyList<string> All = [.. Default, "stabilizedProxy"];

    public static string? Canonical(string? kind) =>
        All.FirstOrDefault(known => string.Equals(known, kind, StringComparison.Ordinal));
}

/// <summary>Records which derivatives were asked for per source file; a repeated ask for the same file and kind adds no row.</summary>
public sealed class DerivativeRequestStore(LocalStore store)
{
    /// <summary>Records the kinds not yet asked for this file and returns how many were new.</summary>
    public int Record(Guid projectId, Guid fileId, IEnumerable<string> kinds, string requestedBy, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        var added = 0;
        foreach (var kind in kinds.Distinct(StringComparer.Ordinal))
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT OR IGNORE INTO derivative_requests (file_id, project_id, kind, requested_by, requested_at)
                VALUES ($file, $project, $kind, $by, $at)
                """;
            command.Parameters.AddWithValue("$file", fileId.ToString());
            command.Parameters.AddWithValue("$project", projectId.ToString());
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$by", requestedBy);
            command.Parameters.AddWithValue("$at", now.ToString("O"));
            added += command.ExecuteNonQuery();
        }

        transaction.Commit();
        return added;
    }
}
