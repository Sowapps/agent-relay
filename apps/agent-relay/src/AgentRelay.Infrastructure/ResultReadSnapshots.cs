using System.Text.Json;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

/// <summary>Retains bounded, immutable result previews without a SQLite transaction between pages.</summary>
internal sealed class ResultReadSnapshots(TimeProvider clock)
{
    internal const int MaxCaptureRows = 20_000;
    internal const int MaxCaptureBytes = 32 * 1024 * 1024;
    private const int MaxSnapshots = 16;
    private const int MaxRetainedBytes = 128 * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly Dictionary<Guid, Snapshot> snapshots = [];
    private readonly SemaphoreSlim capture = new(1, 1);
    private readonly object gate = new();

    private sealed record Snapshot(Guid Id, ReadQuery Filter, ResultsReadAccess Access, long CapturedRevision,
        DateTimeOffset ExpiresAt, List<byte[]> Rows, int Bytes);

    internal async Task<ReadPage<WorkRecord>> CaptureAsync(ReadQuery query, ResultsReadAccess access,
        Func<ReadQuery, CancellationToken, Task<(long Revision, List<byte[]> Rows)>> read,
        Func<Guid, CancellationToken, Task<long>> readRevision, CancellationToken token)
    {
        await capture.WaitAsync(token);
        try
        {
            lock (gate) { Prune(); DemandCapacity(0); }
            var filter = Filter(query);
            var (revision, rows) = await read(filter, token);
            var current = await readRevision(query.ProjectId, token);
            token.ThrowIfCancellationRequested();
            var saved = new Snapshot(Guid.NewGuid(), filter, access, revision, clock.GetUtcNow() + Lifetime,
                rows, rows.Sum(item => item.Length));
            lock (gate)
            {
                Prune();
                DemandCapacity(saved.Bytes);
                snapshots.Add(saved.Id, saved);
            }
            return Page(saved, query, current);
        }
        finally { capture.Release(); }
    }

    internal async Task<ReadPage<WorkRecord>> ReadAsync(Guid id, ReadQuery query, ResultsReadAccess access,
        Func<Guid, CancellationToken, Task<long>> readRevision, CancellationToken token)
    {
        Snapshot saved;
        lock (gate)
        {
            Prune();
            if (!snapshots.TryGetValue(id, out var found) || found.Access.ConnectionId != access.ConnectionId ||
                found.Access.EndpointId != access.EndpointId || found.Filter.ProjectId != query.ProjectId)
                throw new RelayException("results_snapshot_expired", "No current result snapshot for this connection and project. Begin a new read.", false);
            saved = found;
            if (saved.Access != access)
            {
                snapshots.Remove(id);
                throw new RelayException("results_snapshot_access_changed", "Project access changed. Begin a new consistent result read.", false);
            }
            if (Filter(query) != saved.Filter)
                throw new RelayException("results_snapshot_query_changed", "Reuse the filters selected when the result snapshot began.", false);
            if (query.Cursor > saved.Rows.Count || query.ReleaseSnapshot && query.Cursor is not null)
                throw new RelayException("invalid_query", "Use a cursor from this snapshot, or release it without a cursor.", false);
            if (query.ReleaseSnapshot) snapshots.Remove(id);
        }
        var current = await readRevision(query.ProjectId, token);
        return query.ReleaseSnapshot ? new([], null, false, Snapshot: Status(saved, current, released: true)) :
            Page(saved, query, current);
    }

    private static ReadPage<WorkRecord> Page(Snapshot saved, ReadQuery query, long current)
    {
        var offset = (int)(query.Cursor ?? 0);
        var items = new List<WorkRecord>();
        var bytes = 0;
        while (offset < saved.Rows.Count && items.Count < query.Limit)
        {
            var row = saved.Rows[offset];
            if (bytes + row.Length > ProjectJournal.PageByteLimit) break;
            items.Add(JsonSerializer.Deserialize<WorkRecord>(row, RelayJson.Options) ??
                throw new JsonException("Missing retained result preview."));
            offset++;
            bytes += row.Length;
        }
        var more = offset < saved.Rows.Count;
        return new(items, more ? offset : null, more, Snapshot: Status(saved, current));
    }

    private static ResultsSnapshotStatus Status(Snapshot saved, long current, bool released = false) =>
        new(saved.Id, saved.CapturedRevision, current, saved.ExpiresAt, released);

    private static ReadQuery Filter(ReadQuery query) => query with
    {
        Cursor = null, Limit = 50, Consistent = false, SnapshotToken = null, ReleaseSnapshot = false,
        Search = string.IsNullOrEmpty(query.Search) ? null : query.Search
    };

    internal void PruneExpired()
    {
        lock (gate) Prune();
    }

    private void Prune()
    {
        var now = clock.GetUtcNow();
        foreach (var id in snapshots.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            snapshots.Remove(id);
    }

    private void DemandCapacity(int bytes)
    {
        if (snapshots.Count >= MaxSnapshots || snapshots.Values.Sum(item => item.Bytes) + bytes > MaxRetainedBytes)
            throw new RelayException("results_snapshot_capacity", "Release an existing result snapshot or retry after it expires.", false);
    }
}
