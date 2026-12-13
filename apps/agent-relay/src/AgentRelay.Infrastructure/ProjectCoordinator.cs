using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record ProjectAction(string Name, Guid? ProjectId = null, Guid? EndpointId = null, Guid? WorkspaceId = null,
    Guid? SessionId = null, Guid? RequestId = null, string? Text = null, string? DisplayName = null, string? CommandId = null,
    string? Control = null, ReadQuery? Query = null, ArtifactTransfer? Transfer = null, Guid? TaskId = null, Guid? ActorId = null,
    string? State = null, string? ExpectedState = null, string? ApprovalRevision = null, ProjectAccessChange? Access = null,
    ProjectReactions? Reactions = null, Guid? AfterRequestId = null, RequestChange? RequestChange = null,
    Guid[]? AdditionalWorkspaces = null, SessionWorkspaceChange? WorkspaceChange = null, int? DeliveryWaitSeconds = null,
    TerminalInput? TerminalInput = null, Guid? CorrelationId = null, Guid? InReplyTo = null, Guid? ConnectionId = null,
    ProjectParticipantChange? ParticipantChange = null, ProjectWorkspaceChange? WorkspaceDefinition = null,
    ProjectGitHubChange? GitHubChange = null, long? GitHubApprovalComment = null, string? EnvironmentParent = null,
    string? SealedGitHubCredential = null);
public sealed record ProjectReply(ProjectConfiguration? Configuration = null, SessionSnapshot? Session = null, WorkRecord? Operation = null,
    ReadPage<SessionSnapshot>? Sessions = null, ReadPage<WorkRecord>? Operations = null, ReadPage<InboxMessage>? Messages = null, HostReport? Host = null, ReadPage<WorkEvent>? Events = null, TransferPartial? Partial = null, RelayProject? Project = null,
    CancellationProgress? Cancellation = null, SessionTerminal? Terminal = null, TerminalSignalReceipt? TerminalSignal = null,
    ProjectAccessEntry? ProjectAccess = null, ApprovalProgress? Approval = null, ProjectReactions? Reactions = null,
    ReactionTarget[]? ReactionTargets = null, ReactionRun[]? ReactionRuns = null, SessionActivityObservation? SessionActivity = null,
    DeliveryProgress? Delivery = null, InboxMessage? Message = null, ParticipantMessageStatus? ParticipantMessage = null,
    ProjectLinkView? ProjectLink = null, ProjectSetupView? ProjectSetup = null, ProjectEnvironmentView[]? ProjectEnvironments = null,
    ProjectParticipantView? Participant = null, ProjectWorkspaceView? Workspace = null, ProjectGitHubView? GitHub = null,
    RequestableProjectEnvironment[]? RequestableEnvironments = null, ProjectEnvironmentRequestView[]? EnvironmentRequests = null,
    ProjectEnvironmentRequestView? EnvironmentRequest = null, ProjectGitHubCredentialOffer? GitHubCredentialOffer = null)
{
    internal static ProjectReply WithCancellation(WorkRecord operation) => new(Operation: operation,
        Cancellation: CancellationProgress.From(operation), Approval: ApprovalProgress.From(operation), Delivery: DeliveryProgress.From(operation));
}

public sealed record ReactionTarget(Guid ActorId, string Actor, Guid EndpointId, string Destination, string Environment,
    string Endpoint, Guid WorkspaceId, string Workspace, string CommandId, string Command);

/// <summary>Participant-facing projection of cancellation for this one request.</summary>
public sealed record CancellationProgress(Guid SessionId, string State, string? NextAction, bool SessionRequiresResolution)
{
    internal static CancellationProgress? From(WorkRecord operation)
    {
        if (operation.Request.SessionId is not { } sessionId || operation is
            { CancellationRequestedAt: null, ApprovalExpiredAt: null, ApprovalStopRequestedAt: null, CancellationConfirmedAt: null }) return null;
        if (operation.CancellationConfirmedAt is not null) return new(sessionId, "stop_confirmed", null, false);
        if (operation.ApprovalResumeVerifiedAt is not null) return new(sessionId, "turn_finished", null, false);
        if (WorkExecution.ApprovalStopPending(operation))
            return operation.SessionClosedAt is null ? new(sessionId, "stop_unconfirmed", "close_session", true) :
                new(sessionId, "stop_unconfirmed", null, false);
        return operation.State switch
        {
            "awaiting_approval" => new(sessionId, "close_required", "close_session", true),
            "approval_expired" => new(sessionId, "approval_expired", "close_session", true),
            "unknown" when WorkExecution.NeedsApprovalObservation(operation) => new(sessionId, "turn_unconfirmed", "get_result", true),
            "completed" or "failed" => new(sessionId, "finished", null, false),
            "unknown" => new(sessionId, "stop_unconfirmed", null, false),
            _ => new(sessionId, "requested", "get_result", false)
        };
    }
}

public sealed class ProjectCoordinator : IAsyncDisposable
{
    /// <summary>Local administrator recovery for a project already draining work; the database is opened read-only.</summary>
    public static async Task<RelayProject> RecheckDormantArchiveAsync(string data, Guid projectId, CancellationToken token)
    {
        new AgentRelay.Protocol.McpDeploymentAdmission(data).DemandOpen();
        var settings = new ProjectSettingsStore(data);
        RelayProject Selected() => settings.Load().Projects.SingleOrDefault(project => project.Id == projectId)
            ?? throw new RelayException("not_found", "Unknown project.");
        var project = Selected();
        if (!project.Enabled) return project;
        if (!project.ArchiveRequested)
            throw new RelayException("archive_unverified", "The project must already be draining under the running relay.", false);
        var database = new RelayDatabase(data, readOnly: true);
        var store = new SqliteWorkStore(database);
        var technical = new SettingsStore(data);
        var bridge = new WslBridge();
        var agents = new AgentControl(technical, bridge);
        var sessions = new SessionService(database, technical, agents, bridge);
        var context = new ScopedSessionContext(settings, sessions);
        var journal = new ProjectJournal(database);
        var inbox = new ScopedInbox(sessions, bridge, store, journal, new(database, "cursors"), context);
        var adapter = new ScopedSessions(sessions, agents, settings, journal, inbox, context, _ => false, detachedArchiveCheck: true);
        await using var work = new WorkService(store, new ArchiveReadOnlyExecutor(), () => []);
        var application = new RelayApplication(new(settings), work, adapter, journal, projectStates: settings);
        await application.ReconcileProjectArchiveAsync(projectId, token);
        return Selected();
    }

    private sealed class ArchiveReadOnlyExecutor : IWorkExecutor
    {
        public Task<WorkResult> ExecuteAsync(WorkRequest request, CancellationToken token) =>
            throw new RelayException("capability_denied", "The detached archive check cannot execute work.", false);
    }
    public ProjectSettingsStore Settings { get; }
    public WorkService Work { get; }
    public RelayApplication Application { get; }
    private readonly SqliteWorkStore store;
    private readonly IRelaySessions adapter;
    private readonly ProjectJournal observation;

    private readonly CancellationTokenSource archiveStop = new();
    private readonly Task archiveLoop;
    private readonly Task replyLoop;
    private readonly Task reactionLoop;
    private readonly Task followUpLoop;
    private readonly Task workspaceLoop;
    private readonly ProjectReactionService reactions;
    private readonly SettingsStore technical;
    private readonly ProjectOnboarding onboarding;
    private readonly ProjectResources resources;
    private readonly ProjectEnvironmentRequests environmentRequests;
    private readonly Task githubLoop;
    private readonly HttpClient? githubHttp;
    private readonly ProjectGitHubIntegration github;

    public ProjectCoordinator(string dataDirectory, Action<Exception>? reportError = null)
        : this(dataDirectory, reportError, new PromotionAdmission(dataDirectory)) { }

    internal ProjectCoordinator(string dataDirectory, Action<Exception>? reportError, PromotionAdmission promotion,
        HttpClient? githubHttp = null, Func<string, HttpClient>? createProjectGitHubClient = null)
    {
        Settings = new(dataDirectory); var database = new RelayDatabase(dataDirectory); store = new(database);
        observation = new(database);
        technical = new SettingsStore(dataDirectory);
        onboarding = new(dataDirectory);
        environmentRequests = new(dataDirectory, technical, TimeProvider.System);
        resources = new(dataDirectory, technical, environmentRequests);
        this.githubHttp = githubHttp;
        github = new(dataDirectory, Settings, githubHttp, TimeProvider.System, createProjectGitHubClient);
        githubLoop = RunBackgroundSweepAsync(promotion, github.SweepAsync, reportError);
        WorkService? activity = null;
        var native = NativeAdapterComposition.Create(dataDirectory, technical, Settings, store, id => activity?.IsSessionActive(id) ?? false);
        adapter = native.Sessions;
        var executor = native.Executor;
        Work = new(store, executor, () => Settings.Load().Endpoints.Select(endpoint => new WorkCapability(endpoint.Id.ToString("D"), true, true, true)).ToArray(), technical.Load().MaximumConcurrency);
        activity = Work;
        var journal = new ProjectJournal(database);
        Application = new(new(Settings), Work, adapter, journal, new EndpointDiagnostics(technical), executor, executor, Settings);
        reactions = new(new SqliteProjectReactions(database), new(Settings), Work, native.ReactionRelease,
            (endpoint, rule) => ScopedCommands.ValidateTarget(technical.Load(), endpoint, rule), id => Application.Admission.EnterWork(id, "dispatch_project_reaction"), executor);
        reactionLoop = RunBackgroundSweepAsync(promotion, token => reactions.SweepAsync(DateTimeOffset.UtcNow, token), reportError);
        var replies = new ReplyMonitor(store, (IReplyObservation)executor, reportError);
        var followUps = new CancellationFollowUpMonitor(store, Application, reportError);
        followUpLoop = RunBackgroundSweepAsync(promotion, followUps.SweepAsync, reportError);
        workspaceLoop = RunBackgroundSweepAsync(promotion,
            token => native.WorkspaceMaintenance!.SweepAsync(Application, reportError, token), reportError);
        replyLoop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(archiveStop.Token))
                {
                    journal.PruneResultSnapshots();
                    using var admission = promotion.TryEnter();
                    if (admission is null) continue;
                    try { await replies.SweepAsync(archiveStop.Token); }
                    catch (Exception error) when (!archiveStop.IsCancellationRequested) { reportError?.Invoke(error); }
                }
            }
            catch (OperationCanceledException) when (archiveStop.IsCancellationRequested) { }
        });
        archiveLoop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            var nextApprovalSweep = DateTimeOffset.MinValue;
            try
            {
                while (await timer.WaitForNextTickAsync(archiveStop.Token))
                {
                    try
                    {
                        using var admission = promotion.TryEnter();
                        if (admission is null) continue;
                        var now = DateTimeOffset.UtcNow;
                        await Work.ResumeDueRetriesAsync(now, archiveStop.Token);
                        if (now >= nextApprovalSweep)
                        {
                            nextApprovalSweep = now.AddSeconds(30);
                            await store.ExpireDueApprovalsAsync(now, archiveStop.Token);
                        }
                        await Application.ReconcileArchivesAsync(archiveStop.Token);
                    }
                    catch (Exception error) when (!archiveStop.IsCancellationRequested) { reportError?.Invoke(error); }
                }
            }
            catch (OperationCanceledException) when (archiveStop.IsCancellationRequested) { }
        });
    }

    private async Task RunBackgroundSweepAsync(PromotionAdmission promotion, Func<CancellationToken, Task> sweep, Action<Exception>? reportError)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(archiveStop.Token))
            {
                using var admission = promotion.TryEnter();
                if (admission is null) continue;
                try { await sweep(archiveStop.Token); }
                catch (Exception error) when (!archiveStop.IsCancellationRequested) { reportError?.Invoke(error); }
            }
        }
        catch (OperationCanceledException) when (archiveStop.IsCancellationRequested) { }
    }

    public async Task<ProjectReply> DispatchAsync(AuthenticatedConnection connection, ProjectAction action, CancellationToken token)
    {
        var correlation = action.CorrelationId ?? Guid.NewGuid();
        using var operation = Application.Admission.Identify(action.Name, correlation);
        try
        {
            var reply = await DispatchCoreAsync(connection, action, token);
            if (reply.Messages?.Warnings is { Count: > 0 } warnings && !await RecordIncidentAsync(connection, action,
                Guid.NewGuid(), "alert", "inbox_import_warning", new(action.Name, correlation, "inbox_import", "unconfirmed",
                    "inspect_session_and_read_inbox", Fact: $"{warnings.Count} native import warnings were returned.")))
                return reply with { Messages = reply.Messages with { Warnings = [.. warnings, "incident_storage_unavailable"] } };
            return reply;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var failure = McpErrors.Describe(error);
            var id = Guid.NewGuid();
            var source = failure.AdmissionConflict is null ? "project_operation" : "relay_admission";
            var fact = failure.Code switch
            {
                "busy" when failure.AdmissionConflict is not null => "A concurrent operation holds an admission lease.",
                "capability_denied" => "The participant lacks access to perform the requested operation on the selected object.",
                "storage_unavailable" or "internal_error" => failure.Message,
                _ => null
            };
            var retained = await RecordIncidentAsync(connection, action, id,
                failure.Execution == "not_started" ? "refused" : "error", failure.Code,
                new(action.Name, correlation, source, failure.Execution, failure.Recovery, failure.AdmissionConflict, fact,
                    failure.Blockers?.Select(item => item.Code).Distinct().ToArray()));
            var relay = error as RelayException ?? new RelayException(failure.Code, failure.Message);
            relay.IncidentId = id;
            relay.IncidentRecorded = retained;
            if (error is RelayException) throw;
            throw relay;
        }
    }

    private async Task<bool> RecordIncidentAsync(AuthenticatedConnection connection, ProjectAction action, Guid id,
        string state, string code, ProjectIncident incident)
    {
        try
        {
            var caller = connection.Caller;
            var request = action.RequestId is { } requestId ? await store.FindAsync(requestId, CancellationToken.None) : null;
            var session = action.SessionId ?? action.Query?.SessionId ?? request?.Request.SessionId;
            var scope = request?.Request.Scope;
            if (session is { } sessionId)
            {
                try { scope ??= (await adapter.GetAsync(sessionId, CancellationToken.None)).Scope; }
                catch (RelayException error) when (error.Code is "not_found" or "legacy_unassigned") { }
            }
            var project = scope?.ProjectId ?? action.ProjectId ?? action.Query?.ProjectId;
            var memberships = Settings.Load().Memberships;
            var accessible = memberships.Where(item => item.EndpointId == caller.EndpointId && caller.ProjectIds.Contains(item.ProjectId))
                .Select(item => item.ProjectId).ToArray();
            project ??= accessible.Length == 1 ? accessible[0] : null;
            if (project is null || !connection.Administrator && !accessible.Contains(project.Value)) return false;
            await observation.RecordIncidentAsync(new(id, action.RequestId, project, action.TaskId, null, session,
                connection.Administrator ? null : caller.EndpointId, state, DateTimeOffset.UtcNow, code, incident), CancellationToken.None);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or RelayException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        { return false; }
    }

    private async Task<ProjectReply> DispatchEnvironmentRequestAsync(AuthenticatedConnection connection, Guid project,
        ProjectAction action, CancellationToken token)
    {
        var caller = connection.Caller;
        var hostAuthority = HasEnvironmentAuthority(connection) || caller.ProjectIds.Contains(project) &&
            (technical.Load().ProjectEnvironmentAuthorities ?? []).Contains(new(connection.ConnectionId, project));
        if (action.Name == "decide_project_environment_request")
        {
            if (!hostAuthority) throw new RelayException("capability_denied", "This decision requires a host-authorized connection for this project.", false);
        }
        else if (action.Name != "list_project_environment_requests" || !hostAuthority)
            Settings.DemandProjectManager(Settings.Load(), caller, project);

        if (action.Name == "list_project_environment_requests")
            return new(EnvironmentRequests: await environmentRequests.ListAsync(project, token));
        if (action.RequestId is not { } id || id == Guid.Empty)
            throw new RelayException("invalid_request", "Select an environment request ID.", false);
        using var admission = Application.Admission.EnterWork(project);
        var actor = connection.ConnectionId == Guid.Empty ? caller.EndpointId : connection.ConnectionId;
        return new(EnvironmentRequest: await environmentRequests.MutateAsync(project, () => action.Name switch
        {
            "request_project_environment" => environmentRequests.SubmitAsync(project, id, actor, action.DisplayName ?? "", token),
            "resume_project_environment_request" => environmentRequests.ResumeManagedAsync(project, id, actor, action.ExpectedState ?? "", token),
            _ => environmentRequests.DecideAsync(project, id, actor,
                action.Name == "cancel_project_environment_request" ? "cancelled" : action.State ?? "",
                action.ExpectedState ?? "", action.Text, action.EnvironmentParent, token)
        }, token));
    }

    private bool HasEnvironmentAuthority(AuthenticatedConnection connection) => connection.Administrator ||
        (technical.Load().ProjectEnvironmentAuthorities ?? []).Contains(new(connection.ConnectionId));

    private async Task<ProjectReply> DispatchCoreAsync(AuthenticatedConnection connection, ProjectAction action, CancellationToken token)
    {
        var caller = connection.Caller;
        static Guid Required(Guid? value, string name) => value is { } id && id != Guid.Empty ? id : throw new RelayException("invalid_request", name + " is required.");
        if (!connection.Administrator && action.ActorId is { } suppliedActor && suppliedActor != caller.EndpointId)
            throw new RelayException("capability_denied", "Caller identity cannot be supplied by an agent request.");
        if (action.Name == "create_project")
            return await onboarding.CreateAsync(connection, Required(action.RequestId, "requestId"), action.DisplayName, token);
        if (action.Name == "invite_project_connection")
            return new(ProjectLink: await onboarding.InviteAsync(connection, Required(action.ProjectId, "projectId"),
                Required(action.ConnectionId, "connectionId"), token));
        if (action.Name == "revoke_project_connection")
            return new(ProjectLink: await onboarding.RevokeAsync(connection, Required(action.ProjectId, "projectId"),
                Required(action.ConnectionId, "connectionId"), token));
        if (action.Name == "attach_project")
            return new(ProjectLink: await onboarding.AttachAsync(connection, Required(action.ProjectId, "projectId"), token));
        if (action.Name == "list_host_environment_requests")
        {
            if (!HasEnvironmentAuthority(connection))
                throw new RelayException("capability_denied", "The host WSL review queue requires a host-authorized connection.", false);
            return new(EnvironmentRequests: await environmentRequests.PendingForHostAsync(token));
        }
        if (action.Name is "list_project_environment_requests" or "request_project_environment" or
            "cancel_project_environment_request" or "decide_project_environment_request" or "resume_project_environment_request")
            return await DispatchEnvironmentRequestAsync(connection, Required(action.ProjectId, "projectId"), action, token);
        if (action.Name is "begin_project_github_credential" or "set_project_github_credential" or "revoke_project_github_credential")
        {
            ProjectOnboarding.DemandParticipant(connection);
            var project = Required(action.ProjectId, "projectId");
            return action.Name switch
            {
                "begin_project_github_credential" => new(GitHubCredentialOffer: await github.BeginCredentialAsync(caller, project,
                    Required(action.RequestId, "requestId"), action.ExpectedState ?? "", token)),
                "set_project_github_credential" => new(GitHub: await github.SetCredentialAsync(caller, project,
                    Required(action.RequestId, "requestId"), action.SealedGitHubCredential ?? "", token)),
                _ => new(GitHub: await github.RevokeCredentialAsync(caller, project, action.ExpectedState ?? "", token))
            };
        }
        if (action.Name is "get_project_github" or "configure_project_github" or "approve_project_github" or "set_project_github_state" or
            "request_project_github_owner_approval" or "refresh_project_github_approval" or "cancel_project_github_approval")
        {
            ProjectOnboarding.DemandParticipant(connection);
            var project = Required(action.ProjectId, "projectId");
            return new(GitHub: action.Name switch
            {
                "get_project_github" => await github.ReadAsync(caller, project, token),
                "configure_project_github" => await github.ConfigureAsync(caller, project, action.GitHubChange ??
                    throw new RelayException("invalid_request", "Expected GitHub connector settings.", false), token),
                "approve_project_github" => await github.ApproveAsync(caller, project, action.GitHubApprovalComment ??
                    throw new RelayException("invalid_request", "Expected the repository owner's comment ID.", false), action.ExpectedState ?? "", token),
                "request_project_github_owner_approval" => await github.RequestOwnerApprovalAsync(caller, project,
                    Required(action.RequestId, "requestId"), action.ExpectedState ?? "", token),
                "refresh_project_github_approval" => await github.RefreshOwnerApprovalAsync(caller, project, action.ExpectedState ?? "", token),
                "cancel_project_github_approval" => await github.CancelOwnerApprovalAsync(caller, project, action.ExpectedState ?? "", token),
                _ => await github.SetStateAsync(caller, project, action.State ?? "", action.ExpectedState ?? "", token)
            });
        }
        if (action.Name is "get_project_setup" or "get_project_environments" or "put_project_participant" or "put_project_workspace")
        {
            ProjectOnboarding.DemandParticipant(connection);
            var project = Required(action.ProjectId, "projectId");
            if (action.Name == "get_project_setup")
                return new(ProjectSetup: Settings.ReadSetup(caller, project));
            if (action.Name == "get_project_environments")
            {
                Settings.DemandProjectManager(Settings.Load(), caller, project);
                return new(ProjectEnvironments: await resources.EnvironmentsAsync(project, token),
                    RequestableEnvironments: environmentRequests.Candidates());
            }
            using var admission = Application.Admission.Enter(project);
            var endpoint = Required(action.EndpointId, "endpointId");
            return action.Name == "put_project_participant"
                ? new(Participant: await Settings.PutParticipantAsync(caller, project, endpoint, action.ParticipantChange ??
                    throw new RelayException("invalid_request", "Expected participant details.", false), resources, token))
                : new(Workspace: await Settings.PutWorkspaceAsync(caller, project, Required(action.WorkspaceId, "workspaceId"), endpoint,
                    action.WorkspaceDefinition ?? throw new RelayException("invalid_request", "Expected workspace details.", false), resources, token));
        }
        if (action.Name == "set_project_state")
        {
            if (action.ProjectId is not { } id || id == Guid.Empty || action.State is not ("active" or "archived") || action.ExpectedState is not ("active" or "archived"))
                throw new RelayException("invalid_request", "Explicit project, state and expectedState (active/archived) are required.");
            var enabled = action.State == "active"; var expected = action.ExpectedState == "active";
            return new(Project: connection.Administrator
                ? await Application.SetProjectStateAsAdministratorAsync(id, enabled, expected, token)
                : await Application.SetProjectStateAsync(caller, id, enabled, expected, token));
        }
        if (action.Name is "get_project_reactions" or "set_project_reactions")
        {
            var project = Required(action.ProjectId, "projectId");
            using var admission = action.Name == "set_project_reactions" ? Application.Admission.Enter(project) : Application.Admission.EnterWork(project);
            var policy = new ProjectPolicy(Settings);
            using var pinned = policy.Pin();
            if (!connection.Administrator) policy.Demand(caller, project, RelayCapabilities.ManageProjectReactions);
            var configuration = policy.Configuration();
            if (!configuration.Projects.Any(item => item.Id == project))
                throw new RelayException("not_found", "Unknown project.", false);
            if (action.Name == "set_project_reactions")
            {
                var replacement = action.Reactions ?? throw new RelayException("invalid_request", "Expected reaction revision and rules.", false);
                foreach (var session in (replacement.Rules ?? []).Where(rule => rule is { Enabled: true, SessionId: not null }).Select(rule => rule.SessionId!.Value).Distinct())
                    if ((await adapter.GetAsync(session, token)).Scope.ProjectId != project)
                        throw new RelayException("invalid_request", "The selected session does not belong to this project.", false);
                return new(Reactions: await reactions.SaveAsync(project, replacement, token));
            }
            return new(Reactions: await reactions.ReadAsync(project, token), ReactionTargets: ReactionTargets(configuration, project));
        }
        if (action.Name == "list_reaction_results")
        {
            var project = Required(action.ProjectId, "projectId");
            var request = Required(action.RequestId, "requestId");
            var source = connection.Administrator ? await Work.ReadAsync(request, token) : await Application.ResultAsync(caller, request, token);
            DemandReactionSource(project, source);
            return new(ReactionRuns: (await reactions.ResultsAsync(project, request, token)).ToArray());
        }
        if (connection.Administrator)
        {
            if (action.Name == "configuration") return new(Configuration: Settings.Load());
            if (action.Name.StartsWith("observe_", StringComparison.Ordinal))
            {
                if (action.Name == "observe_operation")
                {
                    var record = await store.FindAsync(action.RequestId ?? Guid.Empty, token);
                    if (record?.Request.Scope?.ProjectId != action.ProjectId || action.ProjectId is null) throw new RelayException("not_found", "Unknown project operation.");
                    return new(Operation: record);
                }
                var query = action.Query ?? throw new RelayException("invalid_query", "An explicit project observation is required.");
                if (!Settings.Load().Projects.Any(project => project.Id == query.ProjectId)) throw new RelayException("not_found", "Unknown project.");
                var journal = observation;
                return action.Name switch
                {
                    "observe_operations" => new(Operations: await journal.OperationsAsync(query, token)),
                    "observe_messages" => new(Messages: await journal.ObserveMessagesAsync(query, token)),
                    "observe_events" => new(Events: await journal.EventsAsync(query, token)),
                    "observe_sessions" => new(Sessions: await adapter.AllAsync(query, token)),
                    _ => throw new RelayException("invalid_operation", "Unknown observation.")
                };
            }
            var actor = action.ActorId ?? throw new RelayException("authentication_required", "Select the acting project participant for an administrative console action.");
            caller = new(actor, Settings.Load().Memberships.Where(member => member.EndpointId == actor).Select(member => member.ProjectId).ToArray());
        }
        else if (action.ActorId is { } actor && actor != caller.EndpointId) throw new RelayException("capability_denied", "Caller identity cannot be supplied by an agent request.");
        var identifier = action.RequestId ?? Guid.NewGuid();
        if (action.AfterRequestId is { } after)
        {
            var source = await Application.ResultAsync(caller, after, token);
            var target = action.Name switch
            {
                "send_message" => (await Application.SessionAsync(caller, Required(action.SessionId, "sessionId"), token)).Scope.ProjectId,
                "execute_command" => Required(action.ProjectId, "projectId"),
                _ => throw new RelayException("invalid_request", "This action cannot be linked to a reaction.", false)
            };
            DemandReactionSource(target, source);
            if (MonitorProjection.InProgress(source.State) || source.State == "awaiting_approval")
                throw new RelayException("reaction_pending", "The source message has no final result yet.", false);
            await reactions.DemandContinuationAsync(target, after, token);
        }
        try { return action.Name switch
        {
            "configuration" => new(Configuration: Application.Discover(caller)),
            "get_project_access" => new(ProjectAccess: Application.ReadProjectAccess(caller, Required(action.ProjectId, "projectId"), Required(action.EndpointId, "endpointId"))),
            "set_project_access" => new(ProjectAccess: await Application.SetProjectAccessAsync(caller, Required(action.ProjectId, "projectId"),
                Required(action.EndpointId, "endpointId"), action.ExpectedState ?? "",
                action.Access ?? throw new RelayException("invalid_request", "Project access fields are required.", false), token)),
            "inspect_host" => new(Host: await Application.InspectHostAsync(caller, Required(action.ProjectId, "projectId"), Required(action.EndpointId, "endpointId"), token)),
            "open_session" => new(Session: await Application.OpenSessionAsync(caller, Required(action.ProjectId, "projectId"), Required(action.EndpointId, "endpointId"), Required(action.WorkspaceId, "workspaceId"), Required(action.SessionId, "sessionId"), action.DisplayName ?? "", token, action.AdditionalWorkspaces)),
            "set_session_workspaces" => new(Session: await Application.SetSessionWorkspacesAsync(caller, Required(action.SessionId, "sessionId"),
                action.WorkspaceChange ?? throw new RelayException("invalid_request", "A workspace change is required.", false), token)),
            "get_session" => new(Session: await Application.SessionAsync(caller, Required(action.SessionId, "sessionId"), token)),
            "list_sessions" => new(Sessions: await Application.SessionsAsync(caller, action.Query ?? new(Required(action.ProjectId, "projectId")), token)),
            "control_session" => new(Session: await Application.ControlSessionAsync(caller, Required(action.SessionId, "sessionId"), action.Control ?? "", token, action.RequestId)),
            "read_session_terminal" => new(Terminal: await Application.ReadSessionTerminalAsync(caller, Required(action.SessionId, "sessionId"), token)),
            "signal_session_terminal" => new(TerminalSignal: await Application.SignalSessionTerminalAsync(caller,
                Required(action.SessionId, "sessionId"), action.Control ?? "", action.ApprovalRevision, token)),
            "terminal_input" => new(TerminalSignal: await Application.InputSessionTerminalAsync(caller,
                Required(action.SessionId, "sessionId"), action.TerminalInput ??
                    throw new RelayException("invalid_request", "Expected reviewed terminal input.", false), token)),
            "send_message" => await SendWithDeliveryAsync(caller, action, Required(action.SessionId, "sessionId"), identifier, token),
            "send_participant_message" => new(Message: await Application.SendParticipantMessageAsync(caller,
                Required(action.ProjectId, "projectId"), Required(action.EndpointId, "endpointId"), Required(action.RequestId, "messageId"),
                action.Text ?? "", action.InReplyTo, token)),
            "get_participant_message" => new(ParticipantMessage: await Application.ParticipantMessageAsync(caller,
                Required(action.ProjectId, "projectId"), Required(action.RequestId, "messageId"), token)),
            "ack_participant_message" => new(Message: await Application.AcknowledgeParticipantMessageAsync(caller,
                Required(action.ProjectId, "projectId"), Required(action.RequestId, "messageId"), token)),
            "read_participant_inbox" => new(Messages: await Application.ParticipantInboxAsync(caller,
                action.Query ?? new(Required(action.ProjectId, "projectId")), token)),
            "execute_command" => new(Operation: await Application.CommandAsync(caller, Required(action.ProjectId, "projectId"), Required(action.EndpointId, "endpointId"), Required(action.WorkspaceId, "workspaceId"), action.CommandId ?? "", identifier, token)),
            "transfer_file" => new(Operation: await Application.TransferAsync(caller, Required(action.SessionId, "sessionId"), action.Transfer ?? throw new RelayException("invalid_request", "Source and destination artifacts are required."), identifier, token)),
            "get_result" or "cancel_operation" => await DescribeOperationAsync(caller, action, Required(action.RequestId, "requestId"), token),
            "change_project_request" => ProjectReply.WithCancellation(await Application.ChangeRequestAsync(caller,
                Required(action.RequestId, "requestId"), action.RequestChange ?? throw new RelayException("invalid_request", "Request change is required.", false), token)),
            "reschedule_project_request" => new(Operation: await Application.RescheduleRequestAsync(caller,
                Required(action.RequestId, "requestId"), Required(action.AfterRequestId, "newRequestId"), action.SessionId, action.Text, token)),
            "inspect_transfer" or "cleanup_transfer" => new(Partial: await Application.TransferPartialAsync(caller, Required(action.RequestId, "requestId"), action.Name == "cleanup_transfer", token)),
            "list_results" => new(Operations: await Application.ResultsAsync(caller, action.Query ?? new(Required(action.ProjectId, "projectId")),
                token, connection.ConnectionId)),
            "list_events" => new(Events: await Application.EventsAsync(caller, action.Query ?? new(Required(action.ProjectId, "projectId")), token)),
            "read_inbox" => new(Messages: await Application.InboxAsync(caller, action.Query ?? new(Required(action.ProjectId, "projectId")), token)),
            _ => throw new RelayException("invalid_operation", "Unsupported project operation.")
        }; }
        catch (RelayException error) when (action.SessionId is { } sessionId && sessionId != Guid.Empty)
        {
            throw await Application.SessionRefusalAsync(caller, sessionId, action.Name, error, token);
        }
    }

    private async Task<ProjectReply> SendWithDeliveryAsync(CallerIdentity caller, ProjectAction action, Guid session, Guid request,
        CancellationToken token)
    {
        if (action.DeliveryWaitSeconds is { } seconds && (seconds is < 0 or > 60 || action.RequestId is null || request == Guid.Empty))
            throw new RelayException("invalid_request", "Delivery wait requires a stable request_id and a wait between 0 and 60 seconds.", false);
        var work = await Application.MessageAsync(caller, session, request, action.Text ?? "", action.TaskId, token);
        if (action.DeliveryWaitSeconds is not { } limit)
            return new(Operation: work, Delivery: DeliveryProgress.From(work));
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        var duration = TimeSpan.FromSeconds(limit);
        while (DeliveryProgress.From(work)?.State is not ("delivered" or "not_delivered"))
        {
            var remaining = duration - deadline.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, 150)), token);
            work = await Work.ReadAsync(request, token);
        }
        var delivery = DeliveryProgress.From(work);
        return new(Operation: work, Delivery: delivery! with
        {
            WaitOutcome = delivery!.State is "delivered" or "not_delivered" ? delivery.State : "timed_out"
        });
    }

    private async Task<ProjectReply> DescribeOperationAsync(CallerIdentity caller, ProjectAction action, Guid request, CancellationToken token)
    {
        var operation = action.Name == "get_result" ? await Application.ResultAsync(caller, request, token)
            : await Application.CancelAsync(caller, request, token, action.Text);
        return ProjectReply.WithCancellation(operation) with
        { SessionActivity = await Application.RequestActivityAsync(caller, operation, token) };
    }

    private static void DemandReactionSource(Guid project, WorkRecord source)
    {
        if (source.Request.Scope?.ProjectId != project || source.Request.Kind != "message" || source.Request.SessionId is null)
            throw new RelayException("invalid_request", "The source must be a retained session message from the same project.", false);
    }

    private ReactionTarget[] ReactionTargets(ProjectConfiguration configuration, Guid project)
    {
        var settings = technical.Load();
        return (from member in configuration.Memberships
                where member.ProjectId == project && member.Capabilities.Contains(RelayCapabilities.RunCommand)
                    && member.Capabilities.Contains(RelayCapabilities.ReadFile)
                let actor = configuration.Endpoints.Single(item => item.Id == member.EndpointId)
                from access in member.Workspaces where access.Read
                let workspace = configuration.Workspaces.Single(item => item.Id == access.WorkspaceId)
                where configuration.Memberships.Any(item => item.ProjectId == project && item.EndpointId == workspace.EndpointId)
                let target = configuration.Endpoints.Single(item => item.Id == workspace.EndpointId)
                let destination = ScopedCommands.Destination(target)
                where destination != null
                from command in ScopedCommands.Declared(settings, target)
                where (member.CommandIds ?? []).Contains(command.Id, StringComparer.Ordinal)
                select new ReactionTarget(actor.Id, actor.Name, target.Id, destination, target.BindingId, target.Name,
                    workspace.Id, workspace.Name, command.Id, command.Name)).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        archiveStop.Cancel();
        try { await Task.WhenAll(archiveLoop, replyLoop, reactionLoop, followUpLoop, workspaceLoop, githubLoop); }
        finally { githubHttp?.Dispose(); archiveStop.Dispose(); await Work.DisposeAsync(); }
    }
}
