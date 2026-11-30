using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

internal sealed class SessionWorkspaceMaintenance(SessionService sessions, ScopedSessionContext context)
{
    private readonly Dictionary<Guid, (long Revision, DateTimeOffset Due, int Attempts)> attempts = [];

    public async Task SweepAsync(RelayApplication application, Action<Exception>? reportError, CancellationToken token)
    {
        var candidates = await sessions.Workspaces.PendingAsync(token);
        var pending = candidates.Select(item => item.Session).ToHashSet();
        foreach (var id in attempts.Keys.Where(id => !pending.Contains(id)).ToArray()) attempts.Remove(id);
        var now = DateTimeOffset.UtcNow;
        var due = candidates.Where(item => !attempts.TryGetValue(item.Session, out var previous) ||
            previous.Revision != item.Revision || previous.Due <= now).ToArray();
        var outcomes = new System.Collections.Concurrent.ConcurrentDictionary<Guid, bool>();
        await Parallel.ForEachAsync(due, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 },
            async (item, stopping) =>
            {
                try
                {
                    await application.RunAtSessionIdleAsync(item.Session,
                        (snapshot, ct) => ApplyAsync(snapshot, item.Revision, ct), stopping);
                    outcomes[item.Session] = false;
                }
                catch (RelayException error) when (error.Code == "busy") { outcomes[item.Session] = false; }
                catch (Exception error) when (!stopping.IsCancellationRequested)
                {
                    outcomes[item.Session] = true;
                    reportError?.Invoke(error);
                }
            });
        foreach (var item in due)
        {
            var previous = attempts.GetValueOrDefault(item.Session);
            var count = previous.Revision == item.Revision ? Math.Min(previous.Attempts + 1, 5) : 1;
            var delay = outcomes.GetValueOrDefault(item.Session) ? 2 << count : Math.Min(2 << count, 10);
            attempts[item.Session] = (item.Revision, DateTimeOffset.UtcNow.AddSeconds(delay), count);
        }
    }

    private async Task ApplyAsync(SessionSnapshot snapshot, long revision, CancellationToken token)
    {
        if (snapshot.WorkspaceConfiguration is not { Pending: true } view || view.Revision != revision) return;
        var record = await context.RecordAsync(snapshot.Id, token);
        var definition = record.Definition!;
        try
        {
            context.ValidateDefinition(definition);
            await sessions.ApplyWorkspacesAtIdleAsync(record, revision, token);
        }
        catch (RelayException error)
        {
            await sessions.Workspaces.RecordFailureAsync(definition, revision, error, token);
            throw;
        }
    }
}
