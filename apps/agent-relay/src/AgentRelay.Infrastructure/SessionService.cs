using System.Text.Json;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record RelaySession(Guid Id, string Name, string ProfileId, WslProfile Template, string Root,
    string State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? Diagnostic = null, string? WindowsWorkspace = null,
    SessionDefinition? Definition = null, Guid? RetiredForCancellationId = null, Guid? ReleasedApprovalRequestId = null);
public sealed record SessionDetail(RelaySession Session, AgentStatus? Agent = null, bool WorkActive = false);

public sealed class SessionService
{
    private readonly string dataDirectory;
    private readonly SettingsStore settings;
    private readonly ISessionRuntime agents;
    private readonly WslBridge bridge;
    private readonly SqliteDocuments<RelaySession> store;
    private readonly SqliteDocuments<SessionRuntimeObservation> observations;
    private readonly RelayDatabase database;
    internal SessionWorkspaceStore Workspaces { get; }
    private readonly SemaphoreSlim observationGate = new(1, 1);
    private static readonly RuntimeStamp Host = new(Guid.NewGuid().ToString("N"), AgentRelay.Protocol.McpProcessIdentity.StartedAt);
    private readonly SemaphoreSlim creation = new(1, 1);

    public SessionService(string dataDirectory, SettingsStore settings, ISessionRuntime agents, WslBridge bridge)
        : this(new RelayDatabase(dataDirectory), settings, agents, bridge) { }

    internal SessionService(RelayDatabase database, SettingsStore settings, ISessionRuntime agents, WslBridge bridge)
    {
        dataDirectory = database.DataDirectory; this.database = database; this.settings = settings; this.agents = agents; this.bridge = bridge;
        store = new(database, "sessions");
        observations = new(database, "session_runtime");
        Workspaces = new(database);
    }

    internal async Task<bool> VerifyDormantRetainedRootForArchiveAsync(RelaySession session, CancellationToken token)
    {
        var previous = session.Template;
        var current = settings.Load().Profiles.SingleOrDefault(profile => profile.Id == session.ProfileId);
        if (current is null || current.Root == previous.Root || current.Client != previous.Client ||
            current.Distribution != previous.Distribution || current.User != previous.User ||
            session.Definition is null || !NativeLayout.IsSession(session.Root, session.Id))
            return false;

        string ReadHelper(string name)
        {
            using var resource = typeof(SessionService).Assembly.GetManifestResourceStream("AgentRelay.Infrastructure." + name)
                ?? throw new InvalidDataException("Missing packaged verification helper.");
            using var reader = new StreamReader(resource);
            return reader.ReadToEnd();
        }
        var request = RelayJson.Serialize(new
        {
            action = "verify-dormant",
            session = new { session.Id, session.Root, template = new { previous.User } },
            previous.Client, session.Definition.Scope,
            layoutSource = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(ReadHelper("native_layout.py"))),
            layoutDefinition = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(ReadHelper("native-layout.json")))
        });
        var proof = await WslMaintenance.RunAsync(new(previous.Distribution, previous.User,
            ReadHelper("session_adapter_files.py"), request, 5), token);
        if (proof.ExitCode != 0)
            throw new RelayException("archive_unverified", "The retained native terminal could not be proven stopped: " + proof.Error, false);
        var response = RelayJson.Deserialize<System.Text.Json.JsonElement>(proof.Output);
        if (response.GetProperty("sessionId").GetGuid() != session.Id || !response.GetProperty("dormant").GetBoolean())
            throw new RelayException("archive_unverified", "The retained native terminal returned a mismatched proof.", false);
        return true;
    }

    public Task<IReadOnlyList<RelaySession>> ListAsync(CancellationToken token) => store.ListAsync(token);
    public async Task<RelaySession> FindAsync(Guid id, CancellationToken token) =>
        await store.FindAsync(id, token) ?? throw new RelayException("not_found", "Unknown relay session.");

    /// <seealso cref="ControlAsync"/>
    public async Task<RelaySession> CreateAsync(Guid id, string name, string profileId, CancellationToken token, SessionDefinition? definition = null)
    {
        name = SessionNames.Normalize(name);
        if (id == Guid.Empty) throw new RelayException("invalid_session", "A session identifier is required.");
        await creation.WaitAsync(token);
        try
        {
            var record = await store.FindAsync(id, token);
            if (record is not null && (record.ProfileId != profileId || record.Name != name)) throw new RelayException("id_conflict", "This session identifier already has another definition.");
            if (record is not null && !MatchesDefinition(record.Definition, definition))
                throw new RelayException("id_conflict", "The session belongs to a different project, participant or workspace.");
            if (record is not null && record.State is not ("preparing" or "setup_failed")) return record;
            definition = record?.Definition ?? definition;
            var template = settings.Load().Profiles.SingleOrDefault(profile => profile.Id == profileId)
                ?? throw new RelayException("not_found", "The configured profile does not exist.");
            if (definition is not null) template = template with { AllowLocalWork = definition.AllowLocalWork, Workspace = definition.Workspace.Location };
            if (template.Client == "command") throw new RelayException("capability_denied", "Native sessions require a Codex or Claude profile.");
            if (definition?.AdditionalWorkspaces is { Length: > 0 } additional)
                await VerifyWorkspaceTargetsAsync(definition, template, additional, token);
            record ??= new(id, name.Trim(), profileId, template, RuntimePaths.NativeSession(id), "preparing", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                WindowsWorkspace: RuntimePaths.SessionWorkspace(dataDirectory, id));
            record = record with { WindowsWorkspace = record.WindowsWorkspace ?? RuntimePaths.SessionWorkspace(dataDirectory, id), Definition = definition ?? record.Definition };
            Directory.CreateDirectory(record.WindowsWorkspace!);
            await store.SaveAsync(id, record, token);
            try
            {
                var prepared = await WslProvisioner.PrepareSessionAsync(dataDirectory, id, template, token, definition);
                if (prepared.Root != record.Root) throw new InvalidDataException("Session root identity changed during preparation.");
                record = record with { State = "created", UpdatedAt = DateTimeOffset.UtcNow, Diagnostic = null };
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { record = record with { State = "setup_failed", Diagnostic = error.Message, UpdatedAt = DateTimeOffset.UtcNow }; }
            await store.SaveAsync(id, record, CancellationToken.None);
            return record;
        }
        finally { creation.Release(); }
    }

    private static bool MatchesDefinition(SessionDefinition? retained, SessionDefinition? requested)
    {
        if (requested is null) return retained is null;
        if (retained is null || retained.Scope != requested.Scope ||
            !ScopedSessionContext.SameWorkspace(retained.Workspace, requested.Workspace)) return false;
        if (requested.AdditionalWorkspaces is not { } initial) return true;
        var prior = retained.AdditionalWorkspaces ?? [];
        return prior.Length == initial.Length && prior.Zip(initial)
            .All(pair => ScopedSessionContext.SameWorkspace(pair.First, pair.Second));
    }

    public async Task<WslProfile> ResolveAsync(Guid id, string profileId, CancellationToken token, bool allowClosed = false)
    {
        var session = await FindAsync(id, token);
        if (session.ProfileId != profileId) throw new RelayException("capability_denied", "Session does not belong to this profile.");
        if (!allowClosed) DemandResumable(session);
        if ((!allowClosed && session.State == "closed") || session.State is "preparing" or "setup_failed") throw new RelayException("unavailable", "Session is closed or not prepared.");
        var template = settings.Load().Profiles.SingleOrDefault(profile => profile.Id == profileId)
            ?? throw new RelayException("capability_denied", "Session profile was removed.");
        var previous = session.Template;
        if (template.Client != previous.Client || template.Distribution != previous.Distribution || template.User != previous.User ||
            template.Root != previous.Root || (session.Definition is null && template.AllowLocalWork != previous.AllowLocalWork))
            throw new RelayException("capability_denied", "Session permissions or template context changed. Open a new session instead of silently changing the existing one.");
        return template with { Root = session.Root, Name = session.Name, Workspace = session.Definition?.Workspace.Location ?? previous.Workspace,
            AllowLocalWork = session.Definition?.AllowLocalWork ?? template.AllowLocalWork };
    }

    public async Task<SessionDetail> StatusAsync(Guid id, bool active, CancellationToken token)
    {
        var session = await FindAsync(id, token);
        if (session.State is "closed" or "preparing" or "setup_failed") return new(session, WorkActive: active);
        return new(session, await agents.StatusAsync(await ResolveAsync(id, session.ProfileId, token, allowClosed: true), token), active);
    }

    public async Task<SessionRuntimeObservation> ObserveAsync(Guid id, AgentStatus status, CancellationToken token)
    {
        await observationGate.WaitAsync(token);
        try
        {
            var previous = await observations.FindAsync(id, token);
            var observed = new SessionRuntimeObservation(Host, status.DistributionRuntime, status.NativeRuntime, DateTimeOffset.UtcNow, "unknown");
            // Unavailable telemetry must not erase the last confirmed identities used to classify a later observation.
            if (status.NativePresent is null || status.DistributionRuntime is null || status.NativePresent == true && status.NativeRuntime is null)
                return observed;
            var cause = previous switch
            {
                null => "initial_observation",
                _ when previous.Distribution?.Generation != status.DistributionRuntime.Generation => "wsl_restart",
                _ when previous.Native is not null && status.NativePresent == false => "native_exit",
                _ when previous.Native?.Generation != observed.Native?.Generation => "native_started_or_replaced",
                _ when previous.Host.Generation != observed.Host.Generation => "host_restart",
                _ => previous.Cause
            };
            var result = observed with { Cause = cause };
            if (previous is null || previous.Host != result.Host || previous.Distribution != result.Distribution || previous.Native != result.Native)
                await observations.SaveAsync(id, result, token);
            return result;
        }
        finally { observationGate.Release(); }
    }

    public async Task<SessionDetail> StartAsync(Guid id, CancellationToken token)
    {
        var session = await FindAsync(id, token);
        var agent = await StartNativeAsync(session, await ResolveAsync(id, session.ProfileId, token), token);
        return new(session, agent);
    }

    /// <summary>Observe readiness and restore a verified existing conversation, without issuing work.</summary>
    /// <seealso cref="StartAsync"/>
    internal async Task<AgentStatus> EnsureReadyAsync(RelaySession session, WslProfile profile, bool mayRestore, CancellationToken token)
    {
        var status = await agents.StatusAsync(profile, token);
        if (status.State == "not_started" && mayRestore && status.NativeConversationId is not null && status.DistributionRuntime is not null)
        {
            status = await StartNativeAsync(session, profile, token, requirePinnedConversation: true);
            var readinessDeadline = System.Diagnostics.Stopwatch.StartNew();
            while (status.State == "starting" && readinessDeadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                status = await agents.StatusAsync(profile, token);
            }
        }
        await ObserveAsync(session.Id, status, token);
        if (status.State != "ready")
            throw new RelayException(status.State == "awaiting_approval" ? "session_awaiting_approval" : "session_not_ready",
                $"Native session is {status.State}. {status.Message} No work was dispatched.", false);
        if (session.Definition is { } definition)
        {
            await ConfirmWorkspaceLaunchAsync(definition, status, token);
            var configuration = await Workspaces.ReadAsync(definition, token);
            if (configuration.View.Pending || ((configuration.Revision != 0 || configuration.Desired.Length != 0) &&
                status.WorkspaceRevision != configuration.Revision))
                throw new RelayException("session_workspaces_pending", "The running session has not yet confirmed its workspace change. Read its current configuration.", false);
        }
        return status;
    }

    public async Task<SessionDetail> ReopenAsync(Guid id, CancellationToken token, bool requirePinnedConversation = false)
    {
        var session = await FindAsync(id, token);
        DemandResumable(session);
        var profile = await ResolveAsync(id, session.ProfileId, token, allowClosed: true);
        session = session with { State = "created", UpdatedAt = DateTimeOffset.UtcNow };
        await store.SaveAsync(id, session, token);
        return new(session, await StartNativeAsync(session, profile, token, requirePinnedConversation));
    }

    private async Task<AgentStatus> StartNativeAsync(RelaySession session, WslProfile profile, CancellationToken token, bool requirePinnedConversation = false)
    {
        var definition = session.Definition;
        var configuration = definition is null ? null : await Workspaces.ReadAsync(definition, token);
        try { return await LaunchNativeAsync(session, profile, configuration, token, requirePinnedConversation); }
        catch (RelayException error) when (definition is not null && configuration?.View.Pending == true)
        {
            await Workspaces.RecordFailureAsync(definition, configuration.Revision, error, CancellationToken.None);
            throw;
        }
    }

    private async Task<AgentStatus> LaunchNativeAsync(RelaySession session, WslProfile profile, SessionWorkspaceConfiguration? configuration,
        CancellationToken token, bool requirePinnedConversation)
    {
        if (session.Definition is { Scope: var scope } definition)
        {
            var participant = new ProjectSettingsStore(dataDirectory).Load().Memberships.SingleOrDefault(
                item => item.ProjectId == scope.ProjectId && item.EndpointId == scope.RecipientId);
            if (participant?.NativeConnectionId is { } binding)
            {
                await new ConnectionStore(dataDirectory).DemandParticipantBindingAsync(binding, scope.RecipientId, scope.ProjectId, token);
                if (!File.Exists(RuntimePaths.TransportEntryScript(dataDirectory)))
                    throw new RelayException("adapter_unavailable", "Prepare the scoped MCP transport for this installation before enabling native participant access.", false);
                profile = profile with { ParticipantMcp = McpTransportInstallation.Launch(dataDirectory, binding, wslStdio: true) };
            }
            if (configuration is not null && (configuration.Revision != 0 || configuration.Desired.Length != 0))
            {
                var existing = await agents.StatusAsync(profile, token);
                if (!existing.SupportsWorkspaceConfiguration)
                    throw new RelayException("session_workspace_adapter_unavailable",
                        "This session's native adapter did not confirm support for additional workspaces. Check WSL and the installed adapter before retrying.", false);
                profile = profile with { AdditionalWorkspaces = new(configuration.Revision,
                    await AuthorizeWorkspaceLaunchAsync(session, profile, configuration, token)) };
                // A conversation which was never started has no retained native identity to pin.
                requirePinnedConversation |= existing.NativeConversationId is not null;
            }
        }
        var status = await agents.StartAsync(profile, token, resume: true,
            requirePinnedConversation: requirePinnedConversation || session.ReleasedApprovalRequestId is not null);
        if (session.Definition is { } owned) await ConfirmWorkspaceLaunchAsync(owned, status, token);
        return status;
    }

    internal async Task ConfirmWorkspaceLaunchAsync(SessionDefinition definition, AgentStatus status, CancellationToken token)
    {
        if (status.NativePresent == true && status.State == "ready" && status.WorkspaceRevision is { } revision)
            await Workspaces.ConfirmAsync(definition, revision, token);
    }

    internal async Task ApplyWorkspacesAtIdleAsync(RelaySession session, long revision, CancellationToken token)
    {
        var definition = session.Definition!;
        var configuration = await Workspaces.ReadAsync(definition, token);
        if (configuration.Revision != revision || !configuration.View.Pending) return;

        DemandResumable(session);
        var profile = await ResolveAsync(session.Id, session.ProfileId, token);
        var observed = await agents.StatusAsync(profile, token);
        if (observed.State == "unavailable")
            throw new RelayException("session_idle_unavailable", observed.Details ?? observed.Message, false);
        if (observed.NativePresent == true && observed.State != "ready") return;
        if (observed.WorkspaceRevision == revision)
        {
            await ConfirmWorkspaceLaunchAsync(definition, observed, token);
            return;
        }
        if (observed.NativePresent == true && observed.Activity != "waiting_for_input") return;
        if (!observed.SupportsWorkspaceConfiguration)
            throw new RelayException("session_workspace_adapter_unavailable", "Update the owned WSL session adapter before applying changes.", false);

        await AuthorizeWorkspaceLaunchAsync(session, profile, configuration, token);
        await RestartAtIdleAsync(session, profile, observed, token);
    }

    /// <summary>Restart the pinned conversation only after its old terminal and tracked processes have been released.</summary>
    /// <seealso cref="ReopenAsync"/>
    private async Task RestartAtIdleAsync(RelaySession session, WslProfile profile, AgentStatus observed, CancellationToken token)
    {
        var released = await bridge.CallAsync(profile, "stop_at_idle", new
        {
            Generation = observed.NativeRuntime?.Generation, Conversation = observed.NativeConversationId
        }, token);
        if (!released.TryGetProperty("conversation", out var conversation) || conversation.ValueKind == JsonValueKind.Null)
            return;
        var nativeId = conversation.GetString();
        if (!Guid.TryParse(nativeId, out _) || (observed.NativeConversationId is { } previous && previous != nativeId))
            throw new RelayException("context_lost", "The idle restart receipt does not match the retained conversation.", false);
        await StartNativeAsync(session, profile, token, requirePinnedConversation: true);
    }

    internal async Task<NativeWorkspaceRoot[]> VerifyWorkspaceTargetsAsync(SessionDefinition definition, WslProfile profile,
        RelayWorkspace[] folders, CancellationToken token)
    {
        if (folders.Length == 0) return [];
        if (profile.Client != "codex" || !definition.AllowLocalWork)
            throw new RelayException("session_workspaces_unsupported", "Additional write roots require a Codex WSL session with local work enabled.", false);
        var settingsProfiles = settings.Load().Profiles;
        var endpoints = new ProjectSettingsStore(dataDirectory).Load().Endpoints;
        var roots = new List<NativeWorkspaceRoot>();
        var identity = await WorkspaceIdentity.VerifyNativeAsync(database, profile, definition.Workspace, token);
        var identities = new HashSet<string>(StringComparer.Ordinal) { identity };
        foreach (var folder in folders)
        {
            var endpoint = endpoints.SingleOrDefault(item => item.Id == folder.EndpointId);
            var target = settingsProfiles.SingleOrDefault(item => item.Id == endpoint?.BindingId);
            if (endpoint?.AdapterId is not ("wsl-agent" or "wsl-command") || target?.Distribution != profile.Distribution ||
                target.User != profile.User || !folder.Location.StartsWith('/'))
                throw new RelayException("session_workspace_environment", $"Workspace {folder.Id:D} is outside this Codex WSL environment.", false);
            identity = await WorkspaceIdentity.VerifyNativeAsync(database, profile, folder, token);
            if (!identities.Add(identity))
                throw new RelayException("session_workspace_alias", $"Workspace {folder.Id:D} duplicates another assigned directory.", false);
            roots.Add(new(folder.Location, identity));
        }
        return roots.ToArray();
    }

    private async Task<NativeWorkspaceRoot[]> AuthorizeWorkspaceLaunchAsync(RelaySession session, WslProfile profile,
        SessionWorkspaceConfiguration configuration, CancellationToken token)
    {
        if (configuration.Desired.Length == 0) return [];
        var definition = session.Definition!;
        var policy = new ProjectPolicy(new ProjectSettingsStore(dataDirectory));
        using var snapshot = policy.Pin();
        var caller = new CallerIdentity(configuration.Actor, [definition.Scope.ProjectId]);
        policy.DemandSessionWorkspaceManagement(caller, new(session.Id, session.Name, definition.Scope, session.State));
        var current = policy.SessionWorkspaces(caller, definition.Scope, configuration.View.Desired);
        if (!current.Zip(configuration.Desired).All(pair => ScopedSessionContext.SameWorkspace(pair.First, pair.Second)))
            throw new RelayException("session_workspace_changed", "An assigned workspace moved. Review the session configuration before reopening.", false);
        return await VerifyWorkspaceTargetsAsync(definition, profile, current, token);
    }

    internal async Task<NativeWorkspaceLaunch?> WorkspaceDispatchAsync(RelaySession session, WslProfile profile, CancellationToken token)
    {
        var configuration = await Workspaces.ReadAsync(session.Definition!, token);
        if (configuration.View.Pending)
            throw new RelayException("session_workspaces_pending", "Apply the workspace configuration before sending a new prompt.", false);
        return configuration is { Revision: 0, Desired.Length: 0 } ? null :
            new(configuration.Revision, await AuthorizeWorkspaceLaunchAsync(session, profile, configuration, token));
    }

    private static void DemandResumable(RelaySession session)
    {
        if (session.RetiredForCancellationId is not null)
            throw new RelayException("session_retired_for_cancellation", "This native conversation was retired to prevent an abandoned approval from resuming. Use a new session for new work.", false);
    }

    internal async Task<SessionTerminal> ReadTerminalAsync(RelaySession session, CancellationToken token)
    {
        var profile = TerminalProfile(session);
        var result = await bridge.CallAsync(profile, "read_terminal", new { SessionId = session.Id }, token);
        return result.Deserialize<SessionTerminal>(RelayJson.Options)
            ?? throw new RelayException("terminal_unavailable", "The session adapter returned no terminal snapshot.", false);
    }

    internal async Task<TerminalSignalReceipt> SignalTerminalAsync(RelaySession session, string action, string? approvalRevision, CancellationToken token)
    {
        var profile = action == "escape" ? TerminalProfile(session) : await ResolveAsync(session.Id, session.ProfileId, token);
        var result = await bridge.CallAsync(profile, "signal_terminal", new { SessionId = session.Id, Action = action, ApprovalRevision = approvalRevision }, token);
        var receipt = result.Deserialize<TerminalSignalReceipt>(RelayJson.Options);
        return receipt is { KeySent: true } && receipt.Action == action ? receipt :
            throw new RelayException("terminal_signal_unconfirmed", "The adapter did not confirm sending the key. Read the current terminal.", true);
    }

    internal async Task<TerminalSignalReceipt> InputTerminalAsync(RelaySession session, TerminalInput input, CancellationToken token)
    {
        var profile = await ResolveAsync(session.Id, session.ProfileId, token);
        var result = await bridge.CallAsync(profile, "terminal_input", new
        {
            SessionId = session.Id, InputId = input.Id, input.ViewportRevision, input.Key, input.Text
        }, token);
        var receipt = result.Deserialize<TerminalSignalReceipt>(RelayJson.Options);
        return receipt is { KeySent: true } && receipt.InputId == input.Id ? receipt :
            throw new RelayException("terminal_signal_unconfirmed", "The adapter did not confirm the identified input. Read the terminal before continuing.", true);
    }

    private static WslProfile TerminalProfile(RelaySession session)
    {
        if (session.State is "closed" or "preparing" or "setup_failed" || !NativeLayout.IsSession(session.Root, session.Id))
            throw new RelayException("terminal_unavailable", "No live owned terminal is available for this retained session.", false);
        return session.Template with { Root = session.Root };
    }

    internal async Task<bool> VerifyDormantApprovalAsync(RelaySession session, WorkRequest request, CancellationToken token)
    {
        if (session.RetiredForCancellationId is not null || session.Definition is not { } definition ||
            !ProjectPolicy.IsSessionRequest(request, definition)) return false;
        var profile = await ResolveAsync(session.Id, session.ProfileId, token, allowClosed: true);
        try
        {
            var proof = await bridge.CallAsync(profile, "verify_dormant_approval", new { requestId = request.Id, definition.Scope }, token);
            if (proof.TryGetProperty("dormant", out var dormant) && dormant.ValueKind == JsonValueKind.True) return true;
            if (proof.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                throw new RelayException("session_awaiting_approval", "Dormant approval could not be verified: " + reason.GetString(), false);
            return false;
        }
        catch (RelayException error) when (error.Code == "cancellation_unconfirmed")
        {
            throw new RelayException("session_awaiting_approval", error.Message, false);
        }
    }

    internal async Task<bool> CloseApprovalSessionAsync(RelaySession session, WorkRequest request, CancellationToken token)
    {
        if (request.Kind != "message" || session.Definition is not { } definition || !ProjectPolicy.IsSessionRequest(request, definition) ||
            session.RetiredForCancellationId is { } other && other != request.Id)
            throw new RelayException("cancellation_unconfirmed", "The retained request does not identify this native approval.", false);
        var profile = await ResolveAsync(session.Id, session.ProfileId, token, allowClosed: true);
        var proofRequest = new { requestId = request.Id, definition.Scope };
        bool stopped;
        try
        {
            var prepared = await bridge.CallAsync(profile, "prepare_approval_stop", proofRequest, token);
            DemandApprovalProof(prepared, request.Id, "prepared");
            // Persist the fence before sending any signal. After interruption, closing the same request can resume the proof.
            if (session.RetiredForCancellationId is null)
            {
                session = session with { RetiredForCancellationId = request.Id, UpdatedAt = DateTimeOffset.UtcNow };
                await store.SaveAsync(session.Id, session, token);
            }
            var proof = await bridge.CallAsync(profile, "confirm_approval_stop", proofRequest, token);
            stopped = proof.TryGetProperty("stopped", out var stopResult) && stopResult.ValueKind == System.Text.Json.JsonValueKind.True;
            DemandApprovalProof(proof, request.Id, stopped ? "stopped" : "terminalClosed");
        }
        catch (RelayException error) when (error.Code == "approval_already_resolved" && session.RetiredForCancellationId == request.Id)
        {
            // The native adapter only returns this before a stop could have been sent.
            await store.SaveAsync(session.Id, session with { RetiredForCancellationId = null, UpdatedAt = DateTimeOffset.UtcNow }, token);
            throw;
        }
        if (session.State != "closed")
            await store.SaveAsync(session.Id, session with { State = "closed", UpdatedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
        return stopped;
    }

    /// <seealso cref="CloseApprovalSessionAsync"/>
    internal async Task VerifyClosedApprovalAsync(RelaySession session, WorkRequest request, CancellationToken token)
    {
        if (session.State != "closed" || session.RetiredForCancellationId != request.Id ||
            session.Definition is not { } definition || !ProjectPolicy.IsSessionRequest(request, definition))
            throw new RelayException("session_closure_changed", "The closed terminal does not match the retained approval. Inspect the original session and request.", false);
        var profile = await ResolveAsync(session.Id, session.ProfileId, token, allowClosed: true);
        var proof = await bridge.CallAsync(profile, "verify_closed_approval", new { requestId = request.Id, definition.Scope }, token);
        DemandApprovalProof(proof, request.Id, "released");
    }

    private static void DemandApprovalProof(System.Text.Json.JsonElement proof, Guid requestId, string stage)
    {
        if (!proof.TryGetProperty("requestId", out var id) || !id.TryGetGuid(out var confirmed) || confirmed != requestId ||
            !proof.TryGetProperty(stage, out var observed) || observed.ValueKind != System.Text.Json.JsonValueKind.True)
            throw new RelayException("cancellation_unconfirmed", "The native runtime did not confirm the requested cancellation phase.", false);
    }

    public async Task<RelaySession> RenameAsync(Guid id, string name, CancellationToken token)
    {
        name = SessionNames.Normalize(name); var session = await FindAsync(id, token);
        session = session with { Name = name.Trim(), UpdatedAt = DateTimeOffset.UtcNow };
        await store.SaveAsync(id, session, token); return session;
    }

    /// <seealso cref="CreateAsync"/>
    public async Task<RelaySession> ControlAsync(Guid id, bool close, CancellationToken token)
    {
        var session = await FindAsync(id, token);
        if (session.State == "closed") return session;
        var profile = await ResolveAsync(id, session.ProfileId, token);
        await bridge.CallAsync(profile, close ? "stop" : "interrupt", new { }, token);
        session = session with { State = close ? "closed" : "interruption_requested", UpdatedAt = DateTimeOffset.UtcNow };
        await store.SaveAsync(id, session, token); return session;
    }
}
