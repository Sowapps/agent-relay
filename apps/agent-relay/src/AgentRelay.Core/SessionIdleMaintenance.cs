namespace AgentRelay.Core;

public sealed partial class RelayApplication
{
    /// <summary>Serialize maintenance with submissions and lifecycle changes on one open session.</summary>
    public async Task<bool> RunAtSessionIdleAsync(Guid id, Func<SessionSnapshot, CancellationToken, Task> action, CancellationToken token)
    {
        var retained = await sessions.GetAsync(id, token);
        using var admission = Admission.EnterWork(retained.Scope.ProjectId);
        using var lease = await Gate(id, token);
        using var snapshot = policy.Pin();
        var current = await sessions.GetAsync(id, token);
        if (current.State is "closed" or "preparing" or "setup_failed" ||
            !policy.Configuration().Projects.Any(project => project.Id == current.Scope.ProjectId && project.Enabled && !project.ArchiveRequested) ||
            await work.HasUnsettledSessionWorkAsync(id, token))
            return false;
        await action(current, token);
        return true;
    }
}
