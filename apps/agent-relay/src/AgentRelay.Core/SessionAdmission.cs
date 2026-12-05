namespace AgentRelay.Core;

public sealed record SessionBlocker(string Code, Guid SessionId, Guid? RequestId, string Source, DateTimeOffset ObservedAt,
    string Fact, string MissingProof, string NextAction, string? Capability = null, string? AuthorizedActor = null,
    string? RequestState = null, string? AlternativeAction = null);

public sealed record SessionAdmissionState(string State, DateTimeOffset ObservedAt, SessionBlocker[] Blockers);

public sealed partial class RelayApplication
{
    private const string SessionRecoveryActor = "session owner, mandated participant or authorized manager of this project";

    public async Task<RelayException> SessionRefusalAsync(CallerIdentity caller, Guid id, string operation, RelayException error,
        CancellationToken token)
    {
        var known = error.Blockers;
        if (known is { Length: > 0 })
        {
            try { DemandRequestRead(caller, (await sessions.GetAsync(id, token)).Scope.ProjectId); }
            catch (RelayException)
            {
                known = known.Select(item => item with { RequestId = null, RequestState = null }).ToArray();
            }
        }
        else
        {
            var (wanted, next, grant, actor, alternative) = error.Code switch
            {
                "context_lost" or "session_retired_for_cancellation" => ("A verifiable retained conversation.", "open_session", RelayCapabilities.ManageSession,
                    "authorized session manager", (string?)null),
                "session_runtime_still_active" or "cancellation_unconfirmed" or "session_closure_changed" =>
                    ("Release of the original terminal and tracked processes.", "get_session", RelayCapabilities.ManageSession, "authorized session manager", "open_session"),
                "session_awaiting_approval" or "session_input_required" => ("A decision or a verified release of the native prompt.", "read_session_terminal",
                    RelayCapabilities.ManageSession, SessionRecoveryActor, "open_session"),
                "terminal_changed" or "terminal_approval_changed" or "terminal_decision_recorded" or "terminal_signal_unconfirmed" =>
                    ("The current terminal screen and the effect of any earlier input.", "read_session_terminal", RelayCapabilities.ManageSession,
                        SessionRecoveryActor, "get_session"),
                "terminal_unavailable" => ("A live terminal for the retained session.", "get_session", RelayCapabilities.ManageSession,
                    SessionRecoveryActor, "reopen_session"),
                "capability_denied" => ("An applicable grant or session mandate.", "get_project_access",
                    operation == "send_message" ? RelayCapabilities.SendMessage : RelayCapabilities.ManageSession,
                    "project access administrator", (string?)null),
                "not_found" => ("A retained session ID accessible to the caller.", "list_sessions", RelayCapabilities.ReadHistory,
                    "authorized project participant", (string?)null),
                _ => ("Current session admission and readiness.", "get_session", RelayCapabilities.ReadHistory,
                    "authorized project participant", (string?)null)
            };
            known = [new(error.Code, id, null, "relay_admission", DateTimeOffset.UtcNow, error.Message, wanted, next, grant, actor,
                AlternativeAction: alternative)];
        }
        return new RelayException(error.Code, error.Message, error.EffectsPossible, error.NativeTurnEnded, error.NativeRetryDelay)
        { Blockers = known, AdmissionConflict = error.AdmissionConflict };
    }

    private async Task<SessionSnapshot> WithAdmissionAsync(CallerIdentity caller, SessionSnapshot session, CancellationToken token)
    {
        var id = session.Id;
        var project = policy.Configuration().Projects.Single(item => item.Id == session.Scope.ProjectId);
        var now = DateTimeOffset.UtcNow;
        var blockers = (await work.SessionBlockersAsync(id, token)).ToList();
        if (!project.Enabled || project.ArchiveRequested)
            blockers.Add(new(project.Enabled ? "project_draining" : "project_archived", id, null, "project_policy", now,
                "The project is not admitting new work.", "Active project admission.", "get_session", RelayCapabilities.ManageProject, "project administrator"));
        var canSend = policy.CanControlSession(caller, session, RelayCapabilities.SendMessage);
        if (canSend && project.Enabled && !project.ArchiveRequested)
        {
            try { policy.Message(caller, session.Scope.ProjectId, session.Scope.RecipientId, session.Scope.WorkspaceId); }
            catch (RelayException error) when (error.Code == "capability_denied") { canSend = false; }
        }
        if (!canSend)
            blockers.Add(new("capability_denied", id, null, "project_policy", now,
                "This participant is missing a session send grant.", "An applicable send grant or mandate.", "get_project_access",
                RelayCapabilities.SendMessage, "session owner or explicitly mandated participant"));
        if (session.WorkspaceConfiguration?.Pending == true)
            blockers.Add(new("session_workspaces_pending", id, null, "relay_journal", now,
                "A workspace revision is pending.", "Confirmation of the new workspace revision by the native runtime.", "get_session"));
        if (session.State != "ready")
        {
            var (code, action, proof) = session.State switch
            {
                "closed" when session.ReplacementRequired => ("session_retired_for_cancellation", "open_session", "A new authorized conversation while the original history is retained."),
                "closed" => ("session_closed", "reopen_session", "A running, ready instance of the pinned conversation."),
                "not_started" => ("session_not_started", "reopen_session", "The pinned conversation and a ready native runtime."),
                "awaiting_approval" => ("native_approval_pending", "read_session_terminal", "A decision on the currently observed native prompt."),
                "attention_required" => ("session_input_required", "read_session_terminal", "A reviewed user action or a fresh ready observation."),
                "starting" => ("session_starting", "get_session", "The current native runtime and its MCP readiness marker."),
                _ => ("session_readiness_unverified", "get_session", "A fresh verified native readiness observation.")
            };
            var source = session.TerminalCondition is { Kind: not "unknown" } conditionEvidence ? conditionEvidence.Source :
                session.Activity is null || session.State == "closed" ? "relay_journal" : "native_runtime";
            blockers.Add(new(code, id, null, source,
                session.Activity?.ObservedAt ?? now, session.TerminalCondition is { Kind: not "unknown" } condition
                    ? condition.Summary : $"Observed session state: {session.State}.", proof, action,
                action is "reopen_session" or "read_session_terminal" or "open_session" ? RelayCapabilities.ManageSession : null,
                action is "reopen_session" or "read_session_terminal" ? SessionRecoveryActor : null));
        }
        bool uncertain = blockers.All(item => item.Code == "session_readiness_unverified");
        return session with { Admission = new(blockers.Count == 0 ? "ready" : uncertain ? "unverified" : "blocked", now, blockers.ToArray()) };
    }

    private async Task<SessionSnapshot> InspectAdmissionAsync(CallerIdentity caller, SessionSnapshot retained, CancellationToken token)
    {
        try { return await WithAdmissionAsync(caller, await sessions.InspectAsync(retained.Id, token), token); }
        catch (Exception error) when (error is IOException or TimeoutException || error is RelayException { Code: not "not_found" })
        {
            var unverified = await WithAdmissionAsync(caller, retained with { State = "unknown", Runtime = null, Activity = null }, token);
            return unverified with { Admission = unverified.Admission! with
            {
                Blockers = unverified.Admission.Blockers.Select(blocker => blocker.Code != "session_readiness_unverified" ? blocker :
                    blocker with { Fact = $"Native inspection failed ({(error as RelayException)?.Code ?? (error is TimeoutException ? "timeout" : "storage_unavailable")}).",
                        Source = "native_inspection" }).ToArray()
            } };
        }
    }
}
