namespace AgentRelay.Core;

public sealed record TerminalApproval(string Revision, string Text);
public sealed record TerminalCondition(string Kind, string Summary, string Source);
public sealed record TerminalInput(Guid Id, string ViewportRevision, string? Key = null, string? Text = null);
public sealed record SessionTerminal(string Client, string Text, TerminalApproval? Approval,
    DateTimeOffset? ObservedAt = null, bool? CanDecideApproval = null, string? MissingCapability = null,
    string? ViewportRevision = null, TerminalCondition? Condition = null, bool? CanSendInput = null, bool? CanEscape = null);
public sealed record TerminalSignalReceipt(string Action, bool KeySent, Guid? InputId = null, string? ViewportRevision = null,
    TerminalCondition? Condition = null, string? ObservationError = null, DateTimeOffset? ObservedAt = null);
public sealed record ApprovalProgress(DateTimeOffset? ExpiredAt, DateTimeOffset? RefusedAt, bool TurnEnded,
    DateTimeOffset? SessionClosedAt, DateTimeOffset? StopConfirmedAt, DateTimeOffset? EscapeSentAt,
    DateTimeOffset? ResumeVerifiedAt)
{
    public string? NextAction => StopConfirmedAt is not null || SessionClosedAt is not null || ResumeVerifiedAt is not null ? null :
        RefusedAt is not null || EscapeSentAt is not null || TurnEnded ? "get_result" : "read_session_terminal";
    public static ApprovalProgress? From(WorkRecord work) => work is
        { State: "awaiting_approval" or "approval_expired" } or { ApprovalWaitingSince: not null } or
        { TerminalRefusalSentAt: not null } or { TerminalEscapeSentAt: not null }
        ? new(work.ApprovalExpiredAt, work.TerminalRefusalSentAt, work.NativeTurnEnded, work.SessionClosedAt,
            work.CancellationConfirmedAt, work.TerminalEscapeSentAt, work.ApprovalResumeVerifiedAt)
        : null;
}

public sealed partial class RelayApplication
{
    /// <summary>Read the current viewport of the owned session for review or targeted terminal input.</summary>
    /// <seealso cref="SignalSessionTerminalAsync"/>
    public async Task<SessionTerminal> ReadSessionTerminalAsync(CallerIdentity caller, Guid id, CancellationToken token)
    {
        using var admission = Admission.EnterWork((await sessions.GetAsync(id, token)).Scope.ProjectId);
        using var snapshot = policy.Pin();
        using var sessionLease = await Gate(id, token);
        var session = await TerminalAccessAsync(caller, id, token);
        var terminal = await sessions.ReadTerminalAsync(id, token);
        var observedAt = DateTimeOffset.UtcNow;
        try
        {
            policy.Demand(caller, session.Scope.ProjectId, RelayCapabilities.DecideApproval);
            return terminal with { ObservedAt = observedAt, CanDecideApproval = terminal.Approval is not null,
                CanSendInput = terminal.ViewportRevision is not null, CanEscape = true };
        }
        catch (RelayException error) when (error.Code is "capability_denied" or "project_draining" or "project_archived")
        {
            return terminal with { ObservedAt = observedAt, CanDecideApproval = false, CanSendInput = false, CanEscape = true,
                MissingCapability = error.Code == "capability_denied" ? RelayCapabilities.DecideApproval : null };
        }
    }

    /// <summary>Send a fixed key to the owned session. Approval requires the exact reviewed viewport.</summary>
    /// <seealso cref="ReadSessionTerminalAsync"/>
    public async Task<TerminalSignalReceipt> SignalSessionTerminalAsync(CallerIdentity caller, Guid id,
        string action, string? approvalRevision, CancellationToken token)
    {
        if (action is not ("escape" or "approve" or "refuse") || (action == "escape" ? approvalRevision is not null :
            approvalRevision is not { Length: 64 } || !approvalRevision.All(Uri.IsHexDigit)))
            throw new RelayException("invalid_request", "Choose Escape, or approve/refuse using the reviewed approval revision.", false);
        using var admission = Admission.EnterWork((await sessions.GetAsync(id, token)).Scope.ProjectId);
        using var snapshot = policy.Pin();
        using var sessionLease = await Gate(id, token);
        var session = await TerminalAccessAsync(caller, id, token);
        if (action != "escape")
            policy.Demand(caller, session.Scope.ProjectId, RelayCapabilities.DecideApproval);
        var pending = action != "approve" ? await work.RetainedApprovalsAsync(id, token) : [];
        var receipt = await sessions.SignalTerminalAsync(id, action, approvalRevision, token);
        if (receipt.KeySent && pending.Count == 1)
            await work.RecordApprovalSignalAsync(pending[0].Request.Id, action, CancellationToken.None);
        if (receipt.KeySent && action is ("escape" or "refuse"))
            await work.RecordTerminalInterruptionAsync(id, cancelActive: action == "escape", CancellationToken.None);
        return receipt with { ObservedAt = receipt.ObservedAt ?? DateTimeOffset.UtcNow };
    }

    /// <summary>Send one reviewed key or one literal input to a terminal of the project.</summary>
    /// <seealso cref="ReadSessionTerminalAsync"/>
    public async Task<TerminalSignalReceipt> InputSessionTerminalAsync(CallerIdentity caller, Guid id, TerminalInput input, CancellationToken token)
    {
        if (input.Id == Guid.Empty || input.ViewportRevision is not { Length: 64 } || !input.ViewportRevision.All(Uri.IsHexDigit) ||
            (input.Key is null) == (input.Text is null) ||
            input.Text is { } text && (text.Length is < 1 or > 1024 || text.Any(char.IsControl)))
            throw new RelayException("invalid_request", "Expected one key or one line of printable text, a viewport revision and an input ID.", false);
        using var admission = Admission.EnterWork((await sessions.GetAsync(id, token)).Scope.ProjectId);
        using var snapshot = policy.Pin();
        using var sessionLease = await Gate(id, token);
        var session = await TerminalAccessAsync(caller, id, token);
        policy.Demand(caller, session.Scope.ProjectId, RelayCapabilities.DecideApproval);
        var receipt = await sessions.InputTerminalAsync(id, input, token);
        return receipt with { ObservedAt = receipt.ObservedAt ?? DateTimeOffset.UtcNow };
    }

    private async Task<SessionSnapshot> TerminalAccessAsync(CallerIdentity caller, Guid id, CancellationToken token)
    {
        var session = await sessions.GetAsync(id, token);
        if (policy.CanManageProjectSessions(caller, session.Scope.ProjectId))
            return session;
        policy.DemandSession(caller, session, RelayCapabilities.ManageSession);
        return session;
    }
}
