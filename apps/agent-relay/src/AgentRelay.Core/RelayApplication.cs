namespace AgentRelay.Core;

public sealed record RuntimeStamp(string Generation, DateTimeOffset StartedAt);
public sealed record SessionRuntimeObservation(RuntimeStamp Host, RuntimeStamp? Distribution, RuntimeStamp? Native,
    DateTimeOffset ObservedAt, string Cause);

public sealed record SessionDefinition(Guid Id, string Name, OperationScope Scope, RelayEndpoint Endpoint,
    RelayWorkspace Workspace, bool AllowLocalWork, RelayWorkspace[]? AdditionalWorkspaces = null);
public sealed record SessionSnapshot(Guid Id, string Name, OperationScope Scope, string State, string? NativeConversationId = null,
    string? Diagnostic = null, bool WorkActive = false, SessionRuntimeObservation? Runtime = null, SessionActivityObservation? Activity = null,
    SessionWorkspaceView? WorkspaceConfiguration = null, SessionAdmissionState? Admission = null, bool ReplacementRequired = false,
    TerminalCondition? TerminalCondition = null);
public sealed record SessionActivityObservation(Guid SessionId, string State, DateTimeOffset ObservedAt, Guid? RequestId = null);
public sealed record ReadQuery(Guid ProjectId, Guid? EndpointId = null, Guid? SessionId = null, Guid? TaskId = null,
    string? Kind = null, string? State = null, string? Search = null, DateTimeOffset? Since = null, DateTimeOffset? Until = null,
    long? Cursor = null, int Limit = 50, bool IncludeDeleted = false, bool Consistent = false, Guid? SnapshotToken = null,
    bool ReleaseSnapshot = false);
public sealed record ResultsSnapshotStatus(Guid Token, long CapturedRevision, long CurrentRevision, DateTimeOffset ExpiresAt,
    bool Released = false)
{
    public bool ChangedSinceCapture => CapturedRevision != CurrentRevision;
}
public sealed record ResultsReadAccess(Guid ConnectionId, Guid EndpointId, string PolicyRevision);
public sealed record ReadPage<T>(IReadOnlyList<T> Items, long? NextCursor, bool HasMore, IReadOnlyList<string>? Warnings = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ResultsSnapshotStatus? Snapshot = null);
public sealed record HostReport(Guid EndpointId, IReadOnlyDictionary<string, string> Facts);
public interface IHostInspector { Task<HostReport> InspectAsync(RelayEndpoint endpoint, CancellationToken token); }
public interface IOperationRecovery { Task<WorkRecord> ReconcileAsync(WorkRecord record, CancellationToken token); }
public sealed record TransferPartial(Guid RequestId, string RelativePath, long Bytes, bool Exists, bool Removed);
public interface ITransferMaintenance { Task<TransferPartial> PartialAsync(WorkRequest request, bool remove, CancellationToken token); }

public interface IRelaySessions
{
    Task<ReadPage<SessionSnapshot>> AllAsync(ReadQuery query, CancellationToken token) => throw new RelayException("adapter_unavailable", "Project-wide session verification is unavailable; archival is refused.");
    Task<SessionSnapshot> OpenAsync(SessionDefinition definition, CancellationToken token);
    Task<SessionSnapshot> SetWorkspacesAsync(Guid id, Guid actor, SessionWorkspaceChange change, RelayWorkspace[] workspaces, CancellationToken token) =>
        throw new RelayException("session_workspaces_unsupported", "This session adapter does not support changing additional workspaces.", false);
    Task<SessionSnapshot> GetAsync(Guid id, CancellationToken token);
    Task<SessionSnapshot> InspectAsync(Guid id, CancellationToken token);
    Task<SessionSnapshot> InspectForArchiveAsync(Guid id, CancellationToken token) => InspectAsync(id, token);
    Task<ReadPage<SessionSnapshot>> ListAsync(ReadQuery query, Guid ownerId, CancellationToken token);
    Task<SessionSnapshot> ControlAsync(Guid id, string action, CancellationToken token);
    Task<bool> VerifyDormantApprovalAsync(WorkRequest request, CancellationToken token) => Task.FromResult(false);
    Task VerifyClosedApprovalAsync(WorkRequest request, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "The session adapter cannot verify the closed approval.", false);
    Task<SessionSnapshot> ReopenPinnedAsync(Guid id, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "The session adapter cannot verify a pinned reopen.", false);
    Task<SessionTerminal> ReadTerminalAsync(Guid id, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This session adapter has no interactive terminal.", false);
    Task<TerminalSignalReceipt> SignalTerminalAsync(Guid id, string action, string? approvalRevision, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This session adapter cannot send terminal signals.", false);
    Task<TerminalSignalReceipt> InputTerminalAsync(Guid id, TerminalInput input, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This session adapter cannot send reviewed terminal input.", false);
    // Returning false confirms the terminal is closed while process termination remains uncertain.
    Task<bool> CloseApprovalSessionAsync(WorkRequest request, CancellationToken token) =>
        throw new RelayException("cancellation_unconfirmed", "The native adapter cannot verify this terminal's closure.", false);
    Task<IReadOnlyList<string>> RefreshMessagesAsync(Guid projectId, Guid recipientId, Guid? sessionId, CancellationToken token);
}

public interface IRelayJournal
{
    Task<ReadPage<WorkRecord>> OperationsAsync(ReadQuery query, CancellationToken token);
    Task<ReadPage<WorkRecord>> SnapshotOperationsAsync(ReadQuery query, ResultsReadAccess access, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This journal does not support consistent result pagination.", false);
    Task<ReadPage<InboxMessage>> MessagesAsync(ReadQuery query, Guid recipientId, CancellationToken token);
    Task<ReadPage<WorkEvent>> EventsAsync(ReadQuery query, CancellationToken token);
    Task<InboxMessage?> FindParticipantMessageAsync(Guid project, Guid id, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This journal does not support participant messages.", false);
    Task<InboxMessage?> FindParticipantReplyAsync(InboxMessage message, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This journal does not support participant replies.", false);
    Task<InboxMessage> AddParticipantMessageAsync(InboxMessage message, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This journal does not support participant messages.", false);
    Task<InboxMessage> AcknowledgeParticipantMessageAsync(Guid project, Guid id, Guid recipient, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This journal does not support participant receipts.", false);
}

// The public production use cases: no client, operating system or transport decisions.
public sealed partial class RelayApplication(ProjectPolicy policy, WorkService work, IRelaySessions sessions, IRelayJournal journal, IHostInspector? hosts = null, IOperationRecovery? recovery = null, ITransferMaintenance? transfers = null, IProjectStateStore? projectStates = null)
{
    public ProjectAdmission Admission { get; } = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> sessionGates = new();
    private async Task<IDisposable> Gate(Guid id, CancellationToken token, bool wait = false)
    {
        var gate = sessionGates.GetOrAdd(id, _ => new(1, 1));
        if (wait) await gate.WaitAsync(token);
        else if (!await gate.WaitAsync(0, token)) throw new RelayException("busy", "This session has a lifecycle/submission change in progress.", false);
        return new SessionLease(gate);
    }
    private sealed class SessionLease(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }
    public ProjectConfiguration Discover(CallerIdentity caller)
    {
        using var policySnapshot = policy.Pin();
        var value = policy.Configuration();
        var projects = value.Projects.Where(project => caller.ProjectIds.Contains(project.Id) &&
            value.Memberships.Any(member => member.ProjectId == project.Id && member.EndpointId == caller.EndpointId)).ToArray();
        var memberships = value.Memberships.Where(member => projects.Any(project => project.Id == member.ProjectId)).ToArray();
        var workspaceIds = memberships.Where(member => member.EndpointId == caller.EndpointId).SelectMany(member => member.Workspaces).Select(access => access.WorkspaceId).ToHashSet();
        return value with { Projects = projects, Memberships = memberships.Where(member => member.EndpointId == caller.EndpointId).ToArray(),
            Endpoints = value.Endpoints.Where(endpoint => memberships.Any(member => member.EndpointId == endpoint.Id)).Select(endpoint => endpoint with { BindingId = "protected" }).ToArray(),
            Workspaces = value.Workspaces.Where(workspace => workspaceIds.Contains(workspace.Id)).ToArray() };
    }

    public async Task<HostReport> InspectHostAsync(CallerIdentity caller, Guid projectId, Guid endpointId, CancellationToken token)
    {
        using var projectLease = Admission.Enter(projectId);
        using var policySnapshot = policy.Pin();
        policy.Demand(caller, projectId, RelayCapabilities.InspectHost);
        var configuration = policy.Configuration();
        if (!configuration.Memberships.Any(member => member.ProjectId == projectId && member.EndpointId == endpointId))
            throw new RelayException("capability_denied", "This host endpoint does not belong to the authorized project.");
        var endpoint = configuration.Endpoints.Single(item => item.Id == endpointId);
        if (configuration.Projects.Single(item => item.Id == projectId).SelfManaged && endpoint.ManagedProjectId != projectId)
            throw new RelayException("capability_denied", "Host inspection requires an environment allocated to this project.", false);
        return await (hosts ?? throw new RelayException("adapter_unavailable", "No host-inspection adapter is installed.")).InspectAsync(endpoint, token);
    }

    /// <summary>Open an authorized conversation using the shared session identity.</summary>
    /// <seealso cref="ControlSessionAsync"/>
    public async Task<SessionSnapshot> OpenSessionAsync(CallerIdentity caller, Guid projectId, Guid endpointId, Guid workspaceId,
        Guid sessionId, string name, CancellationToken token, Guid[]? additionalWorkspaces = null)
    {
        using var projectLease = Admission.Enter(projectId);
        using var lease = await Gate(sessionId, token);
        using var policySnapshot = policy.Pin();
        policy.Demand(caller, projectId, RelayCapabilities.ManageSession);
        var scope = policy.Message(caller, projectId, endpointId, workspaceId);
        var workspace = policy.Workspace(caller, projectId, workspaceId, false, endpointId);
        var value = policy.Configuration();
        var endpoint = value.Endpoints.Single(item => item.Id == endpointId);
        var localWork = value.Memberships.Single(item => item.ProjectId == projectId && item.EndpointId == endpointId).Capabilities.Contains(RelayCapabilities.LocalWork);
        if (localWork)
        {
            policy.LocalWork(caller, projectId, workspaceId, endpointId);
        }
        if (sessionId == Guid.Empty)
            throw new RelayException("invalid_session", "A stable session identifier and readable name are required.");
        await work.DemandSessionResolvedAsync(sessionId, token, scope);
        var additional = additionalWorkspaces is null ? null : policy.SessionWorkspaces(caller, scope, additionalWorkspaces);
        return await WithAdmissionAsync(caller,
            await sessions.OpenAsync(new(sessionId, SessionNames.Normalize(name), scope, endpoint, workspace, localWork, additional), token), token);
    }

    public async Task<SessionSnapshot> SessionAsync(CallerIdentity caller, Guid id, CancellationToken token)
    {
        var retained = await sessions.GetAsync(id, token);
        using var projectLease = Admission.EnterWork(retained.Scope.ProjectId);
        using var policySnapshot = policy.Pin();
        var session = await sessions.GetAsync(id, token);
        if (!policy.CanManageProjectSessions(caller, session.Scope.ProjectId) && !policy.CanReadMandatedSession(caller, session))
            DemandRequestRead(caller, session.Scope.ProjectId);
        return policy.Configuration().Projects.Single(project => project.Id == session.Scope.ProjectId).Enabled
            ? await InspectAdmissionAsync(caller, session, token) : await WithAdmissionAsync(caller, session, token);
    }

    public async Task<ReadPage<SessionSnapshot>> SessionsAsync(CallerIdentity caller, ReadQuery query, CancellationToken token)
    {
        using var policySnapshot = policy.Pin();
        if (policy.CanManageProjectSessions(caller, query.ProjectId))
            return await sessions.AllAsync(query, token);
        try { DemandRequestRead(caller, query.ProjectId); }
        catch (RelayException error) when (error.Code == "capability_denied" && query.SessionId is not null)
        {
            // A read mandate can authorize the exact retained session without granting project history.
            var session = await sessions.GetAsync(query.SessionId.Value, token);
            if (session.Scope.ProjectId != query.ProjectId || !policy.CanReadMandatedSession(caller, session)) throw;
        }
        return await sessions.ListAsync(query, caller.EndpointId, token);
    }

    /// <summary>Control the same owned conversation opened by OpenSessionAsync; never substitute identity.</summary>
    /// <seealso cref="OpenSessionAsync"/>
    public async Task<SessionSnapshot> ControlSessionAsync(CallerIdentity caller, Guid id, string action, CancellationToken token, Guid? approvalRequestId = null)
    {
        using var projectLease = Admission.Enter((await sessions.GetAsync(id, token)).Scope.ProjectId);
        using var policySnapshot = policy.Pin();
        using var lease = await Gate(id, token);
        var observed = await sessions.GetAsync(id, token);
        var managesTarget = action is ("close" or "interrupt" or "reopen" or "start") &&
            policy.CanManageProjectSessions(caller, observed.Scope.ProjectId);
        var appliesWorkspaces = observed.WorkspaceConfiguration?.Pending == true && action is ("close" or "reopen") && approvalRequestId is null;
        if (appliesWorkspaces) policy.DemandSessionWorkspaceManagement(caller, observed);
        var session = managesTarget || appliesWorkspaces ? observed : await OwnedAsync(caller, id, RelayCapabilities.ManageSession, token);
        if (action is ("start" or "reopen") && !policy.Configuration().Projects.Single(project => project.Id == session.Scope.ProjectId).Enabled)
            throw new RelayException("project_archived", "Reactivate the project before opening a native session.", false);
        if (appliesWorkspaces && work.IsSessionActive(id))
            throw new RelayException("busy", "Wait for the active work before closing or reopening to apply the workspace configuration.", false);
        if (policy.Configuration().Projects.Single(project => project.Id == session.Scope.ProjectId).ArchiveRequested && action is not ("close" or "interrupt"))
            throw new RelayException("project_draining", "New session changes are suspended during archival; closing or interrupting existing work remains available.");
        if (action is not ("start" or "reopen" or "close" or "interrupt") && !action.StartsWith("rename:", StringComparison.Ordinal))
            throw new RelayException("invalid_operation", "Unknown session action.");
        if (approvalRequestId is not null && action != "close")
            throw new RelayException("invalid_request", "An approval request can only guard a session close.", false);
        if (action == "reopen" && !work.IsSessionActive(id))
        {
            var approvals = await work.RetainedApprovalsAsync(id, token);
            if (approvals is [{ SessionClosedAt: not null, CancellationConfirmedAt: null } closed] &&
                session.State == "closed" && WorkExecution.ApprovalStopPending(closed))
            {
                await sessions.VerifyClosedApprovalAsync(closed.Request, token);
                if (!await work.RecordApprovalClosureReleaseAsync(closed.Request.Id, token))
                    throw new RelayException("session_closure_changed", "The retained closure changed. Inspect the original session and request before retrying.", false);
                return await WithAdmissionAsync(caller, await sessions.ReopenPinnedAsync(id, token), token);
            }
            if (approvals is [{ State: "approval_expired", SessionClosedAt: null } expired] &&
                await sessions.VerifyDormantApprovalAsync(expired.Request, token))
            {
                await work.RecordDormantApprovalAsync(expired.Request.Id, token);
                await work.DemandSessionResolvedAsync(id, token);
                return await WithAdmissionAsync(caller, await sessions.ReopenPinnedAsync(id, token), token);
            }
        }
        if (action is "start" or "reopen") await work.DemandSessionResolvedAsync(id, token);
        if (action.StartsWith("rename:", StringComparison.Ordinal)) action = "rename:" + SessionNames.Normalize(action[7..]);
        if (action == "close" && work.IsSessionActive(id))
        {
            if (approvalRequestId is { } guarded)
            {
                var target = await work.ReadAsync(guarded, token);
                if (!BelongsToSession(target.Request, session) || !await work.IsOperationActiveAsync(guarded, token))
                    throw new RelayException("approval_stop_mismatch", "A different operation is active. The targeted close did not interrupt it.", false);
                await work.RequestCancellationAsync(guarded, token);
                await work.InterruptOperationAsync(guarded, token);
            }
            else await work.InterruptSessionAsync(id, token);
            throw new RelayException("busy", "Cancellation requested. Retry closing after the running operation settles.", false);
        }
        if (action == "close")
        {
            var approvals = await work.RetainedApprovalsAsync(id, token);
            if (approvals.Count > 1) throw new RelayException("cancellation_unconfirmed", "More than one retained approval belongs to this session. The native owner cannot be selected safely.", false);
            var approval = approvals.SingleOrDefault();
            if (approvalRequestId is { } expected && approval?.Request.Id != expected)
            {
                var original = await work.ReadAsync(expected, token);
                if (original.Request.SessionId == id && original.Request.Scope is { } originalScope &&
                    ProjectPolicy.IsSameSessionContext(originalScope, session.Scope) &&
                    (managesTarget || originalScope.SenderId == caller.EndpointId || session.Scope.SenderId == caller.EndpointId) &&
                    original.CancellationConfirmedAt is not null)
                    return await sessions.InspectAsync(id, token);
                throw new RelayException("approval_stop_mismatch", "This request no longer owns a pending stop in the selected session. Inspect its retained result.", false);
            }
            if (approval is not null)
            {
                if (approval.SessionClosedAt is not null && approvalRequestId is null)
                    return await sessions.InspectAsync(id, token);
                if (approval.CancellationRequestedAt is null && approval.State == "awaiting_approval" && !WorkExecution.ApprovalStopPending(approval))
                    await work.RequestCancellationAsync(approval.Request.Id, token);
                if (!await work.BeginApprovalStopAsync(approval.Request.Id, token))
                    throw new RelayException("approval_already_resolved", "The approval reached a result before the stop began. Read its result.", false);
                bool stopped;
                try { stopped = await sessions.CloseApprovalSessionAsync(approval.Request, token); }
                catch (RelayException error) when (error.Code == "approval_already_resolved")
                {
                    await work.ClearApprovalStopAsync(approval.Request.Id, CancellationToken.None);
                    throw;
                }
                await work.RecordApprovalSessionClosureAsync(approval.Request.Id, stopped, CancellationToken.None);
                return await sessions.InspectAsync(id, token);
            }
        }
        var result = await sessions.ControlAsync(session.Id, action, token);
        if (action == "interrupt") await work.InterruptSessionAsync(id, token);
        return await WithAdmissionAsync(caller, result, token);
    }

    public async Task<WorkRecord> MessageAsync(CallerIdentity caller, Guid sessionId, Guid requestId, string text, Guid? taskId, CancellationToken token,
        Guid? previousRequestId = null, bool singleDispatch = false)
    {
        using var projectLease = Admission.EnterWork((await sessions.GetAsync(sessionId, token)).Scope.ProjectId);
        using var policySnapshot = policy.Pin();
        using var lease = await Gate(sessionId, token, wait: true);
        var session = await OwnedAsync(caller, sessionId, RelayCapabilities.SendMessage, token);
        if (session.WorkspaceConfiguration?.Pending == true)
            throw new RelayException("session_workspaces_pending", "Workspace changes are pending. Read the session's current configuration before sending new work.", false);
        var scope = policy.Message(caller, session.Scope.ProjectId, session.Scope.RecipientId, session.Scope.WorkspaceId);
        return await work.SubmitAsync(new(requestId, scope.RecipientId.ToString("D"), "message", text, SessionId: sessionId,
            Scope: scope, TaskId: taskId ?? requestId, AttemptId: requestId, SessionOwnerId: DelegatingOwner(session, caller),
            PreviousRequestId: previousRequestId, SingleDispatch: singleDispatch), token,
            new("Message · " + session.Name, Workspace(scope).Location));
    }

    public async Task<WorkRecord> CommandAsync(CallerIdentity caller, Guid projectId, Guid endpointId, Guid workspaceId,
        string commandId, Guid requestId, CancellationToken token, Guid? previousRequestId = null, Guid? taskId = null)
    {
        using var projectLease = Admission.EnterWork(projectId);
        using var policySnapshot = policy.Pin();
        var member = policy.Demand(caller, projectId, RelayCapabilities.RunCommand);
        if (!(member.CommandIds ?? []).Contains(commandId, StringComparer.Ordinal)) throw new RelayException("command_denied", "The project does not authorize this command identifier.");
        var workspace = policy.Workspace(caller, projectId, workspaceId, false, endpointId);
        var scope = new OperationScope(projectId, caller.EndpointId, endpointId, workspaceId);
        return await work.SubmitAsync(new(requestId, endpointId.ToString("D"), "command", CommandId: commandId, Scope: scope,
            TaskId: taskId ?? requestId, AttemptId: requestId, PreviousRequestId: previousRequestId),
            token, new("Command · " + commandId, workspace.Location));
    }

    public async Task<WorkRecord> TransferAsync(CallerIdentity caller, Guid sessionId, ArtifactTransfer transfer, Guid requestId, CancellationToken token,
        Guid? previousRequestId = null, Guid? taskId = null)
    {
        using var projectLease = Admission.EnterWork((await sessions.GetAsync(sessionId, token)).Scope.ProjectId);
        using var policySnapshot = policy.Pin();
        using var lease = await Gate(sessionId, token, wait: true);
        var session = await OwnedAsync(caller, sessionId, RelayCapabilities.ReadHistory, token);
        policy.Transfer(caller, session.Scope.ProjectId, transfer);
        if (transfer.Source.EndpointId != session.Scope.RecipientId && transfer.Destination.EndpointId != session.Scope.RecipientId)
            throw new RelayException("capability_denied", "The selected session is not a participant in this transfer.");
        var scope = session.Scope with { SenderId = caller.EndpointId };
        return await work.SubmitAsync(new(requestId, scope.RecipientId.ToString("D"), "transfer", SessionId: sessionId,
            Scope: scope, TaskId: taskId ?? requestId, AttemptId: requestId, Artifact: transfer, SessionOwnerId: DelegatingOwner(session, caller),
            PreviousRequestId: previousRequestId), token,
            new("Transfer · " + transfer.Source.RelativePath, policy.Configuration().Workspaces.Single(item => item.Id == transfer.Destination.WorkspaceId).Location));
    }

    public async Task<WorkRecord> ResultAsync(CallerIdentity caller, Guid requestId, CancellationToken token)
    {
        WorkRecord retained;
        try { retained = await work.ReadAsync(requestId, token); }
        catch (RelayException error) when (error.Code == "not_found")
        {
            throw new RelayException("not_found", "No retained operation has this identifier. This lookup did not submit work.", false);
        }
        using var projectLease = Admission.EnterWork(retained.Request.Scope?.ProjectId ?? Guid.Empty);
        return await ResultCore(caller, requestId, token);
    }

    private async Task<WorkRecord> ResultCore(CallerIdentity caller, Guid requestId, CancellationToken token)
    {
        using var policySnapshot = policy.Pin();
        var result = await work.ReadAsync(requestId, token);
        if (result.Request.Scope is not { } scope) throw new RelayException("legacy_unassigned", "This legacy operation has no authorized project assignment.");
        DemandRequestRead(caller, scope.ProjectId);
        if (recovery is null || !policy.Configuration().Projects.Single(project => project.Id == scope.ProjectId).Enabled) return result;
        if (WorkExecution.NeedsApprovalObservation(result) && result.Request.SessionId is { } id)
        {
            try
            {
                using var sessionLease = await Gate(id, token);
                result = await work.ReadAsync(requestId, token);
                return work.IsSessionActive(id) ? result : await ReconcileRetainedResultAsync(result, token);
            }
            catch (RelayException error) when (error.Code == "busy") { return result with { ReadRecoveryError = error.Code }; }
        }
        return result.State == "unknown" || result.HasMissingDeliveryReceipt
            ? await ReconcileRetainedResultAsync(result, token) : result;
    }

    private async Task<WorkRecord> ReconcileRetainedResultAsync(WorkRecord result, CancellationToken token)
    {
        try { return await recovery!.ReconcileAsync(result, token); }
        catch (RelayException error) { return result with { ReadRecoveryError = error.Code }; }
        catch (TimeoutException) { return result with { ReadRecoveryError = "timeout" }; }
        catch (IOException) { return result with { ReadRecoveryError = "storage_unavailable" }; }
    }

    public async Task<WorkRecord> CancelAsync(CallerIdentity caller, Guid requestId, CancellationToken token, string? text = null)
    {
        var retained = await work.ReadAsync(requestId, token);
        using var projectLease = Admission.EnterWork(retained.Request.Scope?.ProjectId ?? Guid.Empty);
        using var policySnapshot = policy.Pin();
        var record = await work.ReadAsync(requestId, token);
        var scope = record.Request.Scope ?? throw new RelayException("legacy_unassigned", "The request has no retained project.", false);
        DemandRequestRead(caller, scope.ProjectId);
        var managesProject = policy.CanManageRequests(caller, scope.ProjectId);
        if (text is not null && (record.Request.Kind != "message" || record.Request.SessionId is null || string.IsNullOrWhiteSpace(text)
            || text.Length > 8000 || text.Any(value => char.IsControl(value) && value is not ('\r' or '\n' or '\t'))))
            throw new RelayException("invalid_request", "A follow-up requires a session message and 1–8000 characters of text.", false);
        if (record.Request.SessionId is not { } id)
        {
            if (!managesProject && scope.SenderId != caller.EndpointId)
                throw new RelayException("capability_denied", "Only the sender or project request administrator can cancel this operation.", false);
            await work.RequestCancellationAsync(requestId, token);
            await work.InterruptOperationAsync(requestId, token);
            return await work.ReadAsync(requestId, token);
        }
        using var lease = await Gate(id, token);
        if (managesProject)
        {
            if (!BelongsToSession(record.Request, await sessions.GetAsync(id, token)))
                throw new RelayException("capability_denied", "The retained request and session contexts differ.", false);
        }
        else await OwnedAsync(caller, id, RelayCapabilities.ManageSession, token);
        if (text is not null)
        {
            var destination = await OwnedAsync(caller, id, RelayCapabilities.SendMessage, token);
            policy.Message(caller, destination.Scope.ProjectId, destination.Scope.RecipientId, destination.Scope.WorkspaceId);
        }
        var priorFollowUp = record.FollowUp;
        record = await work.RequestCancellationAsync(requestId, token, caller.EndpointId, text);
        if (text is not null && priorFollowUp is not null) return record;
        if (record.State is not ("awaiting_approval" or "failed") &&
            (record.ReplyDispatch is not null || await work.IsOperationActiveAsync(requestId, token)))
        {
            try { if (record.Request.Kind == "message" && record.ReplyDispatch is not null) await sessions.ControlAsync(id, "interrupt", token); }
            finally { await work.InterruptOperationAsync(requestId, CancellationToken.None); }
        }
        return await work.ReadAsync(requestId, token);
    }

    public async Task<SessionActivityObservation?> RequestActivityAsync(CallerIdentity caller, WorkRecord record, CancellationToken token)
    {
        if (record.Request.SessionId is not { } id || (record.CancellationRequestedAt is null && record.FollowUp is null)) return null;
        if (record.Request.Scope is not { } scope) return null;
        DemandRequestRead(caller, scope.ProjectId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var session = await sessions.GetAsync(id, deadline.Token);
            if (!BelongsToSession(record.Request, session)) return null;
            var observed = (await sessions.InspectAsync(id, deadline.Token)).Activity;
            if (observed is not null) return observed with { RequestId = record.Request.Id };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception error) when (error is RelayException or IOException or TimeoutException) { }
        return new(id, "unknown", DateTimeOffset.UtcNow, record.Request.Id);
    }

    public async Task<TransferPartial> TransferPartialAsync(CallerIdentity caller, Guid requestId, bool remove, CancellationToken token)
    {
        var retained = await work.ReadAsync(requestId, token);
        using var projectLease = Admission.Enter(retained.Request.Scope?.ProjectId ?? Guid.Empty);
        using var policySnapshot = policy.Pin();
        var record = await ResultCore(caller, requestId, token);
        if (record.Request.Kind != "transfer" || record.Request.SessionId is not { } id || record.Request.Artifact is not { } artifact)
            throw new RelayException("invalid_operation", "Select a scoped file-transfer operation.");
        using var lease = await Gate(id, token);
        await OwnedAsync(caller, id, RelayCapabilities.ManageSession, token);
        policy.Transfer(caller, record.Request.Scope!.ProjectId, artifact);
        if (work.IsSessionActive(id)) throw new RelayException("busy", "Wait for the session operation before inspecting or cleaning its partial file.");
        return await (transfers ?? throw new RelayException("adapter_unavailable", "No transfer-maintenance adapter is installed.")).PartialAsync(record.Request, remove, token);
    }

    public async Task<ReadPage<WorkRecord>> ResultsAsync(CallerIdentity caller, ReadQuery query, CancellationToken token,
        Guid connectionId = default)
    {
        using var policySnapshot = policy.Pin();
        DemandRequestRead(caller, query.ProjectId);
        if (!query.Consistent && query.SnapshotToken is null && !query.ReleaseSnapshot)
            return await journal.OperationsAsync(query, token);
        if (connectionId == Guid.Empty)
            throw new RelayException("capability_denied", "Consistent pagination requires a bound MCP connection.", false);
        var config = policy.Configuration();
        var member = config.Memberships.Single(item => item.ProjectId == query.ProjectId && item.EndpointId == caller.EndpointId);
        var project = config.Projects.Single(item => item.Id == query.ProjectId);
        var policyRevision = System.Text.Json.JsonSerializer.Serialize(new
        {
            project.Enabled, project.ArchiveRequested, member.ResultsAccessGeneration,
            History = member.ResultsGrants().History, ManageRequests = member.ResultsGrants().ManageRequests
        });
        return await journal.SnapshotOperationsAsync(query, new(connectionId, caller.EndpointId, policyRevision), token);
    }
    public Task<ReadPage<WorkEvent>> EventsAsync(CallerIdentity caller, ReadQuery query, CancellationToken token)
    { using var policySnapshot = policy.Pin(); DemandRequestRead(caller, query.ProjectId); return journal.EventsAsync(query, token); }

    public async Task<ReadPage<InboxMessage>> InboxAsync(CallerIdentity caller, ReadQuery query, CancellationToken token)
    {
        using var projectLease = Admission.EnterWork(query.ProjectId);
        using var policySnapshot = policy.Pin();
        policy.Demand(caller, query.ProjectId, RelayCapabilities.ReceiveMessage);
        if (query.SessionId is { } id)
        {
            var session = await OwnedAsync(caller, id, RelayCapabilities.ReceiveMessage, token);
            if (session.Scope.ProjectId != query.ProjectId) throw new RelayException("capability_denied", "Session project mismatch.");
        }
        var warnings = policy.Configuration().Projects.Single(project => project.Id == query.ProjectId).Enabled
            ? await sessions.RefreshMessagesAsync(query.ProjectId, caller.EndpointId, query.SessionId, token) : [];
        return (await journal.MessagesAsync(query, caller.EndpointId, token)) with { Warnings = warnings };
    }

    private RelayWorkspace Workspace(OperationScope scope) => policy.Configuration().Workspaces.Single(item => item.Id == scope.WorkspaceId);
    private static Guid? DelegatingOwner(SessionSnapshot session, CallerIdentity caller) =>
        session.Scope.SenderId == caller.EndpointId ? null : session.Scope.SenderId;
    private static bool BelongsToSession(WorkRequest request, SessionSnapshot session) =>
        request.SessionId == session.Id && request.Scope is { } scope && ProjectPolicy.IsSameSessionContext(scope, session.Scope) &&
        (request.SessionOwnerId ?? scope.SenderId) == session.Scope.SenderId;
    private async Task<SessionSnapshot> OwnedAsync(CallerIdentity caller, Guid id, string capability, CancellationToken token)
    {
        var session = await sessions.GetAsync(id, token);
        policy.DemandSession(caller, session, capability);
        return session;
    }
}
