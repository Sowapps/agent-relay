namespace AgentRelay.Core;

public sealed record SessionWorkspaceChange(Guid Id, long ExpectedRevision, Guid[] Workspaces);
public sealed record SessionWorkspaceDiagnostic(string Code, string Message, DateTimeOffset At);
public sealed record SessionWorkspaceView(long Revision, Guid[] Desired, Guid[] Applied, bool Pending,
    SessionWorkspaceDiagnostic? Diagnostic = null);

public sealed partial class RelayApplication
{
    /// <summary>Record a new set of write roots on the retained session without sending any work.</summary>
    /// <seealso cref="OpenSessionAsync"/>
    /// <seealso cref="ControlSessionAsync"/>
    public async Task<SessionSnapshot> SetSessionWorkspacesAsync(CallerIdentity caller, Guid id, SessionWorkspaceChange change,
        CancellationToken token)
    {
        var retained = await sessions.GetAsync(id, token);
        using var admission = Admission.EnterWork(retained.Scope.ProjectId);
        using var lease = await Gate(id, token);
        using var snapshot = policy.Pin();
        var session = await sessions.GetAsync(id, token);
        policy.DemandSessionWorkspaceManagement(caller, session);
        if (change.Id == Guid.Empty || change.ExpectedRevision < 0)
            throw new RelayException("invalid_request", "A change ID and a nonnegative expected revision are required.", false);
        var workspaces = policy.SessionWorkspaces(caller, session.Scope, change.Workspaces);
        return await sessions.SetWorkspacesAsync(id, caller.EndpointId, change, workspaces, token);
    }
}
