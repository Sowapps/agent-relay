using Microsoft.Data.Sqlite;

namespace AgentRelay.Infrastructure;

public sealed class RelayDatabase
{
    public string DataDirectory { get; }
    private readonly string connectionString;
    private readonly bool readOnly;
    public RelayDatabase(string dataDirectory) : this(dataDirectory, readOnly: false) { }

    internal RelayDatabase(string dataDirectory, bool readOnly)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        this.readOnly = readOnly;
        connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath(DataDirectory),
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString();
        if (readOnly) return;
        Directory.CreateDirectory(dataDirectory);
        using var connection = Open();
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(version.ExecuteScalar()) is < 0 or > 4) throw new InvalidOperationException("Unsupported database schema.");
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            CREATE TABLE IF NOT EXISTS exchanges(request_id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS work(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS result_revisions(project_id TEXT PRIMARY KEY,revision INTEGER NOT NULL);
            CREATE TRIGGER IF NOT EXISTS work_result_revision_insert AFTER INSERT ON work BEGIN
                INSERT INTO result_revisions(project_id,revision)
                SELECT json_extract(new.payload,'$.request.scope.projectId'),1
                WHERE json_extract(new.payload,'$.request.scope.projectId') IS NOT NULL
                ON CONFLICT(project_id) DO UPDATE SET revision=revision+1;
            END;
            CREATE TRIGGER IF NOT EXISTS work_result_revision_update AFTER UPDATE OF payload ON work
            WHEN old.payload IS NOT new.payload BEGIN
                INSERT INTO result_revisions(project_id,revision)
                SELECT project_id,1 FROM (
                    SELECT json_extract(old.payload,'$.request.scope.projectId') AS project_id
                    UNION SELECT json_extract(new.payload,'$.request.scope.projectId')
                ) WHERE project_id IS NOT NULL
                ON CONFLICT(project_id) DO UPDATE SET revision=revision+1;
            END;
            CREATE TRIGGER IF NOT EXISTS work_result_revision_delete AFTER DELETE ON work BEGIN
                INSERT INTO result_revisions(project_id,revision)
                SELECT json_extract(old.payload,'$.request.scope.projectId'),1
                WHERE json_extract(old.payload,'$.request.scope.projectId') IS NOT NULL
                ON CONFLICT(project_id) DO UPDATE SET revision=revision+1;
            END;
            CREATE TABLE IF NOT EXISTS inbox(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sessions(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS session_runtime(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS session_workspaces(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workspace_identities(workspace_id TEXT PRIMARY KEY,resource TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS transfers(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS connections(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_creations(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_links(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_github(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_environment_requests(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS project_environment_requests_project ON project_environment_requests(json_extract(payload,'$.projectId'));
            CREATE INDEX IF NOT EXISTS project_links_connection ON project_links(json_extract(payload,'$.connectionId'));
            CREATE TABLE IF NOT EXISTS cursors(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS work_events(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS dispatches(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS reaction_settings(project_id TEXT PRIMARY KEY,payload TEXT NOT NULL,after_event INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS reaction_runs(id TEXT PRIMARY KEY,project_id TEXT NOT NULL,source_id TEXT NOT NULL,
                rule_id TEXT NOT NULL,payload TEXT NOT NULL,last_checked INTEGER NOT NULL DEFAULT 0,UNIQUE(project_id,source_id,rule_id));
            CREATE INDEX IF NOT EXISTS reaction_pending ON reaction_runs(last_checked) WHERE json_extract(payload,'$.state') IN ('waiting_for_release','ready');
            CREATE INDEX IF NOT EXISTS event_completed_project ON work_events(json_extract(payload,'$.projectId'))
                WHERE json_extract(payload,'$.state')='completed';
            CREATE INDEX IF NOT EXISTS event_project_task ON work_events(json_extract(payload,'$.projectId'),json_extract(payload,'$.taskId'));
            CREATE INDEX IF NOT EXISTS work_project ON work(json_extract(payload,'$.request.scope.projectId'));
            CREATE INDEX IF NOT EXISTS work_session_approval ON work(json_extract(payload,'$.request.sessionId'))
                WHERE json_extract(payload,'$.state')='awaiting_approval';
            CREATE INDEX IF NOT EXISTS work_session_stopping ON work(json_extract(payload,'$.request.sessionId'))
                WHERE {{SqliteWorkStore.PendingApprovalStop}};
            DROP INDEX IF EXISTS work_session_retained_approval;
            CREATE INDEX IF NOT EXISTS work_session_unresolved_approval ON work(json_extract(payload,'$.request.sessionId'))
                WHERE {{SqliteWorkStore.RetainedApproval}};
            CREATE INDEX IF NOT EXISTS inbox_project_recipient ON inbox(json_extract(payload,'$.projectId'),json_extract(payload,'$.recipientEndpointId'));
            CREATE INDEX IF NOT EXISTS inbox_request_reply ON inbox(json_extract(payload,'$.inReplyTo')) WHERE json_extract(payload,'$.inReplyTo') IS NOT NULL;
            CREATE INDEX IF NOT EXISTS work_retry_due ON work({{SqliteWorkStore.RetryDue}}) WHERE {{SqliteWorkStore.DeferredState}};
            CREATE INDEX IF NOT EXISTS work_reply_observation ON work(id) WHERE {{SqliteWorkStore.ReplyObservationState}};
            CREATE INDEX IF NOT EXISTS work_cancellation_follow_up ON work(id) WHERE {{SqliteWorkStore.PendingFollowUp}};
            CREATE INDEX IF NOT EXISTS work_reply_session ON work(json_extract(payload,'$.request.sessionId')) WHERE {{SqliteWorkStore.ReplyObservationState}};
            CREATE INDEX IF NOT EXISTS work_retry_session ON work(json_extract(payload,'$.request.sessionId')) WHERE {{SqliteWorkStore.DeferredState}};
            UPDATE work SET payload=json_set(payload,'$.approvalStopRequestedAt',json_extract(payload,'$.cancellationRequestedAt'))
            WHERE json_extract(payload,'$.approvalStopRequestedAt') IS NULL
              AND json_extract(payload,'$.cancellationRequestedAt') IS NOT NULL
              AND json_extract(payload,'$.cancellationConfirmedAt') IS NULL
              AND id IN (SELECT json_extract(payload,'$.retiredForCancellationId') FROM sessions
                         WHERE json_extract(payload,'$.retiredForCancellationId') IS NOT NULL);
            PRAGMA user_version=4;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal static string DatabasePath(string dataDirectory)
    {
        // Native SQLite also opens journal/WAL siblings.
        return RuntimePaths.WindowsExtendedPath(Path.Combine(dataDirectory, "relay.sqlite"));
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            if (readOnly) return connection;
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
}
