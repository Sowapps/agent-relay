using AgentRelay.Core;
using Microsoft.Data.Sqlite;

namespace AgentRelay.Infrastructure;

public sealed class ProjectJournal(RelayDatabase database, TimeProvider? clock = null) : IRelayJournal
{
    internal const int PageByteLimit = 400 * 1024;
    private readonly ResultReadSnapshots resultSnapshots = new(clock ?? TimeProvider.System);
    internal void PruneResultSnapshots() => resultSnapshots.PruneExpired();

    public Task<ReadPage<WorkRecord>> OperationsAsync(ReadQuery query, CancellationToken token) =>
        ReadAsync<WorkRecord>("work", query, null, token);
    public async Task<ReadPage<WorkRecord>> SnapshotOperationsAsync(ReadQuery query, ResultsReadAccess access, CancellationToken token)
    {
        ValidateQuery(query);
        if (query.SnapshotToken is { } snapshot)
            return await resultSnapshots.ReadAsync(snapshot, query, access, ReadResultRevisionAsync, token);
        if (!query.Consistent || query.Cursor is not null || query.ReleaseSnapshot)
            throw new RelayException("invalid_query", "Start a consistent result read without a cursor, or supply an existing snapshot token.", false);
        return await resultSnapshots.CaptureAsync(query, access, CaptureResultsAsync, ReadResultRevisionAsync, token);
    }

    private async Task<(long Revision, List<byte[]> Rows)> CaptureResultsAsync(ReadQuery query, CancellationToken token)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var revision = await ResultRevisionAsync(connection, transaction, query.ProjectId, token);
        using var command = ReadCommand(connection, "work", query, null, false, null, bounded: false);
        command.Transaction = transaction;
        using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<byte[]>();
        var bytes = 0;
        while (await reader.ReadAsync(token))
        {
            var preview = Preview(RelayJson.Deserialize<WorkRecord>(reader.GetString(1)));
            var serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(preview, RelayJson.Options);
            if (serialized.Length > PageByteLimit)
                throw new RelayException("result_too_large", "A result exceeds the page budget; use its exact operation or artifact reference.", false);
            bytes += serialized.Length;
            if (bytes > ResultReadSnapshots.MaxCaptureBytes || rows.Count == ResultReadSnapshots.MaxCaptureRows)
                throw new RelayException("results_snapshot_too_large", "Narrow the result filters or date range before taking a consistent snapshot.", false);
            rows.Add(serialized);
        }
        return (revision, rows);
    }

    private async Task<long> ReadResultRevisionAsync(Guid project, CancellationToken token)
    {
        using var connection = database.Open();
        return await ResultRevisionAsync(connection, null, project, token);
    }

    private static async Task<long> ResultRevisionAsync(SqliteConnection connection, SqliteTransaction? transaction,
        Guid project, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision FROM result_revisions WHERE project_id=$project";
        command.Parameters.AddWithValue("$project", project.ToString("D"));
        return await command.ExecuteScalarAsync(token) is long revision ? revision : 0;
    }
    public Task<ReadPage<InboxMessage>> MessagesAsync(ReadQuery query, Guid recipientId, CancellationToken token) =>
        ReadAsync<InboxMessage>("inbox", query, recipientId, token);
    public Task<ReadPage<RelaySession>> SessionsAsync(ReadQuery query, Guid ownerId, CancellationToken token, SessionMandate[]? mandates = null) =>
        ReadAsync<RelaySession>("sessions", query, ownerId, token, mandates: mandates);
    public Task<ReadPage<WorkEvent>> EventsAsync(ReadQuery query, CancellationToken token) => ReadAsync<WorkEvent>("work_events", query, null, token);
    public Task RecordIncidentAsync(WorkEvent incident, CancellationToken token) =>
        new SqliteDocuments<WorkEvent>(database, "work_events").SaveAsync(incident.Id, incident, token);

    // Local administrator observation only: does not poll an agent or advance its inbox cursor.
    internal Task<ReadPage<InboxMessage>> ObserveMessagesAsync(ReadQuery query, CancellationToken token) => ReadAsync<InboxMessage>("inbox", query, null, token, incrementalInbox: false);
    internal Task<ReadPage<RelaySession>> ObserveSessionsAsync(ReadQuery query, CancellationToken token) => ReadAsync<RelaySession>("sessions", query, null, token);

    // Keep participant messages in the same journal and under the same ordered cursor as native replies.
    public Task<InboxMessage?> FindParticipantMessageAsync(Guid project, Guid id, CancellationToken token) =>
        ReadParticipantAsync(project, "id=$id", id, null, null, token);

    public Task<InboxMessage?> FindParticipantReplyAsync(InboxMessage message, CancellationToken token) =>
        ReadParticipantAsync(message.ProjectId!.Value, "json_extract(payload,'$.inReplyTo')=$id AND " +
            "json_extract(payload,'$.senderEndpointId')=$sender AND json_extract(payload,'$.recipientEndpointId')=$recipient",
            message.Id, message.RecipientEndpointId, message.SenderEndpointId, token);

    public async Task<InboxMessage> AddParticipantMessageAsync(InboxMessage message, CancellationToken token)
    {
        await new SqliteWorkStore(database).AddInboxAsync(message, token);
        return await FindParticipantMessageAsync(message.ProjectId!.Value, message.Id, token)
            ?? throw new RelayException("message_id_conflict", "This message ID is already reserved.", false);
    }

    public async Task<InboxMessage> AcknowledgeParticipantMessageAsync(Guid project, Guid id, Guid recipient, CancellationToken token)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE inbox SET payload=json_set(payload,'$.readAt',coalesce(json_extract(payload,'$.readAt'),$readAt))
            WHERE id=$id AND json_extract(payload,'$.projectId')=$project
            AND json_extract(payload,'$.recipientEndpointId')=$recipient AND json_extract(payload,'$.channel')='participant'
            RETURNING payload
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$project", project.ToString("D"));
        command.Parameters.AddWithValue("$recipient", recipient.ToString("D"));
        command.Parameters.AddWithValue("$readAt", DateTimeOffset.UtcNow.ToString("O"));
        return await command.ExecuteScalarAsync(token) is string payload ? RelayJson.Deserialize<InboxMessage>(payload)
            : throw new RelayException("not_found", "No participant message can be acknowledged by this recipient.", false);
    }

    private async Task<InboxMessage?> ReadParticipantAsync(Guid project, string condition, Guid id, Guid? sender, Guid? recipient, CancellationToken token)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM inbox WHERE json_extract(payload,'$.projectId')=$project AND " +
            "json_extract(payload,'$.channel')='participant' AND " + condition + " ORDER BY rowid LIMIT 1";
        command.Parameters.AddWithValue("$project", project.ToString("D"));
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        if (sender is { } from) command.Parameters.AddWithValue("$sender", from.ToString("D"));
        if (recipient is { } to) command.Parameters.AddWithValue("$recipient", to.ToString("D"));
        return await command.ExecuteScalarAsync(token) is string payload ? RelayJson.Deserialize<InboxMessage>(payload) : null;
    }

    private async Task<ReadPage<T>> ReadAsync<T>(string table, ReadQuery query, Guid? recipient, CancellationToken token,
        bool incrementalInbox = true, SessionMandate[]? mandates = null)
    {
        ValidateQuery(query);
        var incremental = table == "inbox" && incrementalInbox;
        using var connection = database.Open();
        using var command = ReadCommand(connection, table, query, recipient, incremental, mandates);
        using var reader = await command.ExecuteReaderAsync(token);
        var items = new List<T>(); long? last = null; var more = false; var payloadBytes = 0;
        while (await reader.ReadAsync(token))
        {
            if (items.Count == query.Limit) { more = true; break; }
            var item = RelayJson.Deserialize<T>(reader.GetString(1));
            if (item is WorkRecord record) item = (T)(object)Preview(record);
            var size = System.Text.Encoding.UTF8.GetByteCount(RelayJson.Serialize(item));
            if (items.Count > 0 && payloadBytes + size > PageByteLimit) { more = true; break; }
            if (size > PageByteLimit) throw new RelayException("result_too_large", "A retained record exceeds the bounded page budget; use its exact operation/artifact reference.");
            payloadBytes += size; items.Add(item); last = reader.GetInt64(0);
        }
        return new(items, incremental ? last ?? query.Cursor : more ? last : null, more);
    }

    private static WorkRecord Preview(WorkRecord record) => record with
    {
        Request = record.Request with { Text = record.Request.Text[..Math.Min(140, record.Request.Text.Length)] },
        Result = record.Result is null ? null : record.Result with { Output = record.Result.Output[..Math.Min(1000, record.Result.Output.Length)],
            ErrorOutput = "", Details = new Dictionary<string, string> { ["previewOnly"] = "true" } },
        Error = record.Error?[..Math.Min(300, record.Error.Length)]
    };

    private static void ValidateQuery(ReadQuery query)
    {
        if (query.ProjectId == Guid.Empty || query.Limit is < 1 or > 100 || query.Cursor < 0 || query.Search?.Length > 200 || query.Since > query.Until)
            throw new RelayException("invalid_query", "Expected a project, limit1..100, nonnegative cursor and valid date/search bounds.");
    }

    private static SqliteCommand ReadCommand(SqliteConnection connection, string table, ReadQuery query, Guid? recipient,
        bool incremental, SessionMandate[]? mandates, bool bounded = true)
    {
        var command = connection.CreateCommand();
        var fields = table == "work" ? "request." : "";
        var scope = table == "work" ? "request.scope." : table == "sessions" ? "definition.scope." : "";
        var clauses = new List<string>();
        void Equal(string parameter, string field, object? value)
        {
            if (value is null) return;
            clauses.Add("json_extract(payload,'$." + field + "')=$" + parameter); command.Parameters.AddWithValue("$" + parameter, value);
        }
        Equal("project", scope + "projectId", query.ProjectId.ToString("D"));
        if (table == "sessions" && recipient is not null && mandates is { Length: > 0 })
        {
            clauses.Add("""
                (json_extract(payload,'$.definition.scope.senderId')=$recipient OR EXISTS (
                    SELECT 1 FROM json_each($mandates)
                    WHERE json_extract(value,'$.sessionId')=json_extract(payload,'$.id')
                    AND json_extract(value,'$.ownerId')=json_extract(payload,'$.definition.scope.senderId')))
                """);
            command.Parameters.AddWithValue("$recipient", recipient.Value.ToString("D"));
            command.Parameters.AddWithValue("$mandates", RelayJson.Serialize(mandates));
        }
        else Equal("recipient", table == "sessions" ? "definition.scope.senderId" : "recipientEndpointId", recipient?.ToString("D"));
        Equal("endpoint", table == "work" ? "request.scope.recipientId" : table == "sessions" ? "definition.scope.recipientId" : table == "work_events" ? "endpointId" : "senderEndpointId", query.EndpointId?.ToString("D"));
        Equal("session", table == "sessions" ? "id" : fields + "sessionId", query.SessionId?.ToString("D"));
        if (table == "work")
        {
            if (!query.IncludeDeleted) clauses.Add("coalesce(json_extract(payload,'$.administration.disposition'),'active') <> 'deleted'");
            Equal("task", "request.taskId", query.TaskId?.ToString("D")); Equal("kind", "request.kind", query.Kind); Equal("state", "state", query.State);
        }
        if (table == "sessions") Equal("state", "state", query.State);
        if (table == "inbox" && query.Kind == "participant") Equal("channel", "channel", "participant");
        if (table == "work_events") { Equal("task", "taskId", query.TaskId?.ToString("D")); Equal("state", "state", query.State); }
        var date = table is "work" or "sessions" ? "createdAt" : table == "work_events" ? "occurredAt" : "receivedAt";
        if (query.Since is { } since) { clauses.Add("julianday(json_extract(payload,'$." + date + "'))>=julianday($since)"); command.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("O")); }
        if (query.Until is { } until) { clauses.Add("julianday(json_extract(payload,'$." + date + "'))<=julianday($until)"); command.Parameters.AddWithValue("$until", until.ToUniversalTime().ToString("O")); }
        if (query.Search is { Length: > 0 } search)
        {
            clauses.Add(table switch
            {
                "work" => "instr(lower(coalesce(json_extract(payload,'$.metadata.label'),'')||char(10)||coalesce(json_extract(payload,'$.request.text'),'')||char(10)||coalesce(json_extract(payload,'$.result.output'),'')),lower($search))>0",
                "sessions" => "instr(lower(json_extract(payload,'$.name')),lower($search))>0",
                "work_events" => "instr(lower(coalesce(json_extract(payload,'$.id'),'')||' '||coalesce(json_extract(payload,'$.requestId'),'')||' '||coalesce(json_extract(payload,'$.incident.correlationId'),'')||' '||coalesce(json_extract(payload,'$.incident.operation'),'')||' '||coalesce(json_extract(payload,'$.errorCode'),'')),lower($search))>0",
                _ => "instr(lower(json_extract(payload,'$.text')),lower($search))>0"
            });
            command.Parameters.AddWithValue("$search", search);
        }
        if (query.Cursor is { } cursor) { clauses.Add("rowid" + (incremental ? ">" : "<") + "$cursor"); command.Parameters.AddWithValue("$cursor", cursor); }
        command.CommandText = "SELECT rowid,payload FROM " + table + " WHERE " + string.Join(" AND ", clauses) +
            " ORDER BY rowid " + (incremental ? "ASC" : "DESC");
        if (bounded)
        {
            command.CommandText += " LIMIT $limit";
            command.Parameters.AddWithValue("$limit", query.Limit + 1);
        }
        return command;
    }
}
