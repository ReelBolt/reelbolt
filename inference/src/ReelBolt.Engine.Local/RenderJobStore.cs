using Microsoft.Data.Sqlite;

namespace ReelBolt.Engine.Local;

/// <summary>One local render: its pinned revision, config, status and (when finished) its output file.</summary>
public sealed record RenderJobRecord(
    Guid ExecutionId,
    Guid ProjectId,
    Guid TimelineId,
    int Revision,
    string Status,
    string ConfigJson,
    string OutputFileName,
    Guid? OutputFileId,
    string? ErrorCode,
    string? ErrorMessage,
    string? ReportJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

/// <summary>Render job states, the same names the hosted execution status uses.</summary>
public static class RenderJobStatus
{
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Passed = "Passed";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

/// <summary>The durable queue of local renders; every row reaches a final status.</summary>
public sealed class RenderJobStore(LocalStore store)
{
    public const int MaxListed = 200;
    public const int MaxActive = 100;
    public const string QueueFullCode = "render_queue_full";
    public const string QueueFullMessage = "Too many renders are waiting or running. Wait for one to finish, then start this render again.";
    public const string InterruptedCode = "RENDER_INTERRUPTED";
    public const string InterruptedMessage = "Interrupted: the engine stopped";

    public RenderJobRecord Enqueue(
        Guid projectId, Guid timelineId, int revision, string configJson, string outputFileName, DateTimeOffset now)
    {
        var record = new RenderJobRecord(
            Guid.NewGuid(), projectId, timelineId, revision, RenderJobStatus.Queued, configJson, outputFileName,
            null, null, null, null, now, null, null);
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO render_jobs (execution_id, project_id, timeline_id, revision, status, config_json, output_file_name,
                output_file_id, error_code, error_message, report_json, created_at, started_at, completed_at)
            VALUES ($id, $project, $timeline, $revision, $status, $config, $name, NULL, NULL, NULL, NULL, $created, NULL, NULL)
            """;
        command.Parameters.AddWithValue("$id", record.ExecutionId.ToString());
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$timeline", timelineId.ToString());
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$status", record.Status);
        command.Parameters.AddWithValue("$config", configJson);
        command.Parameters.AddWithValue("$name", outputFileName);
        command.Parameters.AddWithValue("$created", now.ToString("O"));
        command.ExecuteNonQuery();
        return record;
    }

    public RenderJobRecord? Find(Guid projectId, Guid timelineId, Guid executionId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE project_id = $project AND timeline_id = $timeline AND execution_id = $id";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$timeline", timelineId.ToString());
        command.Parameters.AddWithValue("$id", executionId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public RenderJobRecord? Find(Guid executionId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE execution_id = $id";
        command.Parameters.AddWithValue("$id", executionId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<RenderJobRecord> List(Guid projectId, Guid timelineId, int limit = MaxListed)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSql + " WHERE project_id = $project AND timeline_id = $timeline ORDER BY created_at DESC, execution_id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$timeline", timelineId.ToString());
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, MaxListed));
        using var reader = command.ExecuteReader();
        var result = new List<RenderJobRecord>();
        while (reader.Read())
        {
            result.Add(Read(reader));
        }

        return result;
    }

    public int CountActive()
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM render_jobs WHERE status IN ($queued, $running)";
        command.Parameters.AddWithValue("$queued", RenderJobStatus.Queued);
        command.Parameters.AddWithValue("$running", RenderJobStatus.Running);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public IReadOnlyList<Guid> Queued()
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT execution_id FROM render_jobs WHERE status = $status ORDER BY created_at, execution_id";
        command.Parameters.AddWithValue("$status", RenderJobStatus.Queued);
        using var reader = command.ExecuteReader();
        var result = new List<Guid>();
        while (reader.Read())
        {
            result.Add(Guid.Parse(reader.GetString(0)));
        }

        return result;
    }

    public bool Start(Guid executionId, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE render_jobs SET status = $running, started_at = $now WHERE execution_id = $id AND status = $queued";
        command.Parameters.AddWithValue("$running", RenderJobStatus.Running);
        command.Parameters.AddWithValue("$queued", RenderJobStatus.Queued);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$id", executionId.ToString());
        return command.ExecuteNonQuery() == 1;
    }

    public void Pass(Guid executionId, Guid outputFileId, string reportJson, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE render_jobs SET status = $passed, output_file_id = $file, report_json = $report,
                error_code = NULL, error_message = NULL, completed_at = $now
            WHERE execution_id = $id AND status = $running
            """;
        command.Parameters.AddWithValue("$passed", RenderJobStatus.Passed);
        command.Parameters.AddWithValue("$file", outputFileId.ToString());
        command.Parameters.AddWithValue("$report", reportJson);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$running", RenderJobStatus.Running);
        command.Parameters.AddWithValue("$id", executionId.ToString());
        command.ExecuteNonQuery();
    }

    public void Fail(Guid executionId, string code, string message, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE render_jobs SET status = $failed, error_code = $code, error_message = $message, completed_at = $now
            WHERE execution_id = $id AND status IN ($queued, $running)
            """;
        command.Parameters.AddWithValue("$failed", RenderJobStatus.Failed);
        command.Parameters.AddWithValue("$code", code);
        command.Parameters.AddWithValue("$message", message);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$queued", RenderJobStatus.Queued);
        command.Parameters.AddWithValue("$running", RenderJobStatus.Running);
        command.Parameters.AddWithValue("$id", executionId.ToString());
        command.ExecuteNonQuery();
    }

    public int FailStaleRunning(string code, string message, DateTimeOffset now)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE render_jobs SET status = $failed, error_code = $code, error_message = $message, completed_at = $now
            WHERE status = $running
            """;
        command.Parameters.AddWithValue("$failed", RenderJobStatus.Failed);
        command.Parameters.AddWithValue("$code", code);
        command.Parameters.AddWithValue("$message", message);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$running", RenderJobStatus.Running);
        return command.ExecuteNonQuery();
    }

    private const string SelectSql =
        """
        SELECT execution_id, project_id, timeline_id, revision, status, config_json, output_file_name,
            output_file_id, error_code, error_message, report_json, created_at, started_at, completed_at
        FROM render_jobs
        """;

    private static RenderJobRecord Read(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            Guid.Parse(reader.GetString(1)),
            Guid.Parse(reader.GetString(2)),
            reader.GetInt32(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : Guid.Parse(reader.GetString(7)),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            DateTimeOffset.Parse(reader.GetString(11)),
            reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12)),
            reader.IsDBNull(13) ? null : DateTimeOffset.Parse(reader.GetString(13)));
}
