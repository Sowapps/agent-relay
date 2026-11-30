using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

internal sealed record WorkspaceChangeReceipt(Guid Actor, long ExpectedRevision, Guid[] Workspaces);

internal sealed record SessionWorkspaceConfiguration(long Revision, Guid Actor, RelayWorkspace[] Desired,
    RelayWorkspace[] Applied, long AppliedRevision, Dictionary<Guid, WorkspaceChangeReceipt>? Changes = null,
    SessionWorkspaceDiagnostic? Diagnostic = null)
{
    public SessionWorkspaceView View => new(Revision, Desired.Select(item => item.Id).ToArray(),
        Applied.Select(item => item.Id).ToArray(), Revision != AppliedRevision, Diagnostic);

    public static SessionWorkspaceConfiguration Initial(SessionDefinition definition)
    {
        var folders = definition.AdditionalWorkspaces ?? [];
        return new(0, definition.Scope.SenderId, folders, [], folders.Length == 0 ? 0 : -1);
    }
}

internal sealed class SessionWorkspaceStore(RelayDatabase database)
{
    private readonly SqliteDocuments<SessionWorkspaceConfiguration> store = new(database, "session_workspaces");
    private readonly SemaphoreSlim writes = new(1, 1);

    public async Task<SessionWorkspaceConfiguration> ReadAsync(SessionDefinition definition, CancellationToken token) =>
        await store.FindAsync(definition.Id, token) ?? SessionWorkspaceConfiguration.Initial(definition);

    internal async Task<IReadOnlyList<(Guid Session, long Revision)>> PendingAsync(CancellationToken token)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.id,json_extract(w.payload,'$.revision')
            FROM session_workspaces w JOIN sessions s ON s.id=w.id
            WHERE json_extract(w.payload,'$.revision') <> json_extract(w.payload,'$.appliedRevision')
              AND json_extract(s.payload,'$.state') NOT IN ('closed','preparing','setup_failed')
            ORDER BY w.rowid
            """;
        using var reader = await command.ExecuteReaderAsync(token);
        var candidates = new List<(Guid, long)>();
        while (await reader.ReadAsync(token)) candidates.Add((Guid.Parse(reader.GetString(0)), reader.GetInt64(1)));
        return candidates;
    }

    public async Task SetAsync(SessionDefinition definition, Guid actor, SessionWorkspaceChange change, RelayWorkspace[] desired,
        CancellationToken token)
    {
        await writes.WaitAsync(token);
        try
        {
            var current = await ReadAsync(definition, token);
            var changes = current.Changes ?? new Dictionary<Guid, WorkspaceChangeReceipt>();
            if (changes.TryGetValue(change.Id, out var previous))
            {
                if (previous.Actor != actor || previous.ExpectedRevision != change.ExpectedRevision ||
                    !previous.Workspaces.SequenceEqual(change.Workspaces.Order()))
                    throw new RelayException("id_conflict", "The workspace change ID has already been used for another change.", false);
                return;
            }
            if (change.ExpectedRevision != current.Revision)
                throw new RelayException("session_workspaces_conflict", "The workspace configuration changed. Read the current revision before editing.", false);
            changes.Add(change.Id, new(actor, change.ExpectedRevision, change.Workspaces.Order().ToArray()));
            var same = current.Desired.Length == desired.Length &&
                current.Desired.Zip(desired).All(pair => ScopedSessionContext.SameWorkspace(pair.First, pair.Second));
            var next = same && (desired.Length == 0 || current.Actor == actor) ? current :
                current with { Revision = checked(current.Revision + 1), Actor = actor, Desired = desired, Diagnostic = null };
            await store.SaveAsync(definition.Id, next with { Changes = changes }, token);
        }
        finally { writes.Release(); }
    }

    public async Task ConfirmAsync(SessionDefinition definition, long revision, CancellationToken token)
    {
        await writes.WaitAsync(token);
        try
        {
            var current = await ReadAsync(definition, token);
            if (current.Revision == revision && current.View.Pending)
                await store.SaveAsync(definition.Id, current with { Applied = current.Desired, AppliedRevision = revision, Diagnostic = null }, token);
        }
        finally { writes.Release(); }
    }

    public async Task RecordFailureAsync(SessionDefinition definition, long revision, RelayException error, CancellationToken token)
    {
        await writes.WaitAsync(token);
        try
        {
            var current = await ReadAsync(definition, token);
            if (current.Revision == revision && current.View.Pending &&
                (current.Diagnostic?.Code != error.Code || current.Diagnostic?.Message != error.Message))
                await store.SaveAsync(definition.Id, current with
                { Diagnostic = new(error.Code, error.Message, DateTimeOffset.UtcNow) }, token);
        }
        finally { writes.Release(); }
    }
}
