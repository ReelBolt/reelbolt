using Microsoft.Data.Sqlite;

namespace ReelBolt.Engine.Local;

/// <summary>A project row: one folder under the engine root.</summary>
public sealed record ProjectRecord(Guid Id, string Name, string Path, DateTimeOffset CreatedAt);

/// <summary>A file row: one media file inside a project folder, keyed by its relative path and content digest.</summary>
public sealed record FileRecord(
    Guid Id,
    Guid ProjectId,
    string RelPath,
    long Size,
    long MtimeTicks,
    string Sha256,
    string Kind,
    string? ProbeJson,
    string State,
    DateTimeOffset IndexedAt);

/// <summary>One stored analysis result keyed by file digest, kind and pass version; <see cref="ErrorCode"/> marks a failed or not-applicable run.</summary>
public sealed record AnalysisRecord(string FileSha256, string Kind, string Version, string Json, string? ErrorCode, DateTimeOffset CreatedAt);

/// <summary>SQLite store at <c>&lt;root&gt;/.reelbolt/engine.db</c> with ordered code migrations.</summary>
public sealed class LocalStore
{
    public const string StateDirectoryName = ".reelbolt";
    public const string DatabaseFileName = "engine.db";

    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE projects (
            id TEXT NOT NULL PRIMARY KEY,
            name TEXT NOT NULL,
            path TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX ux_projects_path ON projects(path);
        CREATE TABLE files (
            id TEXT NOT NULL PRIMARY KEY,
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            rel_path TEXT NOT NULL,
            size INTEGER NOT NULL,
            mtime_ticks INTEGER NOT NULL,
            sha256 TEXT NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ('video','audio','image','other')),
            probe_json TEXT NULL,
            state TEXT NOT NULL,
            indexed_at TEXT NOT NULL,
            UNIQUE (project_id, rel_path)
        );
        CREATE INDEX ix_files_sha256 ON files(sha256);
        CREATE TABLE analysis_results (
            file_sha256 TEXT NOT NULL,
            kind TEXT NOT NULL,
            version INTEGER NOT NULL,
            json TEXT NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (file_sha256, kind, version)
        );
        """,
        "ALTER TABLE analysis_results ADD COLUMN error_code TEXT NULL;",
        """
        CREATE TABLE timelines (
            id TEXT NOT NULL PRIMARY KEY,
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            name TEXT NOT NULL,
            document_json TEXT NOT NULL,
            revision INTEGER NOT NULL CHECK (revision >= 1),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            deleted_at TEXT NULL
        );
        CREATE INDEX ix_timelines_project ON timelines(project_id);
        CREATE TABLE timeline_ops (
            timeline_id TEXT NOT NULL REFERENCES timelines(id) ON DELETE CASCADE,
            revision INTEGER NOT NULL,
            ops_json TEXT NOT NULL,
            author TEXT NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (timeline_id, revision)
        );
        CREATE TRIGGER timeline_ops_no_update BEFORE UPDATE ON timeline_ops
        BEGIN
            SELECT RAISE(ABORT, 'timeline_ops is append-only');
        END;
        CREATE TRIGGER timeline_ops_no_delete BEFORE DELETE ON timeline_ops
        BEGIN
            SELECT RAISE(ABORT, 'timeline_ops is append-only');
        END;
        CREATE TABLE timeline_snapshots (
            timeline_id TEXT NOT NULL REFERENCES timelines(id) ON DELETE CASCADE,
            revision INTEGER NOT NULL,
            document_json TEXT NOT NULL,
            cause TEXT NOT NULL,
            name TEXT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (timeline_id, revision)
        );
        """,
        """
        CREATE TABLE change_sets (
            id TEXT NOT NULL PRIMARY KEY,
            timeline_id TEXT NOT NULL REFERENCES timelines(id) ON DELETE CASCADE,
            status TEXT NOT NULL CHECK (status IN ('pending', 'accepted', 'rejected', 'expired')),
            ops_json TEXT NOT NULL,
            undo_json TEXT NOT NULL,
            author TEXT NOT NULL,
            rationale TEXT NULL,
            base_revision INTEGER NOT NULL CHECK (base_revision >= 1),
            created_at TEXT NOT NULL,
            expires_at TEXT NOT NULL,
            decided_at TEXT NULL,
            decided_by TEXT NULL,
            undone_at TEXT NULL
        );
        CREATE INDEX ix_change_sets_timeline ON change_sets(timeline_id, status);
        CREATE UNIQUE INDEX ux_change_sets_one_pending ON change_sets(timeline_id, author) WHERE status = 'pending';
        """,
        """
        CREATE TABLE segmentation_masks (
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            step_result_id TEXT NOT NULL,
            track_ids_json TEXT NOT NULL,
            file TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            artifact_file TEXT NULL,
            artifact_sha256 TEXT NULL,
            registered_at TEXT NOT NULL,
            PRIMARY KEY (project_id, step_result_id)
        );
        """,
        """
        CREATE TABLE editor_preferences (
            id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
            keymap_json TEXT NOT NULL,
            layouts_json TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        """,
        """
        CREATE TABLE derivative_requests (
            file_id TEXT NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            kind TEXT NOT NULL,
            requested_by TEXT NOT NULL,
            requested_at TEXT NOT NULL,
            PRIMARY KEY (file_id, kind)
        );
        """,
        """
        DROP TRIGGER timeline_ops_no_delete;
        CREATE TRIGGER timeline_ops_no_delete BEFORE DELETE ON timeline_ops
        WHEN EXISTS (SELECT 1 FROM timelines WHERE id = OLD.timeline_id)
        BEGIN
            SELECT RAISE(ABORT, 'timeline_ops is append-only');
        END;
        """,
        "ALTER TABLE segmentation_masks ADD COLUMN track_files_json TEXT NULL;",
        """
        CREATE TABLE render_jobs (
            execution_id TEXT NOT NULL PRIMARY KEY,
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            timeline_id TEXT NOT NULL REFERENCES timelines(id) ON DELETE CASCADE,
            revision INTEGER NOT NULL CHECK (revision >= 1),
            status TEXT NOT NULL CHECK (status IN ('Queued','Running','Passed','Failed','Cancelled')),
            config_json TEXT NOT NULL,
            output_file_name TEXT NOT NULL,
            output_file_id TEXT NULL,
            error_code TEXT NULL,
            error_message TEXT NULL,
            report_json TEXT NULL,
            created_at TEXT NOT NULL,
            started_at TEXT NULL,
            completed_at TEXT NULL
        );
        CREATE INDEX ix_render_jobs_timeline ON render_jobs(timeline_id, created_at);
        """,
        """
        CREATE TABLE timeline_tool_change_sets (
            id TEXT NOT NULL PRIMARY KEY,
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            timeline_id TEXT NOT NULL,
            user_id TEXT NOT NULL,
            organization_id TEXT NOT NULL,
            agent TEXT NOT NULL,
            client_label TEXT NULL,
            base_revision INTEGER NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('running', 'pending', 'accepted', 'rejected', 'failed', 'expired', 'finished')),
            outcome_json TEXT NOT NULL,
            actions_json TEXT NOT NULL,
            bound_json TEXT NULL,
            seqs_json TEXT NULL,
            next_seq INTEGER NULL,
            ops_json TEXT NULL,
            ops_after_seq INTEGER NULL,
            revision INTEGER NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            expires_at TEXT NULL,
            decided_at TEXT NULL
        );
        CREATE INDEX ix_timeline_tool_change_sets_open ON timeline_tool_change_sets(timeline_id, user_id, agent, status, created_at);
        CREATE INDEX ix_timeline_tool_change_sets_window ON timeline_tool_change_sets(user_id, project_id, agent, updated_at);
        """,
        """
        CREATE TABLE transcription_consents (
            project_id TEXT NOT NULL PRIMARY KEY REFERENCES projects(id) ON DELETE CASCADE,
            consented_at TEXT NOT NULL
        );
        """,
        "ALTER TABLE transcription_consents ADD COLUMN provider_host TEXT NULL;",
        """
        CREATE TABLE ai_consents (
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            capability TEXT NOT NULL,
            consented_at TEXT NOT NULL,
            destination TEXT NOT NULL,
            PRIMARY KEY (project_id, capability)
        );
        """,
    ];

    private readonly string _connectionString;

    public LocalStore(string root)
    {
        Root = Path.GetFullPath(root);
        var stateDirectory = Path.Combine(Root, StateDirectoryName);
        CreatePrivateDirectory(stateDirectory);
        DatabasePath = Path.Combine(stateDirectory, DatabaseFileName);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
        }.ToString();
        Migrate();
    }

    public string Root { get; }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            PrivateDirectory.CreateOwnerOnly(path);
            return;
        }

        const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, PrivateMode);
        File.SetUnixFileMode(path, PrivateMode);
    }

    public string DatabasePath { get; }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        Execute(connection, "PRAGMA journal_mode = WAL;");
        Execute(connection, "PRAGMA foreign_keys = ON;");
        return connection;
    }

    public int SchemaVersion()
    {
        using var connection = Open();
        return ReadSchemaVersion(connection);
    }

    public ProjectRecord UpsertProject(string name, string path)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, path, created_at FROM projects WHERE path = $path";
        command.Parameters.AddWithValue("$path", path);
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                return ReadProject(reader);
            }
        }

        var created = new ProjectRecord(Guid.NewGuid(), name, path, DateTimeOffset.UtcNow);
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO projects (id, name, path, created_at) VALUES ($id, $name, $path, $created)";
        insert.Parameters.AddWithValue("$id", created.Id.ToString());
        insert.Parameters.AddWithValue("$name", created.Name);
        insert.Parameters.AddWithValue("$path", created.Path);
        insert.Parameters.AddWithValue("$created", created.CreatedAt.ToString("O"));
        insert.ExecuteNonQuery();
        return created;
    }

    public IReadOnlyList<ProjectRecord> ListProjects()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, path, created_at FROM projects ORDER BY name";
        using var reader = command.ExecuteReader();
        var result = new List<ProjectRecord>();
        while (reader.Read())
        {
            result.Add(ReadProject(reader));
        }

        return result;
    }

    public ProjectRecord? FindProject(Guid projectId) =>
        ListProjects().FirstOrDefault(project => project.Id == projectId);

    public IReadOnlyList<FileRecord> ListFiles(Guid projectId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, project_id, rel_path, size, mtime_ticks, sha256, kind, probe_json, state, indexed_at FROM files WHERE project_id = $project ORDER BY rel_path";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        using var reader = command.ExecuteReader();
        var result = new List<FileRecord>();
        while (reader.Read())
        {
            result.Add(ReadFile(reader));
        }

        return result;
    }

    public void InsertFile(FileRecord file)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO files (id, project_id, rel_path, size, mtime_ticks, sha256, kind, probe_json, state, indexed_at)
            VALUES ($id, $project, $rel, $size, $mtime, $sha, $kind, $probe, $state, $indexed)
            """;
        BindFile(command, file);
        command.ExecuteNonQuery();
    }

    public void UpdateFile(FileRecord file)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE files SET rel_path = $rel, size = $size, mtime_ticks = $mtime, sha256 = $sha, kind = $kind,
                probe_json = $probe, state = $state, indexed_at = $indexed
            WHERE id = $id AND project_id = $project
            """;
        BindFile(command, file);
        command.ExecuteNonQuery();
    }

    public void SetFileState(Guid fileId, string state)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE files SET state = $state WHERE id = $id";
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$id", fileId.ToString());
        command.ExecuteNonQuery();
    }

    public IReadOnlySet<(string Kind, string Version)> AnalysisKeys(string fileSha256)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, version FROM analysis_results WHERE file_sha256 = $sha";
        command.Parameters.AddWithValue("$sha", fileSha256);
        using var reader = command.ExecuteReader();
        var keys = new HashSet<(string, string)>();
        while (reader.Read())
        {
            keys.Add((reader.GetString(0), reader.GetString(1)));
        }

        return keys;
    }

    public AnalysisRecord? GetAnalysis(string fileSha256, string kind, string version)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT file_sha256, kind, version, json, error_code, created_at FROM analysis_results WHERE file_sha256 = $sha AND kind = $kind AND version = $version";
        command.Parameters.AddWithValue("$sha", fileSha256);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$version", version);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new AnalysisRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5)))
            : null;
    }

    public void SaveAnalysis(AnalysisRecord record)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT OR REPLACE INTO analysis_results (file_sha256, kind, version, json, error_code, created_at)
            VALUES ($sha, $kind, $version, $json, $error, $created)
            """;
        command.Parameters.AddWithValue("$sha", record.FileSha256);
        command.Parameters.AddWithValue("$kind", record.Kind);
        command.Parameters.AddWithValue("$version", record.Version);
        command.Parameters.AddWithValue("$json", record.Json);
        command.Parameters.AddWithValue("$error", (object?)record.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", record.CreatedAt.ToString("O"));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void DeleteAnalysis(string fileSha256, string kind, string version)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM analysis_results WHERE file_sha256 = $sha AND kind = $kind AND version = $version";
        command.Parameters.AddWithValue("$sha", fileSha256);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$version", version);
        command.ExecuteNonQuery();
    }

    public void DeleteFile(Guid fileId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM files WHERE id = $id";
        command.Parameters.AddWithValue("$id", fileId.ToString());
        command.ExecuteNonQuery();
    }

    private void Migrate()
    {
        using var connection = Open();
        Execute(connection, "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL);");
        var current = ReadSchemaVersion(connection);
        if (current > Migrations.Length)
        {
            throw new InvalidOperationException($"SCHEMA_TOO_NEW: database is at version {current}, this build knows {Migrations.Length}.");
        }

        for (var index = current; index < Migrations.Length; index++)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = Migrations[index];
            command.ExecuteNonQuery();
            using var stamp = connection.CreateCommand();
            stamp.Transaction = transaction;
            stamp.CommandText = "DELETE FROM schema_version; INSERT INTO schema_version (version) VALUES ($version);";
            stamp.Parameters.AddWithValue("$version", index + 1);
            stamp.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    private static int ReadSchemaVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void BindFile(SqliteCommand command, FileRecord file)
    {
        command.Parameters.AddWithValue("$id", file.Id.ToString());
        command.Parameters.AddWithValue("$project", file.ProjectId.ToString());
        command.Parameters.AddWithValue("$rel", file.RelPath);
        command.Parameters.AddWithValue("$size", file.Size);
        command.Parameters.AddWithValue("$mtime", file.MtimeTicks);
        command.Parameters.AddWithValue("$sha", file.Sha256);
        command.Parameters.AddWithValue("$kind", file.Kind);
        command.Parameters.AddWithValue("$probe", (object?)file.ProbeJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", file.State);
        command.Parameters.AddWithValue("$indexed", file.IndexedAt.ToString("O"));
    }

    private static ProjectRecord ReadProject(SqliteDataReader reader) =>
        new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3)));

    private static FileRecord ReadFile(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            Guid.Parse(reader.GetString(1)),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8),
            DateTimeOffset.Parse(reader.GetString(9)));
}
