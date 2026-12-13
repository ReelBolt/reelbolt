using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Local;

/// <summary>
/// The local <see cref="ITimelineToolStore"/>: SQLite over <c>timeline_tool_change_sets</c>, with the staged actions and the
/// values a rebound apply needs kept in their own columns. Conditional writes are single <c>UPDATE ... WHERE</c> statements
/// inside one <c>BEGIN IMMEDIATE</c> transaction, so they mean the same as the hosted store's conditional updates.
/// </summary>
public sealed class SqliteTimelineToolStore(LocalStore store, TimelineStore timelines) : ITimelineToolStore
{
    private const string Columns =
        "id, project_id, timeline_id, user_id, organization_id, agent, client_label, base_revision, status, outcome_json, " +
        "actions_json, bound_json, seqs_json, next_seq, ops_json, ops_after_seq, revision, created_at, updated_at, expires_at, decided_at";

    private static readonly JsonSerializerOptions StagedJson = TimelineStagedSet.StagedJson;

    public Task<TimelineToolDocument?> FindTimelineAsync(Guid projectId, Guid? timelineId, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = timelineId is null
            ? "SELECT id, revision, document_json, updated_at FROM timelines WHERE project_id = $project AND deleted_at IS NULL"
            : "SELECT id, revision, document_json, updated_at FROM timelines WHERE id = $id AND project_id = $project AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        if (timelineId is { } id)
            command.Parameters.AddWithValue("$id", id.ToString());

        using SqliteDataReader reader = command.ExecuteReader();
        TimelineToolDocument? newest = null;
        DateTime newestStamp = DateTime.MinValue;
        while (reader.Read())
        {
            TimelineToolDocument document = new(
                Guid.Parse(reader.GetString(0)), reader.GetInt32(1), reader.GetString(2));
            if (timelineId is not null)
                return Task.FromResult<TimelineToolDocument?>(document);
            DateTime stamp = ParseStamp(reader.GetString(3));
            if (newest is null || stamp > newestStamp)
            {
                newest = document;
                newestStamp = stamp;
            }
        }

        return Task.FromResult(newest);
    }

    public Task<int?> ReadHeadRevisionAsync(Guid projectId, Guid timelineId, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT revision FROM timelines WHERE id = $id AND project_id = $project AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$id", timelineId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        return Task.FromResult(command.ExecuteScalar() is long revision ? (int?)revision : null);
    }

    public Task<TimelineToolChangeSet?> FindOpenChangeSetAsync(
        Guid projectId, Guid timelineId, Guid userId, string agent, DateTime now, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        return Task.FromResult(Read(
            connection, null,
            "project_id = $project AND timeline_id = $timeline AND user_id = $user AND agent = $agent " +
            "AND status = 'pending' AND (expires_at IS NULL OR expires_at > $now) ORDER BY created_at DESC, id LIMIT 1",
            ("$project", projectId.ToString()), ("$timeline", timelineId.ToString()), ("$user", userId.ToString()),
            ("$agent", agent), ("$now", Stamp(now))));
    }

    public Task<TimelineToolChangeSet?> FindChangeSetAsync(
        Guid projectId, Guid timelineId, Guid userId, string agent, Guid changeSetId, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        return Task.FromResult(Read(
            connection, null,
            "id = $id AND project_id = $project AND timeline_id = $timeline AND user_id = $user AND agent = $agent",
            ("$id", changeSetId.ToString()), ("$project", projectId.ToString()), ("$timeline", timelineId.ToString()),
            ("$user", userId.ToString()), ("$agent", agent)));
    }

    public Task<TimelineToolChangeSet?> FindChangeSetByIdAsync(Guid changeSetId, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        return Task.FromResult(Read(connection, null, "id = $id", ("$id", changeSetId.ToString())));
    }

    public Task<bool> WriteWindowFullAsync(Guid userId, Guid projectId, string agent, DateTime now, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        return Task.FromResult(WriteWindowFull(connection, null, userId, projectId, agent, now));
    }

    public Task<bool> TakeWriteSlotAsync(
        Guid userId, Guid projectId, Guid organizationId, string agent, DateTime now, bool ledger, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        if (WriteWindowFull(connection, transaction, userId, projectId, agent, now))
        {
            transaction.Rollback();
            return Task.FromResult(false);
        }

        if (ledger)
            InsertWriteSlot(connection, transaction, userId, projectId, organizationId, agent, now);
        transaction.Commit();
        return Task.FromResult(true);
    }

    public Task<TimelineStageOutcome> StageAsync(TimelineStageRequest request, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        if (request.CheckWriteWindow && WriteWindowFull(connection, transaction, request.UserId, request.ProjectId, request.Agent, request.Now))
        {
            transaction.Rollback();
            return Task.FromResult(TimelineStageOutcome.RateLimited);
        }

        if (request.Ledger)
            InsertWriteSlot(connection, transaction, request.UserId, request.ProjectId, request.OrganizationId, request.Agent, request.Now);

        TimelineStageOutcome outcome = Write(connection, transaction, request);
        if (outcome == TimelineStageOutcome.Staged)
            transaction.Commit();
        else
            transaction.Rollback();
        return Task.FromResult(outcome);
    }

    public Task<TimelineDecideOutcome> DecideAsync(TimelineDecideRequest request, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        int changed = Exec(
            connection, transaction,
            "UPDATE timeline_tool_change_sets SET status = $status, decided_at = $now, updated_at = $now " +
            "WHERE id = $id AND project_id = $project AND timeline_id = $timeline AND user_id = $user " +
            "AND status = 'pending' AND (expires_at IS NULL OR expires_at > $now) " +
            "AND ($expected IS NULL OR updated_at = $expected)",
            ("$status", request.Accept ? "accepted" : "rejected"),
            ("$now", Stamp(request.Now)),
            ("$id", request.ChangeSetId.ToString()),
            ("$project", request.ProjectId.ToString()),
            ("$timeline", request.TimelineId.ToString()),
            ("$user", request.UserId.ToString()),
            ("$expected", request.ExpectedUpdatedAt is { } expected ? Stamp(expected) : null));
        if (changed == 1)
        {
            transaction.Commit();
            return Task.FromResult(TimelineDecideOutcome.Decided);
        }

        transaction.Rollback();
        bool exists = Exists(
            connection, null,
            "id = $id AND project_id = $project AND timeline_id = $timeline AND user_id = $user",
            ("$id", request.ChangeSetId.ToString()), ("$project", request.ProjectId.ToString()),
            ("$timeline", request.TimelineId.ToString()), ("$user", request.UserId.ToString()));
        return Task.FromResult(exists ? TimelineDecideOutcome.NotPending : TimelineDecideOutcome.NotFound);
    }

    public Task<TimelineStoreCommitResult> CommitAsync(TimelineStoreCommitRequest request, CancellationToken ct)
    {
        bool accepted = false;
        DateTimeOffset now = new(AsUtc(request.Now), TimeSpan.Zero);
        TimelineCommit commit = timelines.Commit(
            request.TimelineId, request.BaseRevision, request.DocumentJson, request.OpsJson, "mcp", restore: false, now,
            (connection, transaction) =>
            {
                accepted = Exec(
                    connection, transaction,
                    "UPDATE timeline_tool_change_sets SET status = 'accepted', decided_at = $now, updated_at = $now " +
                    "WHERE id = $id AND project_id = $project AND timeline_id = $timeline AND user_id = $user " +
                    "AND status = 'pending' AND base_revision = $base AND (expires_at IS NULL OR expires_at > $now) " +
                    "AND ($expected IS NULL OR updated_at = $expected)",
                    ("$now", Stamp(request.Now)),
                    ("$id", request.ChangeSetId.ToString()),
                    ("$project", request.ProjectId.ToString()),
                    ("$timeline", request.TimelineId.ToString()),
                    ("$user", request.UserId.ToString()),
                    ("$base", request.BaseRevision),
                    ("$expected", request.ExpectedUpdatedAt is { } expected ? Stamp(expected) : null)) == 1;
                return accepted;
            });

        return Task.FromResult(commit.Status switch
        {
            TimelineCommitStatus.Committed when accepted => new TimelineStoreCommitResult(TimelineStoreCommitStatus.Committed, commit.Revision),
            TimelineCommitStatus.Committed => new TimelineStoreCommitResult(TimelineStoreCommitStatus.NotAccepted, 0),
            TimelineCommitStatus.Declined => new TimelineStoreCommitResult(TimelineStoreCommitStatus.NotAccepted, 0),
            TimelineCommitStatus.Conflict => new TimelineStoreCommitResult(TimelineStoreCommitStatus.Conflict, commit.Revision),
            TimelineCommitStatus.Gone => new TimelineStoreCommitResult(TimelineStoreCommitStatus.Gone, commit.Revision),
            _ => new TimelineStoreCommitResult(TimelineStoreCommitStatus.Gone, commit.Revision)
        });
    }

    public Task<IReadOnlyList<TimelineAudioFile>> OfferedAudioAsync(Guid projectId, CancellationToken ct)
    {
        using SqliteConnection connection = store.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id, rel_path FROM files WHERE project_id = $project AND kind = 'audio'";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        using SqliteDataReader reader = command.ExecuteReader();
        List<TimelineAudioFile> audio = [];
        while (reader.Read())
            audio.Add(new TimelineAudioFile(Guid.Parse(reader.GetString(0)), Path.GetFileName(reader.GetString(1))));
        return Task.FromResult<IReadOnlyList<TimelineAudioFile>>(
            [.. audio.OrderBy(file => file.Name, StringComparer.Ordinal).Take(20)]);
    }

    public Task<TimelineProposalFacts> LoadProposalFactsAsync(Guid projectId, EditTimeline document, CancellationToken ct) =>
        Task.FromResult(new TimelineProposalFacts(null, false));

    private static TimelineStageOutcome Write(SqliteConnection connection, SqliteTransaction transaction, TimelineStageRequest request)
    {
        StagedMirror mirror = StagedMirror.Of(request.OutcomeJson);
        if (request.Open is { } open)
        {
            List<(string, object?)> parameters =
            [
                ("$json", request.OutcomeJson),
                ("$actions", mirror.ActionsJson),
                ("$bound", mirror.BoundJson),
                ("$seqs", mirror.SeqsJson),
                ("$next", mirror.NextSeq),
                ("$ops", mirror.OpsJson),
                ("$after", mirror.OpsAfterSeq),
                ("$revision", mirror.Revision),
                ("$now", Stamp(request.Now)),
                ("$expires", Stamp(request.Now.AddHours(24))),
                ("$id", open.Id.ToString()),
                ("$expected", Stamp(open.UpdatedAt)),
            ];
            string set = request.UpdateBaseRevision
                ? "outcome_json = $json, actions_json = $actions, bound_json = $bound, seqs_json = $seqs, next_seq = $next, " +
                  "ops_json = $ops, ops_after_seq = $after, revision = $revision, updated_at = $now, expires_at = $expires, " +
                  "base_revision = $base"
                : "outcome_json = $json, actions_json = $actions, bound_json = $bound, seqs_json = $seqs, next_seq = $next, " +
                  "ops_json = $ops, ops_after_seq = $after, revision = $revision, updated_at = $now, expires_at = $expires";
            if (request.UpdateBaseRevision)
                parameters.Add(("$base", request.BaseRevision));
            int changed = Exec(
                connection, transaction,
                $"UPDATE timeline_tool_change_sets SET {set} WHERE id = $id AND status = 'pending' AND updated_at = $expected",
                [.. parameters]);
            return changed == 1 ? TimelineStageOutcome.Staged : TimelineStageOutcome.Conflict;
        }

        if (Exists(
                connection, transaction,
                "project_id = $project AND timeline_id = $timeline AND user_id = $user AND agent = $agent " +
                "AND status = 'pending' AND expires_at > $now",
                ("$project", request.ProjectId.ToString()), ("$timeline", request.TimelineId.ToString()),
                ("$user", request.UserId.ToString()), ("$agent", request.Agent), ("$now", Stamp(request.Now))))
        {
            return TimelineStageOutcome.Conflict;
        }

        Insert(
            connection, transaction,
            ("$status", "pending"),
            ("$id", request.ChangeSetId.ToString()),
            ("$project", request.ProjectId.ToString()),
            ("$timeline", request.TimelineId.ToString()),
            ("$user", request.UserId.ToString()),
            ("$org", request.OrganizationId.ToString()),
            ("$agent", request.Agent),
            ("$label", McpClientLabel.Sanitize(request.ClientLabel) ?? McpClientLabel.Fallback),
            ("$base", request.BaseRevision),
            ("$json", request.OutcomeJson),
            ("$actions", mirror.ActionsJson),
            ("$bound", mirror.BoundJson),
            ("$seqs", mirror.SeqsJson),
            ("$next", mirror.NextSeq),
            ("$ops", mirror.OpsJson),
            ("$after", mirror.OpsAfterSeq),
            ("$revision", mirror.Revision),
            ("$created", Stamp(request.Now)),
            ("$now", Stamp(request.Now)),
            ("$expires", Stamp(request.Now.AddHours(24))));
        return TimelineStageOutcome.Staged;
    }

    private static void InsertWriteSlot(
        SqliteConnection connection, SqliteTransaction transaction, Guid userId, Guid projectId, Guid organizationId, string agent, DateTime now)
    {
        Insert(
            connection, transaction,
            ("$status", "expired"),
            ("$id", Guid.NewGuid().ToString()),
            ("$project", projectId.ToString()),
            ("$timeline", Guid.Empty.ToString()),
            ("$user", userId.ToString()),
            ("$org", organizationId.ToString()),
            ("$agent", agent),
            ("$label", McpClientLabel.Fallback),
            ("$base", 0),
            ("$json", new JsonObject
            {
                [TimelineStagedSet.WritesKey] = JsonSerializer.SerializeToNode(new[] { now }, StagedJson)
            }.ToJsonString()),
            ("$actions", "[]"),
            ("$bound", null),
            ("$seqs", "[]"),
            ("$next", null),
            ("$ops", "[]"),
            ("$after", null),
            ("$revision", 0),
            ("$created", Stamp(now)),
            ("$now", Stamp(now)),
            ("$expires", Stamp(now)));
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, params (string Name, object? Value)[] parameters) =>
        Exec(
            connection, transaction,
            "INSERT INTO timeline_tool_change_sets (id, project_id, timeline_id, user_id, organization_id, agent, client_label, " +
            "base_revision, status, outcome_json, actions_json, bound_json, seqs_json, next_seq, ops_json, ops_after_seq, revision, " +
            "created_at, updated_at, expires_at, decided_at) VALUES ($id, $project, $timeline, $user, $org, $agent, $label, " +
            "$base, $status, $json, $actions, $bound, $seqs, $next, $ops, $after, $revision, $created, $now, $expires, NULL)",
            parameters);

    private static bool WriteWindowFull(
        SqliteConnection connection, SqliteTransaction? transaction, Guid userId, Guid projectId, string agent, DateTime now)
    {
        DateTime windowStart = now.AddMinutes(-1);
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT outcome_json FROM timeline_tool_change_sets " +
            "WHERE user_id = $user AND project_id = $project AND agent = $agent AND updated_at > $window";
        command.Parameters.AddWithValue("$user", userId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$agent", agent);
        command.Parameters.AddWithValue("$window", Stamp(windowStart));
        int writes = 0;
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            writes += TimelineStagedSet.WriteTimes(reader.GetString(0)).Count(t => t > windowStart);
        return writes >= TimelineToolStoreLimits.WritesPerMinute;
    }

    private static TimelineToolChangeSet? Read(
        SqliteConnection connection, SqliteTransaction? transaction, string where, params (string Name, object? Value)[] parameters)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Columns} FROM timeline_tool_change_sets WHERE {where}";
        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static TimelineToolChangeSet Map(SqliteDataReader reader)
    {
        string outcomeJson = reader.GetString(9);
        List<TimelineAction> actions = reader.IsDBNull(10)
            ? TimelineStagedSet.StagedActionsOf(outcomeJson)
            : JsonSerializer.Deserialize<List<TimelineAction>>(reader.GetString(10), StagedJson) ?? [];
        IReadOnlyList<string?[]?>? bound = reader.IsDBNull(11)
            ? TimelineStagedSet.StagedBoundOf(outcomeJson)
            : JsonSerializer.Deserialize<List<string?[]?>>(reader.GetString(11), StagedJson);
        List<int> seqs = reader.IsDBNull(12)
            ? TimelineStagedSet.StagedSeqOf(outcomeJson, actions.Count)
            : JsonSerializer.Deserialize<List<int>>(reader.GetString(12), StagedJson) ?? [];
        int nextSeq = reader.IsDBNull(13)
            ? TimelineStagedSet.NextSeqOf(outcomeJson, seqs)
            : reader.GetInt32(13);
        IReadOnlyList<IReadOnlyList<JsonObject>> ops = reader.IsDBNull(14)
            ? TimelineStagedSet.StagedOpsOf(outcomeJson)
            : JsonSerializer.Deserialize<List<List<JsonObject>>>(reader.GetString(14), StagedJson) ?? [];
        int opsAfterSeq = reader.IsDBNull(15) ? TimelineStagedSet.OpsAfterSeqOf(outcomeJson) : reader.GetInt32(15);
        int revision = reader.IsDBNull(16)
            ? TimelineStagedSet.RevisionOf(outcomeJson, actions, ops)
            : reader.GetInt32(16);

        return new TimelineToolChangeSet(
            Guid.Parse(reader.GetString(0)),
            Guid.Parse(reader.GetString(1)),
            Guid.Parse(reader.GetString(2)),
            Guid.Parse(reader.GetString(3)),
            Guid.Parse(reader.GetString(4)),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetInt32(7),
            ParseStatus(reader.GetString(8)),
            ParseStamp(reader.GetString(18)),
            reader.IsDBNull(19) ? null : ParseStamp(reader.GetString(19)),
            outcomeJson,
            actions,
            bound,
            seqs,
            nextSeq,
            ops,
            opsAfterSeq,
            revision);
    }

    private static TimelineSetStatus ParseStatus(string value) =>
        Enum.TryParse(value, ignoreCase: true, out TimelineSetStatus status) ? status : TimelineSetStatus.Finished;

    private static bool Exists(
        SqliteConnection connection, SqliteTransaction? transaction, string where, params (string Name, object? Value)[] parameters)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM timeline_tool_change_sets WHERE {where}";
        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static int Exec(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string Stamp(DateTime value) => AsUtc(value).ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseStamp(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private sealed record StagedMirror(
        string ActionsJson,
        string? BoundJson,
        string SeqsJson,
        int NextSeq,
        string OpsJson,
        int OpsAfterSeq,
        int Revision)
    {
        public static StagedMirror Of(string outcomeJson)
        {
            List<TimelineAction> actions = TimelineStagedSet.StagedActionsOf(outcomeJson);
            List<List<JsonObject>> ops = TimelineStagedSet.StagedOpsOf(outcomeJson);
            List<int> seqs = TimelineStagedSet.StagedSeqOf(outcomeJson, actions.Count);
            IReadOnlyList<string?[]?>? bound = TimelineStagedSet.StagedBoundOf(outcomeJson);
            return new StagedMirror(
                JsonSerializer.Serialize(actions, StagedJson),
                bound is null ? null : JsonSerializer.Serialize(bound, StagedJson),
                JsonSerializer.Serialize(seqs, StagedJson),
                TimelineStagedSet.NextSeqOf(outcomeJson, seqs),
                JsonSerializer.Serialize(ops, StagedJson),
                TimelineStagedSet.OpsAfterSeqOf(outcomeJson),
                TimelineStagedSet.RevisionOf(outcomeJson, actions, ops));
        }
    }
}
