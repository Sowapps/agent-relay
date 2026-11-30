using AgentRelay.Core;
using AgentRelay.Infrastructure;
using AgentRelay.Protocol;
using System.Text.Json;

internal static class SessionWorkspaceScenarios
{
    public static async Task Run(string data)
    {
        var project = Guid.NewGuid();
        var owner = new RelayEndpoint(Guid.NewGuid(), "Owner", "local-files", "local");
        var manager = new RelayEndpoint(Guid.NewGuid(), "Manager", "local-files", "local");
        var receiver = new RelayEndpoint(Guid.NewGuid(), "Codex", "wsl-agent", "codex");
        var principal = new RelayWorkspace(Guid.NewGuid(), receiver.Id, "Primary", "/primary");
        var extra = new RelayWorkspace(Guid.NewGuid(), receiver.Id, "Extra", "/extra");
        var definition = new SessionDefinition(Guid.NewGuid(), "Session", new(project, owner.Id, receiver.Id, principal.Id),
            receiver, principal, true, [extra]);
        var permissions = new WorkspaceAccess[] { new(principal.Id, true, true), new(extra.Id, true, true) };
        var policy = new ProjectPolicy(new Configuration(new(1, [new(project, "Project")], [owner, manager, receiver], [principal, extra],
        [
            new(project, owner.Id, "secondary", [RelayCapabilities.ManageSession, RelayCapabilities.LocalWork], permissions),
            new(project, manager.Id, "secondary", [RelayCapabilities.ManageProject, RelayCapabilities.LocalWork], permissions),
            new(project, receiver.Id, "main", [RelayCapabilities.LocalWork], permissions)
        ])));
        var snapshot = new SessionSnapshot(definition.Id, definition.Name, definition.Scope, "closed");
        var arguments = new { project_id = project, endpoint_id = receiver.Id, workspace_id = principal.Id,
            session_id = definition.Id, name = definition.Name };
        var original = McpToolCatalog.ResolveOperation(new(Guid.NewGuid(), "open_session", 1, JsonSerializer.SerializeToElement(arguments)));
        var extended = McpToolCatalog.ResolveOperation(new(Guid.NewGuid(), "open_session", 2, JsonSerializer.SerializeToElement(new
        {
            arguments.project_id, arguments.endpoint_id, arguments.workspace_id, arguments.session_id, arguments.name,
            additional_workspace_ids = new[] { extra.Id }
        })));
        Assert(original.AdditionalWorkspaces is null && extended.AdditionalWorkspaces?.Single() == extra.Id, "MCP creation revisions");
        var routed = McpToolCatalog.ResolveOperation(new(Guid.NewGuid(), "set_session_workspaces", 1, JsonSerializer.SerializeToElement(new
        {
            session_id = definition.Id, change_id = Guid.NewGuid(), expected_revision = 0, workspace_ids = Array.Empty<Guid>()
        })));
        Assert(routed.SessionId == definition.Id && routed.WorkspaceChange is { Workspaces.Length: 0, ExpectedRevision: 0 }, "MCP removal route");
        var admin = new CallerIdentity(manager.Id, [project]);
        policy.DemandSessionWorkspaceManagement(admin, snapshot);
        Assert(policy.SessionWorkspaces(admin, definition.Scope, [extra.Id]).Single() == extra, "manager resolves workspace");
        await Refuses("capability_denied", () => { policy.DemandSessionWorkspaceManagement(new(receiver.Id, [project]), snapshot); return Task.CompletedTask; });
        await Refuses("capability_denied", () => { policy.DemandSessionWorkspaceManagement(new(manager.Id, []), snapshot); return Task.CompletedTask; });
        await Refuses("invalid_workspace", () => { policy.SessionWorkspaces(admin, definition.Scope, [principal.Id]); return Task.CompletedTask; });

        var token = CancellationToken.None;
        SessionWorkspaceStore Open() => new(new RelayDatabase(data));
        var store = Open();
        var opened = await store.ReadAsync(definition, token);
        Assert(opened.View.Pending && opened.View.Desired.SequenceEqual([extra.Id]) && opened.View.Applied.Length == 0, "initial intent durably comes from session definition");
        await store.ConfirmAsync(definition, 0, token);
        var remove = new SessionWorkspaceChange(Guid.NewGuid(), 0, []);
        await store.SetAsync(definition, manager.Id, remove, [], token);
        await store.ConfirmAsync(definition, 0, token);
        var restarted = Open();
        var pending = (await restarted.ReadAsync(definition, token)).View;
        Assert(pending is { Revision: 1, Pending: true } && pending.Applied.SequenceEqual([extra.Id]) && pending.Desired.Length == 0,
            "removal remains pending after restart and a stale launch observation");
        await Refuses("session_workspaces_conflict", () => restarted.SetAsync(definition, manager.Id, new(Guid.NewGuid(), 0, [extra.Id]), [extra], token));
        await restarted.ConfirmAsync(definition, 1, token);
        var add = new SessionWorkspaceChange(Guid.NewGuid(), 1, [extra.Id]);
        await restarted.SetAsync(definition, manager.Id, add, [extra], token);
        await restarted.SetAsync(definition, manager.Id, remove, [], token);
        await Refuses("id_conflict", () => restarted.SetAsync(definition, manager.Id, remove with { Workspaces = [extra.Id] }, [extra], token));
        Assert((await restarted.ReadAsync(definition, token)).View is { Revision: 2, Pending: true }, "an old retry cannot change the newer configuration");
        await restarted.ConfirmAsync(definition, 2, token);
        Assert((await Open().ReadAsync(definition, token)).View is { Revision: 2, Pending: false }, "matching launch confirmation is durable");
        await CheckIdleGateAsync(data, policy, snapshot, definition, manager.Id);
        Console.WriteLine("PASS: workspace authority, isolation, persisted revision, conflicts, replay and launch confirmation");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task CheckIdleGateAsync(string data, ProjectPolicy policy, SessionSnapshot snapshot, SessionDefinition definition,
        Guid actor)
    {
        var token = CancellationToken.None;
        var database = new RelayDatabase(data);
        var folders = new SessionWorkspaceStore(database);
        var records = new SqliteDocuments<RelaySession>(database, "sessions");
        var profile = new WslProfile("fixture", "Fixture", "test", "test", "/fixture", "codex", []);
        var now = DateTimeOffset.UtcNow;
        var retained = new RelaySession(snapshot.Id, snapshot.Name, profile.Id, profile, profile.Root, "closed", now, now, Definition: definition);
        await folders.SetAsync(definition, actor, new(Guid.NewGuid(), 2, []), [], token);
        await records.SaveAsync(snapshot.Id, retained, token);
        Assert((await folders.PendingAsync(token)).Count == 0, "voluntarily closed sessions are excluded from the worker");
        await records.SaveAsync(snapshot.Id, retained with { State = "created" }, token);
        Assert((await folders.PendingAsync(token)).Single() == (snapshot.Id, 3), "pending intent survives reading from a reopened database");

        var store = new SqliteWorkStore(database);
        var adapter = new IdleFixture(snapshot);
        await using var work = new WorkService(store, adapter, () => []);
        var application = new RelayApplication(policy, work, adapter, null!);
        int calls = 0;
        Task Count(SessionSnapshot session, CancellationToken stopping) { calls++; return Task.CompletedTask; }
        Assert(!await application.RunAtSessionIdleAsync(snapshot.Id, Count, token), "closed native session is not reopened");
        adapter.Snapshot = snapshot with { State = "created" };
        var request = new WorkRecord(new(Guid.NewGuid(), "fixture", "message", SessionId: snapshot.Id, Scope: snapshot.Scope),
            "awaiting_reply", now, now, ReplyDispatch: new("native", "distro", "directory"));
        await store.SaveAsync(request, token);
        Assert(!await application.RunAtSessionIdleAsync(snapshot.Id, Count, token), "reply not settled");
        await store.SaveAsync(request with { State = "awaiting_approval", ReplyDispatch = null }, token);
        Assert(!await application.RunAtSessionIdleAsync(snapshot.Id, Count, token), "approval not settled");
        await store.SaveAsync(request with { State = "completed", ReplyDispatch = null }, token);
        Assert(await application.RunAtSessionIdleAsync(snapshot.Id, async (_, _) =>
        {
            await Refuses("busy", () => application.RunAtSessionIdleAsync(snapshot.Id, Count, token));
            calls++;
        }, token) && calls == 1, "idle maintenance reserves only one lifecycle operation");
        await folders.ConfirmAsync(definition, 3, token);
        Assert((await folders.PendingAsync(token)).Count == 0, "applied revision leaves the worker queue");
    }

    private sealed class IdleFixture(SessionSnapshot snapshot) : IRelaySessions, IWorkExecutor
    {
        public SessionSnapshot Snapshot { get; set; } = snapshot;
        public Task<SessionSnapshot> GetAsync(Guid id, CancellationToken token) => Task.FromResult(Snapshot);
        public Task<SessionSnapshot> OpenAsync(SessionDefinition definition, CancellationToken token) => throw new NotSupportedException();
        public Task<SessionSnapshot> InspectAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
        public Task<ReadPage<SessionSnapshot>> ListAsync(ReadQuery query, Guid ownerId, CancellationToken token) => throw new NotSupportedException();
        public Task<SessionSnapshot> ControlAsync(Guid id, string action, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> RefreshMessagesAsync(Guid projectId, Guid recipientId, Guid? sessionId, CancellationToken token) => throw new NotSupportedException();
        public Task<WorkResult> ExecuteAsync(WorkRequest request, CancellationToken token) => throw new NotSupportedException();
    }

    private static async Task Refuses(string code, Func<Task> action)
    {
        try { await action(); }
        catch (RelayException error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected " + code);
    }

    private sealed record Configuration(ProjectConfiguration Value) : IProjectConfigurationStore
    {
        public ProjectConfiguration Load() => Value;
    }
}
