using System.Runtime.CompilerServices;

namespace AgentRelay.Core;

public sealed record AdmissionHolder(string Operation, Guid CorrelationId, DateTimeOffset AcquiredAt);
public sealed record AdmissionConflict(AdmissionHolder Holder, int RetryAfterMilliseconds);

// Short admission/lifecycle leases, not execution leases. Unrelated projects remain independent.
public sealed class ProjectAdmission
{
    private readonly object sync = new();
    private readonly Dictionary<Guid, AdmissionHolder> projects = [];
    private readonly Dictionary<Guid, List<AdmissionHolder>> work = [];
    private readonly AsyncLocal<(string Operation, Guid CorrelationId)?> operation = new();
    private AdmissionHolder? configuring;

    public IDisposable Identify(string name, Guid correlationId)
    {
        var previous = operation.Value;
        operation.Value = (name, correlationId);
        return new Lease(() => operation.Value = previous);
    }

    public IDisposable Enter(Guid projectId, [CallerMemberName] string caller = "")
    {
        lock (sync)
        {
            if ((configuring ?? projects.GetValueOrDefault(projectId) ?? work.GetValueOrDefault(projectId)?.FirstOrDefault()) is { } blocker)
                throw Busy(blocker);
            projects.Add(projectId, Holder(caller));
            return new Lease(() => { lock (sync) projects.Remove(projectId); });
        }
    }

    public IDisposable EnterWork(Guid projectId, [CallerMemberName] string caller = "")
    {
        lock (sync)
        {
            if ((configuring ?? projects.GetValueOrDefault(projectId)) is { } blocker) throw Busy(blocker);
            var holder = Holder(caller);
            if (!work.TryGetValue(projectId, out var holders)) work.Add(projectId, holders = []);
            holders.Add(holder);
            return new Lease(() => ReleaseWork(projectId, holder));
        }
    }

    private void ReleaseWork(Guid projectId, AdmissionHolder holder)
    {
        lock (sync)
        {
            var holders = work[projectId];
            holders.Remove(holder);
            if (holders.Count == 0) work.Remove(projectId);
        }
    }
    public IDisposable Configure([CallerMemberName] string caller = "")
    {
        lock (sync)
        {
            if ((configuring ?? projects.Values.FirstOrDefault() ?? work.Values.FirstOrDefault()?.FirstOrDefault()) is { } blocker)
                throw Busy(blocker);
            configuring = Holder(caller);
            return new Lease(() => { lock (sync) configuring = null; });
        }
    }

    private AdmissionHolder Holder(string caller) => operation.Value is { } current
        ? new(current.Operation, current.CorrelationId, DateTimeOffset.UtcNow)
        : new(caller, Guid.NewGuid(), DateTimeOffset.UtcNow);

    private static RelayException Busy(AdmissionHolder holder) =>
        new("busy", "An admission lease is held. Inspect the blocking operation and retry after the indicated delay.", false)
        { AdmissionConflict = new(holder, 1000) };
    private sealed class Lease(Action release) : IDisposable
    {
        private Action? callback = release;
        public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke();
    }
}
