using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

// Session capability only; command execution/recovery and inbox import have separate owners.
public sealed class ScopedSessions(SessionService sessions, AgentControl agents, ProjectSettingsStore projects,
    ProjectJournal journal, ScopedInbox inbox, ScopedSessionContext context, Func<Guid, bool> active, bool detachedArchiveCheck = false) : IRelaySessions
{
    public async Task<SessionSnapshot> OpenAsync(SessionDefinition definition, CancellationToken token)
    {
        context.ValidateDefinition(definition);
        var record = await sessions.CreateAsync(definition.Id, definition.Name, definition.Endpoint.BindingId, token, definition);
        new ProjectPolicy(projects).Demand(new(definition.Scope.SenderId, [definition.Scope.ProjectId]), definition.Scope.ProjectId, RelayCapabilities.ManageSession);
        if (record.State == "created") await sessions.StartAsync(record.Id, token);
        return await InspectAsync(record.Id, token);
    }
    public async Task<SessionSnapshot> GetAsync(Guid id, CancellationToken token) => await SnapshotAsync(await context.RecordAsync(id, token), token);

    public async Task<SessionSnapshot> SetWorkspacesAsync(Guid id, Guid actor, SessionWorkspaceChange change, RelayWorkspace[] workspaces,
        CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        var definition = record.Definition!;
        if (!SupportsWorkspaces(record))
            throw new RelayException("session_workspaces_unsupported", "This session cannot apply additional write roots.", false);
        if (workspaces.Length != 0)
        {
            context.ValidateDefinition(definition);
            await sessions.VerifyWorkspaceTargetsAsync(definition, record.Template, workspaces, token);
        }
        await sessions.Workspaces.SetAsync(definition, actor, change, workspaces, token);
        return await SnapshotAsync(record, token);
    }
    public async Task<SessionSnapshot> InspectAsync(Guid id, CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        context.ValidateDefinition(record.Definition!);
        if (record.State is "closed" or "preparing" or "setup_failed")
            return (await SnapshotAsync(record, token)) with { Activity = new(id, "unknown", DateTimeOffset.UtcNow) };
        var agent = await agents.StatusAsync(await sessions.ResolveAsync(id, record.ProfileId, token, allowClosed: true), token);
        var observation = await sessions.ObserveAsync(id, agent, token);
        var activity = active(id) && agent.Activity == "waiting_for_input" ? "unknown" : agent.Activity;
        await sessions.ConfirmWorkspaceLaunchAsync(record.Definition!, agent, token);
        return (await SnapshotAsync(record, token)) with { State = agent.State, Diagnostic = agent.Message, NativeConversationId = agent.NativeConversationId,
            Runtime = observation, Activity = new(id, activity, observation.ObservedAt), TerminalCondition = agent.TerminalCondition };
    }

    public async Task<SessionSnapshot> InspectForArchiveAsync(Guid id, CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        context.ValidateDefinition(record.Definition!);
        if (record.State is "closed" or "preparing" or "setup_failed") return await SnapshotAsync(record, token);
        if (await sessions.VerifyDormantRetainedRootForArchiveAsync(record, token))
            return (await SnapshotAsync(record, token)) with { State = "not_started" };
        if (detachedArchiveCheck)
            throw new RelayException("archive_unverified", "The detached archive check only verifies a dormant retained root after a template relocation.", false);
        return await InspectAsync(id, token);
    }

    public async Task<ReadPage<SessionSnapshot>> ListAsync(ReadQuery query, Guid ownerId, CancellationToken token)
    {
        var page = await journal.SessionsAsync(query, ownerId, token, context.Mandates(query.ProjectId, ownerId, RelayCapabilities.ReadHistory));
        return await SnapshotsAsync(page, token);
    }
    public async Task<ReadPage<SessionSnapshot>> AllAsync(ReadQuery query, CancellationToken token)
    {
        var page = await journal.ObserveSessionsAsync(query, token);
        return await SnapshotsAsync(page, token);
    }

    public async Task<SessionSnapshot> ControlAsync(Guid id, string action, CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        context.ValidateDefinition(record.Definition!);
        if (action.StartsWith("rename:", StringComparison.Ordinal)) await sessions.RenameAsync(id, action[7..], token);
        else if (action == "start") await sessions.StartAsync(id, token);
        else if (action == "reopen") await sessions.ReopenAsync(id, token);
        else await sessions.ControlAsync(id, action == "close", token);
        return await InspectAsync(id, token);
    }

    private static bool SupportsWorkspaces(RelaySession record) => record.Template.Client == "codex" && record.Definition!.AllowLocalWork;

    private async Task<SessionSnapshot> SnapshotAsync(RelaySession record, CancellationToken token) =>
        new(record.Id, record.Name, record.Definition!.Scope, record.State, Diagnostic: record.Diagnostic, WorkActive: active(record.Id),
            WorkspaceConfiguration: SupportsWorkspaces(record) ? (await sessions.Workspaces.ReadAsync(record.Definition!, token)).View : null,
            ReplacementRequired: record.RetiredForCancellationId is not null);

    private async Task<ReadPage<SessionSnapshot>> SnapshotsAsync(ReadPage<RelaySession> page, CancellationToken token)
    {
        var result = new List<SessionSnapshot>();
        foreach (var record in page.Items.Where(item => item.Definition is not null)) result.Add(await SnapshotAsync(record, token));
        return new(result, page.NextCursor, page.HasMore, page.Warnings);
    }
    public async Task<SessionTerminal> ReadTerminalAsync(Guid id, CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        return await sessions.ReadTerminalAsync(record, token);
    }
    public async Task<TerminalSignalReceipt> SignalTerminalAsync(Guid id, string action, string? approvalRevision, CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        if (action != "escape") context.ValidateDefinition(record.Definition!);
        return await sessions.SignalTerminalAsync(record, action, approvalRevision, token);
    }
    public async Task<TerminalSignalReceipt> InputTerminalAsync(Guid id, TerminalInput input, CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        context.ValidateDefinition(record.Definition!);
        return await sessions.InputTerminalAsync(record, input, token);
    }
    public async Task<bool> CloseApprovalSessionAsync(WorkRequest request, CancellationToken token)
    {
        var record = await context.RecordAsync(request.SessionId!.Value, token);
        context.ValidateDefinition(record.Definition!);
        return await sessions.CloseApprovalSessionAsync(record, request, token);
    }
    public async Task<bool> VerifyDormantApprovalAsync(WorkRequest request, CancellationToken token)
    {
        var record = await context.RecordAsync(request.SessionId!.Value, token);
        context.ValidateDefinition(record.Definition!);
        return await sessions.VerifyDormantApprovalAsync(record, request, token);
    }
    public async Task<SessionSnapshot> ReopenPinnedAsync(Guid id, CancellationToken token)
    {
        var record = await context.RecordAsync(id, token);
        context.ValidateDefinition(record.Definition!);
        await sessions.ReopenAsync(id, token, requirePinnedConversation: true);
        return await InspectAsync(id, token);
    }
    public async Task VerifyClosedApprovalAsync(WorkRequest request, CancellationToken token)
    {
        var record = await context.RecordAsync(request.SessionId!.Value, token);
        context.ValidateDefinition(record.Definition!);
        await sessions.VerifyClosedApprovalAsync(record, request, token);
    }
    public Task<IReadOnlyList<string>> RefreshMessagesAsync(Guid projectId, Guid recipientId, Guid? sessionId, CancellationToken token)
        => inbox.RefreshAsync(projectId, recipientId, sessionId, token);
}
