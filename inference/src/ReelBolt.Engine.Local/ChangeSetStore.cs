using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Local;

/// <summary>The states a change set moves through; stored by name.</summary>
public static class ChangeSetStatus
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Expired = "expired";
}

/// <summary>One staged edit: a batch of ops against a base revision that a person accepts or rejects.</summary>
public sealed record ChangeSetRecord(
    Guid Id,
    Guid TimelineId,
    string Status,
    string OpsJson,
    string UndoJson,
    string Author,
    string? Rationale,
    int BaseRevision,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy,
    DateTimeOffset? UndoneAt);

/// <summary>Why a change set operation did not succeed.</summary>
public enum ChangeSetFailure
{
    None,
    NotFound,
    NotPending,
    BaseRevisionRequired,
    Stale,
    SetBehind,
    SeenMismatch,
    OpRefused,
    Invalid,
    DocumentTooLarge,
    SetTooLarge,
    Unreadable,
    HasOps,
    Busy,
    NotAccepted,
    AlreadyUndone,
    NotApplied,
    UndoUnavailable,
    ActionCap,
}

/// <summary>The result of a change set operation; <see cref="Revision"/> is the new revision on success and the current one on a revision refusal.</summary>
public sealed record ChangeSetOutcome(
    ChangeSetFailure Failure,
    ChangeSetRecord? ChangeSet = null,
    int Revision = 0,
    int Count = 0,
    PrimitiveRefusal? OpRefusal = null,
    IReadOnlyList<(string Path, string Message)>? Violations = null,
    string? State = null,
    int Seen = 0,
    bool Already = false)
{
    public bool Ok => Failure == ChangeSetFailure.None;
}

/// <summary>Stages edits as change sets; the agent tool server uses this to propose edits without touching the timeline.</summary>
public interface IChangeSetStore
{
    /// <summary>Stages <paramref name="ops"/> against the timeline's current revision (or refuses when they do not apply or the result is invalid).</summary>
    ChangeSetOutcome Stage(Guid timelineId, IReadOnlyList<JsonObject> ops, string author, string? rationale, int? expectedRevision = null);
}

/// <summary>Change sets in the local database. Deciding one is a single transaction with the timeline revision and its ops log row.</summary>
public sealed class ChangeSetStore(LocalStore store, TimelineStore timelines, TimeProvider? clock = null, Action<string>? checkpoint = null) : IChangeSetStore
{
    public const int MaxListed = 50;
    public const string AcceptBeforeWrite = "accept.beforeWrite";
    public const string RejectBeforeWrite = "reject.beforeWrite";
    public const string UndoBeforeWrite = "undo.beforeWrite";
    public static readonly TimeSpan PendingFor = TimeSpan.FromHours(24);

    private const string Columns =
        "id, timeline_id, status, ops_json, undo_json, author, rationale, base_revision, created_at, expires_at, decided_at, decided_by, undone_at";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public ChangeSetOutcome Stage(Guid timelineId, IReadOnlyList<JsonObject> ops, string author, string? rationale, int? expectedRevision = null)
    {
        if (timelines.FindById(timelineId) is not { } timeline)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotFound);
        }

        if (expectedRevision is { } expected && timeline.Revision != expected)
        {
            return new ChangeSetOutcome(ChangeSetFailure.Stale, Revision: timeline.Revision);
        }

        if (!TryRead(timeline, out var document))
        {
            return new ChangeSetOutcome(ChangeSetFailure.Unreadable);
        }

        var batch = new EditTimelineOpsApplier().ApplyBatch(document, [.. ops]);
        if (!batch.Applied)
        {
            return new ChangeSetOutcome(ChangeSetFailure.OpRefused, OpRefusal: batch.Refusal);
        }

        var next = batch.Document!;
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(next, EditTimelineJson.Options)) > TimelineLimits.MaxDocumentBytes)
        {
            return new ChangeSetOutcome(ChangeSetFailure.DocumentTooLarge);
        }

        var violations = TimelineDocuments.Violations(timelines, timeline.ProjectId, timelineId, next);
        if (violations.Count > 0)
        {
            return new ChangeSetOutcome(ChangeSetFailure.Invalid, Revision: timeline.Revision, Violations: violations);
        }

        var opsJson = new JsonArray([.. ops.Select(op => (JsonNode)op.DeepClone())]).ToJsonString();
        var undoJson = new JsonArray([.. batch.UndoProgram.Select(step => (JsonNode)step.DeepClone())]).ToJsonString();
        if (Encoding.UTF8.GetByteCount(opsJson) + Encoding.UTF8.GetByteCount(undoJson) > TimelineLimits.MaxRequestBodyBytes)
        {
            return new ChangeSetOutcome(ChangeSetFailure.SetTooLarge);
        }

        return Insert(timeline, opsJson, undoJson, author, rationale);
    }

    public ChangeSetRecord? Find(Guid timelineId, Guid changeSetId)
    {
        using var connection = store.Open();
        ExpireDue(connection, null);
        return Read(connection, null, "id = $id AND timeline_id = $timeline", ("$id", changeSetId.ToString()), ("$timeline", timelineId.ToString()));
    }

    public ChangeSetRecord? Open(Guid timelineId)
    {
        using var connection = store.Open();
        ExpireDue(connection, null);
        return ReadOpen(connection, null, timelineId);
    }

    public IReadOnlyList<ChangeSetRecord> Pending(Guid timelineId)
    {
        using var connection = store.Open();
        ExpireDue(connection, null);
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {Columns} FROM change_sets WHERE timeline_id = $timeline AND status = 'pending' ORDER BY created_at DESC, id LIMIT {MaxListed}";
        command.Parameters.AddWithValue("$timeline", timelineId.ToString());
        using var reader = command.ExecuteReader();
        var result = new List<ChangeSetRecord>();
        while (reader.Read())
        {
            result.Add(Map(reader));
        }

        return result;
    }

    public ChangeSetOutcome Accept(Guid timelineId, Guid? changeSetId, int? baseRevision, int? seen, string decidedBy)
    {
        var set = Lookup(timelineId, changeSetId);
        if (set is null)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotFound);
        }

        if (set.Status != ChangeSetStatus.Pending)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotPending, set, State: set.Status);
        }

        if (baseRevision is not > 0)
        {
            return new ChangeSetOutcome(ChangeSetFailure.BaseRevisionRequired, set);
        }

        if (timelines.FindById(timelineId) is not { } timeline)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotFound);
        }

        var @base = baseRevision.Value;
        if (timeline.Revision != @base)
        {
            return new ChangeSetOutcome(ChangeSetFailure.Stale, set, timeline.Revision);
        }

        if (set.BaseRevision != @base)
        {
            return new ChangeSetOutcome(ChangeSetFailure.SetBehind, set, timeline.Revision);
        }

        var ops = ParseOps(set.OpsJson);
        if (seen is { } counted && counted != ops.Count)
        {
            return new ChangeSetOutcome(ChangeSetFailure.SeenMismatch, set, timeline.Revision, ops.Count, Seen: counted);
        }

        if (!TryRead(timeline, out var document))
        {
            return new ChangeSetOutcome(ChangeSetFailure.Unreadable, set);
        }

        var applied = Apply(timeline, document, ops, set);
        if (applied.Failure is not null)
        {
            return applied.Failure;
        }

        checkpoint?.Invoke(AcceptBeforeWrite);
        var now = _clock.GetUtcNow();
        var commit = timelines.Commit(
            timelineId,
            @base,
            applied.DocumentJson!,
            set.OpsJson,
            set.Author,
            false,
            now,
            (connection, transaction) => Exec(
                connection,
                transaction,
                "UPDATE change_sets SET status = 'accepted', decided_at = $now, decided_by = $by WHERE id = $id AND status = 'pending' AND base_revision = $base AND expires_at > $now",
                ("$now", now.ToString("O")),
                ("$by", decidedBy),
                ("$id", set.Id.ToString()),
                ("$base", @base)) == 1);
        return commit.Status switch
        {
            TimelineCommitStatus.Committed => new ChangeSetOutcome(ChangeSetFailure.None, Find(timelineId, set.Id), commit.Revision, ops.Count),
            TimelineCommitStatus.Conflict => new ChangeSetOutcome(ChangeSetFailure.Stale, set, commit.Revision),
            TimelineCommitStatus.Declined => NotAccepted(timelineId, set.Id, timeline.Revision),
            _ => new ChangeSetOutcome(ChangeSetFailure.NotFound),
        };
    }

    public Func<SqliteConnection, SqliteTransaction, bool> AcceptWithCommit(
        Guid timelineId, Guid changeSetId, int baseRevision, int seen, string decidedBy, DateTimeOffset now, string baseDocumentJson, string savedDocumentJson) =>
        (connection, transaction) =>
        {
            var set = Read(
                connection,
                transaction,
                "id = $id AND timeline_id = $timeline AND status = 'pending' AND base_revision = $base AND expires_at > $now",
                ("$id", changeSetId.ToString()),
                ("$timeline", timelineId.ToString()),
                ("$base", baseRevision),
                ("$now", now.ToString("O")));
            if (set is null)
            {
                return true;
            }

            var ops = ParseOps(set.OpsJson);
            var accepted = seen >= ops.Count ? set : TrimToSeen(set, ops, seen, baseDocumentJson);
            Exec(
                connection,
                transaction,
                "UPDATE change_sets SET status = 'accepted', ops_json = $ops, undo_json = $undo, decided_at = $now, decided_by = $by WHERE id = $id",
                ("$ops", accepted.OpsJson),
                ("$undo", accepted.UndoJson),
                ("$now", now.ToString("O")),
                ("$by", decidedBy),
                ("$id", set.Id.ToString()));
            if (seen < ops.Count)
            {
                KeepRemainder(connection, transaction, set, ops[seen..], baseRevision + 1, now, savedDocumentJson);
            }

            return true;
        };

    private static ChangeSetRecord TrimToSeen(ChangeSetRecord set, List<JsonObject> ops, int seen, string baseDocumentJson)
    {
        var seenOps = ops[..seen];
        var seenJson = new JsonArray([.. seenOps.Select(op => (JsonNode)op.DeepClone())]).ToJsonString();
        var undoJson = "[]";
        if (TryParseDocument(baseDocumentJson, out var baseDocument))
        {
            var batch = new EditTimelineOpsApplier().ApplyBatch(baseDocument, [.. seenOps]);
            if (batch.Applied)
            {
                undoJson = new JsonArray([.. batch.UndoProgram.Select(step => (JsonNode)step.DeepClone())]).ToJsonString();
            }
        }

        return set with { OpsJson = seenJson, UndoJson = undoJson };
    }

    private static void KeepRemainder(
        SqliteConnection connection, SqliteTransaction transaction, ChangeSetRecord set, List<JsonObject> rest, int baseRevision, DateTimeOffset now, string savedDocumentJson)
    {
        if (!TryParseDocument(savedDocumentJson, out var saved))
        {
            return;
        }

        var batch = new EditTimelineOpsApplier().ApplyBatch(saved, [.. rest]);
        if (!batch.Applied)
        {
            return;
        }

        Exec(
            connection,
            transaction,
            "INSERT INTO change_sets (id, timeline_id, status, ops_json, undo_json, author, rationale, base_revision, created_at, expires_at) VALUES ($id, $timeline, 'pending', $ops, $undo, $author, $rationale, $base, $created, $expires)",
            ("$id", Guid.NewGuid().ToString()),
            ("$timeline", set.TimelineId.ToString()),
            ("$ops", new JsonArray([.. rest.Select(op => (JsonNode)op.DeepClone())]).ToJsonString()),
            ("$undo", new JsonArray([.. batch.UndoProgram.Select(step => (JsonNode)step.DeepClone())]).ToJsonString()),
            ("$author", set.Author),
            ("$rationale", set.Rationale),
            ("$base", baseRevision),
            ("$created", now.ToString("O")),
            ("$expires", (now + PendingFor).ToString("O")));
    }

    private static bool TryParseDocument(string json, out EditTimeline document)
    {
        document = null!;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options)!;
            return document is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public ChangeSetOutcome Reject(Guid timelineId, Guid? changeSetId, string decidedBy)
    {
        var set = Lookup(timelineId, changeSetId);
        if (set is null)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotFound);
        }

        if (set.Status == ChangeSetStatus.Rejected)
        {
            return new ChangeSetOutcome(ChangeSetFailure.None, set, State: ChangeSetStatus.Rejected, Already: true);
        }

        if (set.Status != ChangeSetStatus.Pending)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotPending, set, State: set.Status);
        }

        checkpoint?.Invoke(RejectBeforeWrite);
        var now = _clock.GetUtcNow();
        using var connection = store.Open();
        var won = Exec(
            connection,
            null,
            "UPDATE change_sets SET status = 'rejected', decided_at = $now, decided_by = $by WHERE id = $id AND status = 'pending' AND expires_at > $now",
            ("$now", now.ToString("O")),
            ("$by", decidedBy),
            ("$id", set.Id.ToString())) == 1;
        if (won)
        {
            return new ChangeSetOutcome(ChangeSetFailure.None, Find(timelineId, set.Id), State: ChangeSetStatus.Rejected);
        }

        var current = Find(timelineId, set.Id);
        return current is { Status: ChangeSetStatus.Rejected }
            ? new ChangeSetOutcome(ChangeSetFailure.None, current, State: ChangeSetStatus.Rejected, Already: true)
            : new ChangeSetOutcome(ChangeSetFailure.NotPending, current, State: current?.Status ?? "unknown");
    }

    public ChangeSetOutcome Undo(Guid timelineId, Guid changeSetId, int baseRevision, string decidedBy)
    {
        var set = Find(timelineId, changeSetId);
        if (set is null)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotFound);
        }

        if (set.Status != ChangeSetStatus.Accepted)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotApplied, set, State: set.Status);
        }

        if (set.UndoneAt is not null)
        {
            return new ChangeSetOutcome(ChangeSetFailure.AlreadyUndone, set);
        }

        if (timelines.FindById(timelineId) is not { } timeline)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotFound);
        }

        if (timeline.Revision != baseRevision)
        {
            return new ChangeSetOutcome(ChangeSetFailure.Stale, set, timeline.Revision);
        }

        var undo = ParseOps(set.UndoJson);
        if (undo.Count == 0)
        {
            return new ChangeSetOutcome(ChangeSetFailure.UndoUnavailable, set);
        }

        if (undo.Count > TimelineLimits.MaxOpsPerCall)
        {
            return new ChangeSetOutcome(ChangeSetFailure.ActionCap, set, Count: undo.Count);
        }

        if (!TryRead(timeline, out var document))
        {
            return new ChangeSetOutcome(ChangeSetFailure.Unreadable, set);
        }

        var applied = Apply(timeline, document, undo, set);
        if (applied.Failure is not null)
        {
            return applied.Failure;
        }

        checkpoint?.Invoke(UndoBeforeWrite);
        var now = _clock.GetUtcNow();
        var commit = timelines.Commit(
            timelineId,
            baseRevision,
            applied.DocumentJson!,
            set.UndoJson,
            decidedBy,
            false,
            now,
            (connection, transaction) => Exec(
                connection,
                transaction,
                "UPDATE change_sets SET undone_at = $now WHERE id = $id AND status = 'accepted' AND undone_at IS NULL",
                ("$now", now.ToString("O")),
                ("$id", set.Id.ToString())) == 1);
        return commit.Status switch
        {
            TimelineCommitStatus.Committed => new ChangeSetOutcome(ChangeSetFailure.None, set, commit.Revision, undo.Count),
            TimelineCommitStatus.Conflict => new ChangeSetOutcome(ChangeSetFailure.Stale, set, commit.Revision),
            TimelineCommitStatus.Declined => new ChangeSetOutcome(ChangeSetFailure.AlreadyUndone, set),
            _ => new ChangeSetOutcome(ChangeSetFailure.NotFound),
        };
    }

    private (string? DocumentJson, ChangeSetOutcome? Failure) Apply(
        TimelineRecord timeline, EditTimeline document, List<JsonObject> ops, ChangeSetRecord set)
    {
        var batch = new EditTimelineOpsApplier().ApplyBatch(document, ops);
        if (!batch.Applied)
        {
            return (null, new ChangeSetOutcome(ChangeSetFailure.OpRefused, set, OpRefusal: batch.Refusal));
        }

        var documentJson = JsonSerializer.Serialize(batch.Document!, EditTimelineJson.Options);
        if (Encoding.UTF8.GetByteCount(documentJson) > TimelineLimits.MaxDocumentBytes)
        {
            return (null, new ChangeSetOutcome(ChangeSetFailure.DocumentTooLarge, set));
        }

        var violations = TimelineDocuments.Violations(timelines, timeline.ProjectId, timeline.Id, batch.Document!);
        return violations.Count > 0
            ? (null, new ChangeSetOutcome(ChangeSetFailure.Invalid, set, timeline.Revision, Violations: violations))
            : (documentJson, null);
    }

    private ChangeSetOutcome NotAccepted(Guid timelineId, Guid changeSetId, int fallbackRevision)
    {
        var current = Find(timelineId, changeSetId);
        var revision = timelines.FindById(timelineId)?.Revision ?? fallbackRevision;
        return new ChangeSetOutcome(ChangeSetFailure.NotAccepted, current, revision, State: current?.Status ?? "unknown");
    }

    private ChangeSetRecord? Lookup(Guid timelineId, Guid? changeSetId) =>
        changeSetId is { } id ? Find(timelineId, id) : Open(timelineId);

    private ChangeSetOutcome Insert(TimelineRecord timeline, string opsJson, string undoJson, string author, string? rationale)
    {
        var now = _clock.GetUtcNow();
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();
        ExpireDue(connection, transaction);
        if (ReadRevision(connection, transaction, timeline.Id) is not { } head)
        {
            return new ChangeSetOutcome(ChangeSetFailure.NotFound);
        }

        if (head != timeline.Revision)
        {
            return new ChangeSetOutcome(ChangeSetFailure.Stale, Revision: head);
        }

        if (Read(connection, transaction, "timeline_id = $timeline AND author = $author AND status = 'pending'", ("$timeline", timeline.Id.ToString()), ("$author", author)) is not null)
        {
            return new ChangeSetOutcome(ChangeSetFailure.HasOps);
        }

        var id = Guid.NewGuid();
        try
        {
            Exec(
                connection,
                transaction,
                "INSERT INTO change_sets (id, timeline_id, status, ops_json, undo_json, author, rationale, base_revision, created_at, expires_at) VALUES ($id, $timeline, 'pending', $ops, $undo, $author, $rationale, $base, $created, $expires)",
                ("$id", id.ToString()),
                ("$timeline", timeline.Id.ToString()),
                ("$ops", opsJson),
                ("$undo", undoJson),
                ("$author", author),
                ("$rationale", rationale),
                ("$base", timeline.Revision),
                ("$created", now.ToString("O")),
                ("$expires", (now + PendingFor).ToString("O")));
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            return new ChangeSetOutcome(ChangeSetFailure.Busy);
        }

        transaction.Commit();
        return new ChangeSetOutcome(ChangeSetFailure.None, Find(timeline.Id, id), timeline.Revision, ParseOps(opsJson).Count);
    }

    private void ExpireDue(SqliteConnection connection, SqliteTransaction? transaction) =>
        Exec(
            connection,
            transaction,
            "UPDATE change_sets SET status = 'expired' WHERE status = 'pending' AND expires_at <= $now",
            ("$now", _clock.GetUtcNow().ToString("O")));

    private ChangeSetRecord? ReadOpen(SqliteConnection connection, SqliteTransaction? transaction, Guid timelineId) =>
        Read(
            connection,
            transaction,
            "timeline_id = $timeline AND status = 'pending' ORDER BY created_at DESC, id LIMIT 1",
            ("$timeline", timelineId.ToString()));

    private static ChangeSetRecord? Read(
        SqliteConnection connection, SqliteTransaction? transaction, string where, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Columns} FROM change_sets WHERE {where}";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        using var reader = command.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static int Exec(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command.ExecuteNonQuery();
    }

    private static int? ReadRevision(SqliteConnection connection, SqliteTransaction transaction, Guid timelineId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision FROM timelines WHERE id = $id AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        return command.ExecuteScalar() is long revision ? (int)revision : null;
    }

    private static ChangeSetRecord Map(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            Guid.Parse(reader.GetString(1)),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetInt32(7),
            DateTimeOffset.Parse(reader.GetString(8)),
            DateTimeOffset.Parse(reader.GetString(9)),
            reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10)),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12)));

    private static List<JsonObject> ParseOps(string json) =>
        JsonNode.Parse(json) is JsonArray array ? [.. array.Select(node => node!.AsObject())] : [];

    private static bool TryRead(TimelineRecord timeline, out EditTimeline document)
    {
        document = null!;
        try
        {
            var parsed = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options);
            if (parsed is null)
            {
                return false;
            }

            document = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
