using Microsoft.Data.Sqlite;

namespace ReelBolt.Engine.Local;

/// <summary>A timeline row: the current document and its revision.</summary>
public sealed record TimelineRecord(
    Guid Id,
    Guid ProjectId,
    string Name,
    string DocumentJson,
    int Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A timeline without its document, as the list routes show it; <see cref="DeletedAt"/> is set only in the trash.</summary>
public sealed record TimelineSummary(
    Guid Id,
    string Name,
    int Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeletedAt);

/// <summary>One revision of the append-only ops log with whether a snapshot of that revision exists.</summary>
public sealed record TimelineHistoryEntry(int Revision, DateTimeOffset CreatedAt, string OpsJson, bool HasSnapshot);

/// <summary>A stored snapshot of a timeline revision.</summary>
public sealed record TimelineSnapshotRow(int Revision, string Cause, string? Name, DateTimeOffset CreatedAt);

/// <summary>How a revision commit ended.</summary>
public enum TimelineCommitStatus
{
    Committed,
    Conflict,
    Gone,
    Declined,
    NameChanged,
}

/// <summary>The outcome of one revision commit; <see cref="Revision"/> is the new revision when committed and the current one on a conflict.</summary>
public sealed record TimelineCommit(TimelineCommitStatus Status, int Revision);

/// <summary>Snapshot causes the store writes.</summary>
public static class TimelineSnapshotCause
{
    public const string Milestone = "milestone";
    public const string BeforeRestore = "beforeRestore";
    public const string Named = "named";
    public const string Auto = "auto";
    public const string BeforeProposal = "beforeProposal";
    public const string Idle = "idle";
    public const string Duplicate = "duplicate";
}

/// <summary>How a version write ended.</summary>
public enum TimelineVersionStatus
{
    Done,
    NotFound,
    CapReached,
}

/// <summary>The outcome of a version write; <see cref="Row"/> is the version when it was written.</summary>
public sealed record TimelineVersionOutcome(TimelineVersionStatus Status, TimelineSnapshotRow? Row = null);

/// <summary>The outcome of a restore: the summary when restored, or <see cref="LimitReached"/> when the project already holds the most live timelines.</summary>
public sealed record TimelineRestoreResult(TimelineSummary? Summary, bool LimitReached);

/// <summary>Timelines, their append-only ops log and snapshots; every write is one transaction.</summary>
public sealed class TimelineStore(LocalStore store)
{
    public static readonly TimeSpan TrashWindow = TimeSpan.FromDays(30);
    public const int MaxNamedVersions = 100;
    public const int PurgeBusySeconds = 1;
    public const int MaxAutomaticSnapshots = 200;
    public const int MilestoneInterval = 20;
    public static readonly TimeSpan IdleGap = TimeSpan.FromMinutes(2);

    private const int FileOwnerChunk = 400;

    public SegmentationRegistry Segmentation { get; } = new(store);

    public int PurgeExpired(DateTimeOffset now, int limit, Action? unreadable = null)
    {
        using var connection = store.Open();
        connection.DefaultTimeout = PurgeBusySeconds;

        using var transaction = connection.BeginTransaction(deferred: false);
        var cutoff = now - TrashWindow;
        var due = new List<(string Id, string DeletedAt, DateTimeOffset Parsed)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT id, deleted_at FROM timelines WHERE deleted_at IS NOT NULL";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var text = reader.GetString(1);
                if (!DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
                {
                    unreadable?.Invoke();
                    continue;
                }

                if (parsed <= cutoff)
                {
                    due.Add((reader.GetString(0), text, parsed));
                }
            }
        }

        var purged = 0;
        foreach (var (id, deletedAt, _) in due.OrderBy(entry => entry.Parsed).ThenBy(entry => entry.Id, StringComparer.Ordinal).Take(limit))
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM timelines WHERE id = $id AND deleted_at = $deleted";
            delete.Parameters.AddWithValue("$id", id);
            delete.Parameters.AddWithValue("$deleted", deletedAt);
            purged += delete.ExecuteNonQuery();
        }

        transaction.Commit();
        return purged;
    }

    public int CountLive(Guid projectId)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        return CountLive(connection, transaction, projectId);
    }

    public TimelineRecord Create(Guid projectId, string name, string documentJson, DateTimeOffset now)
    {
        var record = new TimelineRecord(Guid.NewGuid(), projectId, name, documentJson, 1, now, now);
        return Insert(record);
    }

    public TimelineRecord Insert(TimelineRecord record, string cause = TimelineSnapshotCause.Milestone) =>
        InsertCore(record, cause, null)!;

    public TimelineRecord? TryInsert(TimelineRecord record, int maxLive, string cause = TimelineSnapshotCause.Milestone) =>
        InsertCore(record, cause, maxLive);

    private TimelineRecord? InsertCore(TimelineRecord record, string cause, int? maxLive)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (maxLive is { } limit && CountLive(connection, transaction, record.ProjectId) >= limit)
        {
            return null;
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            """
            INSERT INTO timelines (id, project_id, name, document_json, revision, created_at, updated_at, deleted_at)
            VALUES ($id, $project, $name, $document, $revision, $created, $updated, NULL)
            """;
        insert.Parameters.AddWithValue("$id", record.Id.ToString());
        insert.Parameters.AddWithValue("$project", record.ProjectId.ToString());
        insert.Parameters.AddWithValue("$name", record.Name);
        insert.Parameters.AddWithValue("$document", record.DocumentJson);
        insert.Parameters.AddWithValue("$revision", record.Revision);
        insert.Parameters.AddWithValue("$created", record.CreatedAt.ToString("O"));
        insert.Parameters.AddWithValue("$updated", record.UpdatedAt.ToString("O"));
        insert.ExecuteNonQuery();
        WriteSnapshot(connection, transaction, record.Id, record.Revision, record.DocumentJson, cause, record.CreatedAt);
        transaction.Commit();
        return record;
    }

    private static int CountLive(SqliteConnection connection, SqliteTransaction transaction, Guid projectId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM timelines WHERE project_id = $project AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public TimelineRecord? FindById(Guid timelineId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, project_id, name, document_json, revision, created_at, updated_at
            FROM timelines WHERE id = $id AND deleted_at IS NULL
            """;
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRecord(reader) : null;
    }

    public TimelineRecord? Find(Guid projectId, Guid timelineId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, project_id, name, document_json, revision, created_at, updated_at
            FROM timelines WHERE id = $id AND project_id = $project AND deleted_at IS NULL
            """;
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRecord(reader) : null;
    }

    public IReadOnlyList<TimelineSummary> List(Guid projectId)
    {
        var summaries = ReadSummaries(projectId, deleted: false);
        return [.. summaries.OrderByDescending(t => t.UpdatedAt).ThenBy(t => t.Id.ToString("D"), StringComparer.Ordinal)];
    }

    public IReadOnlyList<TimelineSummary> ListDeleted(Guid projectId, DateTimeOffset now)
    {
        var cutoff = now - TrashWindow;
        return
        [
            .. ReadSummaries(projectId, deleted: true)
                .Where(t => t.DeletedAt > cutoff)
                .OrderByDescending(t => t.DeletedAt)
                .ThenBy(t => t.Id.ToString("D"), StringComparer.Ordinal),
        ];
    }

    private List<TimelineSummary> ReadSummaries(Guid projectId, bool deleted)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, name, revision, created_at, updated_at, deleted_at FROM timelines WHERE project_id = $project AND deleted_at IS "
            + (deleted ? "NOT NULL" : "NULL");
        command.Parameters.AddWithValue("$project", projectId.ToString());
        using var reader = command.ExecuteReader();
        var result = new List<TimelineSummary>();
        while (reader.Read())
        {
            DateTimeOffset? deletedAt = null;
            if (!reader.IsDBNull(5))
            {
                if (!DateTimeOffset.TryParse(reader.GetString(5), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsedDeleted))
                {
                    continue;
                }

                deletedAt = parsedDeleted;
            }

            result.Add(new TimelineSummary(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetInt32(2),
                DateTimeOffset.Parse(reader.GetString(3)),
                DateTimeOffset.Parse(reader.GetString(4)),
                deletedAt));
        }

        return result;
    }

    public bool Delete(Guid projectId, Guid timelineId, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE timelines SET deleted_at = $now, updated_at = $now, revision = revision + 1 WHERE id = $id AND project_id = $project AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        return command.ExecuteNonQuery() == 1;
    }

    public TimelineSummary? Restore(Guid projectId, Guid timelineId, DateTimeOffset now) =>
        RestoreWithin(projectId, timelineId, now, null).Summary;

    public TimelineRestoreResult RestoreWithin(Guid projectId, Guid timelineId, DateTimeOffset now, int? maxLive)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT deleted_at FROM timelines WHERE id = $id AND project_id = $project AND deleted_at IS NOT NULL";
        read.Parameters.AddWithValue("$id", timelineId.ToString());
        read.Parameters.AddWithValue("$project", projectId.ToString());
        if (read.ExecuteScalar() is not string deletedText
            || !DateTimeOffset.TryParse(deletedText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var deletedAt)
            || deletedAt <= now - TrashWindow)
        {
            return new TimelineRestoreResult(null, false);
        }

        if (maxLive is { } limit && CountLive(connection, transaction, projectId) >= limit)
        {
            return new TimelineRestoreResult(null, true);
        }

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE timelines SET deleted_at = NULL, updated_at = $now WHERE id = $id AND deleted_at = $deleted";
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$id", timelineId.ToString());
        update.Parameters.AddWithValue("$deleted", deletedText);
        if (update.ExecuteNonQuery() != 1)
        {
            return new TimelineRestoreResult(null, false);
        }

        using var summary = connection.CreateCommand();
        summary.Transaction = transaction;
        summary.CommandText = "SELECT id, name, revision, created_at, updated_at, deleted_at FROM timelines WHERE id = $id";
        summary.Parameters.AddWithValue("$id", timelineId.ToString());
        using var reader = summary.ExecuteReader();
        reader.Read();
        var restored = new TimelineSummary(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.GetInt32(2),
            DateTimeOffset.Parse(reader.GetString(3)),
            DateTimeOffset.Parse(reader.GetString(4)),
            null);
        reader.Close();
        transaction.Commit();
        return new TimelineRestoreResult(restored, false);
    }

    public bool Rename(Guid projectId, Guid timelineId, int expectedRevision, string name, string documentJson, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE timelines SET name = $name, document_json = $document, updated_at = $now WHERE id = $id AND project_id = $project AND revision = $revision AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$document", documentJson);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$revision", expectedRevision);
        return command.ExecuteNonQuery() == 1;
    }

    public TimelineVersionOutcome SaveVersion(Guid projectId, Guid timelineId, string cause, string? name, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT revision, document_json FROM timelines WHERE id = $id AND project_id = $project AND deleted_at IS NULL";
        read.Parameters.AddWithValue("$id", timelineId.ToString());
        read.Parameters.AddWithValue("$project", projectId.ToString());
        int revision;
        string document;
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read())
            {
                return new TimelineVersionOutcome(TimelineVersionStatus.NotFound);
            }

            revision = reader.GetInt32(0);
            document = reader.GetString(1);
        }

        var existing = ReadSnapshotRow(connection, transaction, timelineId, revision);
        var named = cause == TimelineSnapshotCause.Named;
        if (named && existing?.Name is null && NamedCount(connection, transaction, timelineId) >= MaxNamedVersions)
        {
            return new TimelineVersionOutcome(TimelineVersionStatus.CapReached);
        }

        if (existing is null)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                "INSERT INTO timeline_snapshots (timeline_id, revision, document_json, cause, name, created_at) VALUES ($id, $revision, $document, $cause, $name, $created)";
            insert.Parameters.AddWithValue("$id", timelineId.ToString());
            insert.Parameters.AddWithValue("$revision", revision);
            insert.Parameters.AddWithValue("$document", document);
            insert.Parameters.AddWithValue("$cause", cause);
            insert.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
            insert.Parameters.AddWithValue("$created", now.ToString("O"));
            insert.ExecuteNonQuery();
        }
        else if (named)
        {
            WriteVersionName(connection, transaction, timelineId, revision, name);
        }

        EnforceAutomaticCap(connection, transaction, timelineId);
        var row = ReadSnapshotRow(connection, transaction, timelineId, revision);
        transaction.Commit();
        return new TimelineVersionOutcome(TimelineVersionStatus.Done, row);
    }

    public TimelineVersionOutcome NameVersion(Guid timelineId, int revision, string name)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        if (ReadSnapshotRow(connection, transaction, timelineId, revision) is not { } existing)
        {
            return new TimelineVersionOutcome(TimelineVersionStatus.NotFound);
        }

        if (existing.Name is null && NamedCount(connection, transaction, timelineId) >= MaxNamedVersions)
        {
            return new TimelineVersionOutcome(TimelineVersionStatus.CapReached);
        }

        WriteVersionName(connection, transaction, timelineId, revision, name);
        var row = ReadSnapshotRow(connection, transaction, timelineId, revision);
        transaction.Commit();
        return new TimelineVersionOutcome(TimelineVersionStatus.Done, row);
    }

    public TimelineVersionOutcome UnnameVersion(Guid timelineId, int revision)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        if (ReadSnapshotRow(connection, transaction, timelineId, revision) is not { } existing)
        {
            return new TimelineVersionOutcome(TimelineVersionStatus.NotFound);
        }

        if (existing.Cause == TimelineSnapshotCause.Named || existing.Name is not null)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE timeline_snapshots SET name = NULL, cause = $cause WHERE timeline_id = $id AND revision = $revision";
            update.Parameters.AddWithValue("$cause", TimelineSnapshotCause.Auto);
            update.Parameters.AddWithValue("$id", timelineId.ToString());
            update.Parameters.AddWithValue("$revision", revision);
            update.ExecuteNonQuery();
        }

        var row = ReadSnapshotRow(connection, transaction, timelineId, revision);
        transaction.Commit();
        return new TimelineVersionOutcome(TimelineVersionStatus.Done, row);
    }

    public TimelineSnapshotRow? SnapshotRow(Guid timelineId, int revision)
    {
        using var connection = store.Open();
        return ReadSnapshotRow(connection, null, timelineId, revision);
    }

    private static TimelineSnapshotRow? ReadSnapshotRow(SqliteConnection connection, SqliteTransaction? transaction, Guid timelineId, int revision)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision, cause, name, created_at FROM timeline_snapshots WHERE timeline_id = $id AND revision = $revision";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new TimelineSnapshotRow(
                reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3)))
            : null;
    }

    private static int NamedCount(SqliteConnection connection, SqliteTransaction transaction, Guid timelineId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM timeline_snapshots WHERE timeline_id = $id AND name IS NOT NULL";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void WriteVersionName(SqliteConnection connection, SqliteTransaction transaction, Guid timelineId, int revision, string? name)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE timeline_snapshots SET name = $name, cause = $cause WHERE timeline_id = $id AND revision = $revision";
        command.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("$cause", TimelineSnapshotCause.Named);
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<TimelineHistoryEntry> History(Guid timelineId, int limit, int? before)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT o.revision, o.created_at, o.ops_json,
                   EXISTS (SELECT 1 FROM timeline_snapshots s WHERE s.timeline_id = o.timeline_id AND s.revision = o.revision)
                   OR o.revision = (SELECT revision FROM timelines WHERE id = o.timeline_id)
            FROM timeline_ops o
            WHERE o.timeline_id = $id AND ($before IS NULL OR o.revision < $before)
            ORDER BY o.revision DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$before", (object?)before ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var result = new List<TimelineHistoryEntry>();
        while (reader.Read())
        {
            result.Add(new TimelineHistoryEntry(reader.GetInt32(0), DateTimeOffset.Parse(reader.GetString(1)), reader.GetString(2), reader.GetInt64(3) != 0));
        }

        return result;
    }

    public IReadOnlyList<TimelineSnapshotRow> SnapshotRows(Guid timelineId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision, cause, name, created_at FROM timeline_snapshots WHERE timeline_id = $id ORDER BY revision DESC";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        using var reader = command.ExecuteReader();
        var result = new List<TimelineSnapshotRow>();
        while (reader.Read())
        {
            result.Add(new TimelineSnapshotRow(
                reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3))));
        }

        return result;
    }

    private static TimelineRecord ReadRecord(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            Guid.Parse(reader.GetString(1)),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            DateTimeOffset.Parse(reader.GetString(5)),
            DateTimeOffset.Parse(reader.GetString(6)));

    public TimelineCommit Commit(
        Guid timelineId,
        int baseRevision,
        string documentJson,
        string opsJson,
        string author,
        bool restore,
        DateTimeOffset now,
        Func<SqliteConnection, SqliteTransaction, bool>? beforeCommit = null,
        string? expectedName = null)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        var prior = ReadPrior(connection, transaction, timelineId, baseRevision);
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE timelines SET document_json = $document, revision = $next, updated_at = $updated
            WHERE id = $id AND revision = $base AND deleted_at IS NULL AND ($name IS NULL OR name = $name)
            """;
        update.Parameters.AddWithValue("$name", (object?)expectedName ?? DBNull.Value);
        update.Parameters.AddWithValue("$document", documentJson);
        update.Parameters.AddWithValue("$next", baseRevision + 1);
        update.Parameters.AddWithValue("$updated", now.ToString("O"));
        update.Parameters.AddWithValue("$id", timelineId.ToString());
        update.Parameters.AddWithValue("$base", baseRevision);
        if (update.ExecuteNonQuery() != 1)
        {
            var current = ReadRevision(connection, transaction, timelineId);
            transaction.Rollback();
            if (current is null)
            {
                return new TimelineCommit(TimelineCommitStatus.Gone, 0);
            }

            return new TimelineCommit(current.Value == baseRevision ? TimelineCommitStatus.NameChanged : TimelineCommitStatus.Conflict, current.Value);
        }

        using var log = connection.CreateCommand();
        log.Transaction = transaction;
        log.CommandText = "INSERT INTO timeline_ops (timeline_id, revision, ops_json, author, created_at) VALUES ($id, $revision, $ops, $author, $created)";
        log.Parameters.AddWithValue("$id", timelineId.ToString());
        log.Parameters.AddWithValue("$revision", baseRevision + 1);
        log.Parameters.AddWithValue("$ops", opsJson);
        log.Parameters.AddWithValue("$author", author);
        log.Parameters.AddWithValue("$created", now.ToString("O"));
        log.ExecuteNonQuery();
        if (prior is { } replaced)
        {
            var cause = restore ? TimelineSnapshotCause.BeforeRestore : now - replaced.UpdatedAt >= IdleGap ? TimelineSnapshotCause.Idle : null;
            if (cause is not null)
            {
                WriteSnapshot(connection, transaction, timelineId, baseRevision, replaced.DocumentJson, cause, now);
            }
        }

        if ((baseRevision + 1) % MilestoneInterval == 0)
        {
            WriteSnapshot(connection, transaction, timelineId, baseRevision + 1, documentJson, TimelineSnapshotCause.Milestone, now);
        }

        EnforceAutomaticCap(connection, transaction, timelineId);
        if (beforeCommit is not null && !beforeCommit(connection, transaction))
        {
            transaction.Rollback();
            return new TimelineCommit(TimelineCommitStatus.Declined, baseRevision);
        }

        transaction.Commit();
        return new TimelineCommit(TimelineCommitStatus.Committed, baseRevision + 1);
    }

    public IReadOnlyList<(int Revision, string OpsJson, string Author)> RecentOps(Guid timelineId, int limit)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision, ops_json, author FROM timeline_ops WHERE timeline_id = $id ORDER BY revision DESC LIMIT $limit";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var result = new List<(int, string, string)>();
        while (reader.Read())
        {
            result.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        result.Reverse();
        return result;
    }

    public IReadOnlyList<(int Revision, string OpsJson, string Author)> Ops(Guid timelineId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision, ops_json, author FROM timeline_ops WHERE timeline_id = $id ORDER BY revision";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        using var reader = command.ExecuteReader();
        var result = new List<(int, string, string)>();
        while (reader.Read())
        {
            result.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        return result;
    }

    public IReadOnlyList<(int Revision, string Cause, string? Name)> Snapshots(Guid timelineId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision, cause, name FROM timeline_snapshots WHERE timeline_id = $id ORDER BY revision";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        using var reader = command.ExecuteReader();
        var result = new List<(int, string, string?)>();
        while (reader.Read())
        {
            result.Add((reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return result;
    }

    public string? SnapshotDocument(Guid timelineId, int revision)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT document_json FROM timeline_snapshots WHERE timeline_id = $id AND revision = $revision";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        return command.ExecuteScalar() as string;
    }

    public (int Revision, string DocumentJson)? SnapshotBefore(Guid timelineId, int revision)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT revision, document_json FROM timeline_snapshots WHERE timeline_id = $id AND revision < $revision ORDER BY revision DESC LIMIT 1";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0), reader.GetString(1)) : null;
    }

    public IReadOnlyDictionary<Guid, Guid> FileOwners(IEnumerable<Guid> fileIds)
    {
        var owners = new Dictionary<Guid, Guid>();
        using var connection = store.Open();
        foreach (var chunk in fileIds.Distinct().Chunk(FileOwnerChunk))
        {
            using var command = connection.CreateCommand();
            var names = chunk.Select((_, index) => "$f" + index).ToArray();
            command.CommandText = $"SELECT id, project_id FROM files WHERE id IN ({string.Join(",", names)})";
            for (var index = 0; index < chunk.Length; index++)
            {
                command.Parameters.AddWithValue(names[index], chunk[index].ToString());
            }

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                owners[Guid.Parse(reader.GetString(0))] = Guid.Parse(reader.GetString(1));
            }
        }

        return owners;
    }

    public IReadOnlyDictionary<Guid, double> SourceSeconds(Guid projectId, IEnumerable<Guid> fileIds)
    {
        var seconds = new Dictionary<Guid, double>();
        using var connection = store.Open();
        foreach (var chunk in fileIds.Distinct().Chunk(FileOwnerChunk))
        {
            using var command = connection.CreateCommand();
            var names = chunk.Select((_, index) => "$f" + index).ToArray();
            command.CommandText = $"SELECT id, probe_json FROM files WHERE project_id = $project AND probe_json IS NOT NULL AND id IN ({string.Join(",", names)})";
            command.Parameters.AddWithValue("$project", projectId.ToString());
            for (var index = 0; index < chunk.Length; index++)
            {
                command.Parameters.AddWithValue(names[index], chunk[index].ToString());
            }

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (DurationOf(reader.GetString(1)) is { } value)
                {
                    seconds[Guid.Parse(reader.GetString(0))] = value;
                }
            }
        }

        return seconds;
    }

    private static double? DurationOf(string probeJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(probeJson);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("durationSec", out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.Number
                && value.TryGetDouble(out var seconds)
                && double.IsFinite(seconds)
                && seconds > 0
                    ? seconds
                    : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static void WriteSnapshot(
        SqliteConnection connection, SqliteTransaction transaction, Guid timelineId, int revision, string documentJson, string cause, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT OR IGNORE INTO timeline_snapshots (timeline_id, revision, document_json, cause, name, created_at)
            VALUES ($id, $revision, $document, $cause, NULL, $created)
            """;
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$document", documentJson);
        command.Parameters.AddWithValue("$cause", cause);
        command.Parameters.AddWithValue("$created", now.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static (string DocumentJson, DateTimeOffset UpdatedAt)? ReadPrior(SqliteConnection connection, SqliteTransaction transaction, Guid timelineId, int revision)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT document_json, updated_at FROM timelines WHERE id = $id AND revision = $revision AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), DateTimeOffset.Parse(reader.GetString(1))) : null;
    }

    private static void EnforceAutomaticCap(SqliteConnection connection, SqliteTransaction transaction, Guid timelineId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            DELETE FROM timeline_snapshots
            WHERE timeline_id = $id AND revision IN (
                SELECT revision FROM timeline_snapshots
                WHERE timeline_id = $id AND cause <> 'named' AND revision <> 1 AND (name IS NULL OR cause = 'beforeProposal')
                ORDER BY created_at, revision
                LIMIT MAX(0, (SELECT COUNT(*) FROM timeline_snapshots
                              WHERE timeline_id = $id AND cause <> 'named' AND revision <> 1 AND (name IS NULL OR cause = 'beforeProposal')) - $cap))
            """;
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$cap", MaxAutomaticSnapshots);
        command.ExecuteNonQuery();
    }

    private static int? ReadRevision(SqliteConnection connection, SqliteTransaction transaction, Guid timelineId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision FROM timelines WHERE id = $id AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        return command.ExecuteScalar() is long revision ? (int)revision : null;
    }
}
