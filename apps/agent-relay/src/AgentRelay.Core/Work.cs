namespace AgentRelay.Core;

public sealed record TransferRequest(string Direction, string SourcePath, string DestinationPath, bool Overwrite = false);
public sealed record WorkRequest(Guid Id, string ProfileId, string Kind, string Text = "", string? CommandId = null, Guid? SessionId = null,
    TransferRequest? Transfer = null, OperationScope? Scope = null, Guid? TaskId = null, Guid? AttemptId = null,
    ArtifactTransfer? Artifact = null, Guid? SessionOwnerId = null, string? ExecutionBinding = null, Guid? PreviousRequestId = null,
    bool SingleDispatch = false);
public sealed record WorkResult(string Origin, string Output, string ErrorOutput = "", int? ExitCode = null,
    IReadOnlyDictionary<string, string>? Details = null);
public sealed record WorkRecord(WorkRequest Request, string State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    WorkResult? Result = null, string? Error = null, string? ErrorCode = null, WorkMetadata? Metadata = null, WorkProgress? Progress = null,
    DateTimeOffset? CancellationRequestedAt = null, bool DispatchBoundaryTracked = false,
    DateTimeOffset? CancellationConfirmedAt = null, DateTimeOffset? ApprovalStopRequestedAt = null,
    DateTimeOffset? ApprovalWaitingSince = null, DateTimeOffset? ApprovalExpiredAt = null,
    DateTimeOffset? SessionClosedAt = null, DateTimeOffset? TerminalRefusalSentAt = null, bool NativeTurnEnded = false,
    NativeAttempt[]? NativeAttempts = null, DateTimeOffset? TerminalEscapeSentAt = null,
    DateTimeOffset? ApprovalResumeVerifiedAt = null, NativeRetry? Retry = null, NativeReplyDispatch? ReplyDispatch = null,
    DateTimeOffset? ApprovalClosureReleasedAt = null, RequestAdministration? Administration = null,
    string? ReadRecoveryError = null, CancellationFollowUp? FollowUp = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMissingDeliveryReceipt =>
        NativeAttempts?.Any(attempt => attempt is { Target: not null, Delivery: null } && attempt.Dispatched != false) == true;
}
public sealed record CancellationFollowUp(Guid RequestId, Guid SenderId, string Text, string State = "pending", string? Diagnostic = null);

public sealed record NativeRetry(DateTimeOffset DueAt, string NativeGeneration, string DistributionGeneration, string WorkspaceIdentity);
public sealed record NativeReplyDispatch(string NativeGeneration, string DistributionGeneration, string WorkspaceIdentity);
public sealed class WorkDeferredException : Exception { }

public sealed record NativeAttempt(int Number, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt = null,
    bool? Dispatched = null, string? ErrorCode = null, DateTimeOffset? RetryAt = null, NativeReplyDispatch? Target = null,
    NativeDeliveryReceipt? Delivery = null);

public sealed record NativeDeliveryReceipt(Guid RequestId, Guid SessionId, int Attempt, string NativeGeneration,
    string? NativeConversationId, DateTimeOffset DeliveredAt, string Source);

public static class ApprovalExpiry
{
    public static TimeSpan WaitingLimit { get; } = TimeSpan.FromHours(2);
    public static DateTimeOffset StartedAt(WorkRecord record) => record.ApprovalWaitingSince ?? record.UpdatedAt;
}

/// <summary>Execution evidence is independent of a result received during an explicit stop.</summary>
public static class WorkExecution
{
    public const string RetryCancelled = "native_retry_cancelled";

    public static bool ApprovalStopPending(WorkRecord record) =>
        record.ApprovalStopRequestedAt is not null && record.CancellationConfirmedAt is null && record.ApprovalResumeVerifiedAt is null;

    public static bool MayContinue(WorkRecord record) =>
        record.ApprovalClosureReleasedAt is null && (ApprovalStopPending(record) ||
        record.CancellationConfirmedAt is null && record.ApprovalResumeVerifiedAt is null && record.State is not ("completed" or "failed"));

    public static bool NeedsApprovalObservation(WorkRecord record) =>
        record.ApprovalResumeVerifiedAt is null && record.CancellationConfirmedAt is null &&
        (record.State == "approval_expired" || record.TerminalRefusalSentAt is not null || record.TerminalEscapeSentAt is not null ||
            record is { FollowUp.State: "pending", CancellationRequestedAt: not null, SessionClosedAt: null });
}
public sealed record WorkProgress(long Bytes, long TotalBytes, string Phase, DateTimeOffset UpdatedAt);
public sealed record WorkEvent(Guid Id, Guid? RequestId, Guid? ProjectId, Guid? TaskId, Guid? AttemptId, Guid? SessionId,
    Guid? EndpointId, string State, DateTimeOffset OccurredAt, string? ErrorCode = null, ProjectIncident? Incident = null);
public sealed record ProjectIncident(string Operation, Guid CorrelationId, string Source, string Execution, string Recovery,
    AdmissionConflict? AdmissionConflict = null, string? Fact = null, string[]? BlockerCodes = null);
public sealed record WorkMetadata(string Label, string Context);
public sealed record RequestAdministration(long Revision, string Disposition, string? Label, string? Note,
    string? Status, Guid ActorId, DateTimeOffset UpdatedAt);
public sealed record RequestChange(long ExpectedRevision, string Action, string? Label = null, string? Note = null, string? Status = null);
public sealed record InboxMessage(Guid Id, string ProfileId, string Sender, string Recipient, string Text, Guid? InReplyTo, DateTimeOffset ReceivedAt, Guid? SessionId = null,
    Guid? ProjectId = null, Guid? SenderEndpointId = null, Guid? RecipientEndpointId = null, string? Channel = null, DateTimeOffset? ReadAt = null);
public sealed record WorkCapability(string ProfileId, bool Commands, bool Messages, bool Files = false);

public interface IWorkStore
{
    Task<WorkRecord?> FindAsync(Guid id, CancellationToken token);
    Task SaveAsync(WorkRecord record, CancellationToken token);
    Task<IReadOnlyList<WorkRecord>> ListAsync(CancellationToken token);
    Task RecoverAsync(CancellationToken token);
    Task RequestCancellationAsync(Guid id, CancellationToken token) => Task.CompletedTask;
    Task<IReadOnlyList<WorkRecord>> RetainedApprovalsAsync(Guid sessionId, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<WorkRecord>>([]);
    Task<bool> BeginApprovalStopAsync(Guid id, CancellationToken token) =>
        throw new RelayException("cancellation_unavailable", "This work store cannot retain a pending approval stop.", false);
    Task ClearApprovalStopAsync(Guid id, CancellationToken token) =>
        throw new RelayException("cancellation_unavailable", "This work store cannot clear a pending approval stop.", false);
    Task RecordApprovalSessionClosureAsync(Guid id, bool stopped, CancellationToken token) =>
        throw new RelayException("cancellation_unavailable", "This work store cannot retain the session closure.", false);
    Task RecordApprovalInterruptionAsync(Guid id, CancellationToken token) => Task.CompletedTask;
    Task RecordApprovalSignalAsync(Guid id, string action, CancellationToken token) => Task.CompletedTask;
    Task RecordDormantApprovalAsync(Guid id, CancellationToken token) => Task.CompletedTask;
    Task<bool> RecordApprovalClosureReleaseAsync(Guid id, CancellationToken token) => Task.FromResult(false);
    Task<bool> SessionHasDeferredWorkAsync(Guid id, CancellationToken token, bool includeReplies = false) => Task.FromResult(false);
    Task<IReadOnlyList<WorkRecord>> SessionOutstandingAsync(Guid id, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<WorkRecord>>([]);
    Task<IReadOnlyList<WorkRecord>> DueRetriesAsync(DateTimeOffset now, CancellationToken token) => Task.FromResult<IReadOnlyList<WorkRecord>>([]);
    Task<bool> ClaimRetryAsync(Guid id, DateTimeOffset now, CancellationToken token) => Task.FromResult(false);
    Task<WorkRecord> ChangeRequestAsync(Guid id, Guid actor, RequestChange change, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This work store cannot administer requests.", false);
    Task<bool> RequestCancellationWithFollowUpAsync(Guid id, Guid sender, string text, CancellationToken token) =>
        throw new RelayException("adapter_unavailable", "This work store cannot retain cancellation instructions.", false);
}

public interface IWorkExecutor
{
    Task<WorkResult> ExecuteAsync(WorkRequest request, CancellationToken token);
}

public interface IPreparedWork : IDisposable
{
    Task<WorkResult> ExecuteAsync(CancellationToken token);
}

public interface IWorkPreparation
{
    Task<IPreparedWork> PrepareAsync(WorkRequest request, CancellationToken token);
}

public interface IRetryPreparation
{
    Task<IPreparedWork> PrepareRetryAsync(WorkRecord record, CancellationToken token);
}

public sealed class WorkService : IAsyncDisposable
{
    private readonly IWorkStore store;
    private readonly IWorkExecutor executor;
    private readonly Func<IReadOnlyCollection<WorkCapability>> capabilities;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim admission = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> running = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Guid> activeProjects = new();
    private readonly Dictionary<string, CancellationTokenSource> cancellations = new();
    private readonly Dictionary<Guid, string> operationKeys = new();
    private sealed record Preparation(WorkRequest Request, string Key, TaskCompletionSource<WorkRecord> Completion);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Preparation> preparing = new();
    private readonly int maximumConcurrency;
    private int disposeState;
    public bool IsActive => !preparing.IsEmpty || running.Values.Any(task => !task.IsCompleted);
    public bool IsProjectActive(Guid projectId) => preparing.Values.Any(item => item.Request.Scope?.ProjectId == projectId) ||
        running.Any(item => !item.Value.IsCompleted && activeProjects.GetValueOrDefault(item.Key) == projectId);
    public bool IsSessionActive(Guid sessionId) => preparing.Values.Any(item => item.Request.SessionId == sessionId) ||
        running.TryGetValue("session:" + sessionId, out var task) && !task.IsCompleted;

    internal async Task<bool> HasUnsettledSessionWorkAsync(Guid id, CancellationToken token) =>
        IsSessionActive(id) || await store.SessionHasDeferredWorkAsync(id, token, includeReplies: true) ||
        (await RetainedApprovalsAsync(id, token)).Count != 0 || IsSessionActive(id);

    public WorkService(IWorkStore store, IWorkExecutor executor, Func<IReadOnlyCollection<WorkCapability>> capabilities, int maximumConcurrency = 4)
    {
        if (maximumConcurrency is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(maximumConcurrency));
        this.store = store; this.executor = executor; this.capabilities = capabilities; this.maximumConcurrency = maximumConcurrency;
    }

    public async Task<WorkRecord> SubmitAsync(WorkRequest request, CancellationToken token, WorkMetadata? metadata = null)
    {
        if (request.Id == Guid.Empty || string.IsNullOrWhiteSpace(request.ProfileId) || request.Text is null || request.Text.Length > 8000 ||
            request.Text.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')) ||
            request.Kind is not ("command" or "message" or "transfer") || (request.Kind == "message" && string.IsNullOrWhiteSpace(request.Text)) ||
            (request.Kind == "transfer" && (request.SessionId is null || (request.Transfer is null && request.Artifact is null))))
            throw new RelayException("invalid_work", "The operation, identifier or message is invalid.", effectsPossible: false);
        var capability = capabilities().SingleOrDefault(item => item.ProfileId == request.ProfileId);
        if (capability is null || !(request.Kind switch { "command" => capability.Commands, "message" => capability.Messages, _ => capability.Files }))
            throw new RelayException("capability_denied", "This profile does not permit the requested operation.");
        Preparation claim;
        var ownsClaim = false;
        await admission.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (stop.IsCancellationRequested) throw new RelayException("unavailable", "The relay is stopping.");
            var existing = await store.FindAsync(request.Id, token).ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.Request != request) throw new RelayException("id_conflict", "This identifier belongs to another operation.", false);
                return existing;
            }
            var key = request.SessionId is { } sessionId ? "session:" + sessionId :
                request is { Kind: "command", Scope: not null } ? "request:" + request.Id : "profile:" + request.ProfileId;
            if (preparing.TryGetValue(request.Id, out var inProgress))
            {
                if (inProgress.Request != request) throw new RelayException("id_conflict", "This identifier belongs to another operation.", false);
                claim = inProgress;
            }
            else
            {
                if (request.SessionId is { } targetSession)
                {
                    await DemandSessionResolvedAsync(targetSession, token);
                    if (await store.SessionHasDeferredWorkAsync(targetSession, token, includeReplies: request.Kind == "message"))
                        throw new RelayException("busy", "This session has a pending reply or scheduled retry.", false)
                        { Blockers = (await SessionBlockersAsync(targetSession, token)).ToArray() };
                }
                if (preparing.Values.Any(item => item.Key == key) || running.TryGetValue(key, out var active) && !active.IsCompleted)
                    throw new RelayException("busy", "This session already has an active operation.", false);
                if (preparing.Count + running.Values.Count(task => !task.IsCompleted) >= maximumConcurrency)
                    throw new RelayException("busy", "The configured host concurrency limit is reached.", false);
                claim = new(request, key, new(TaskCreationOptions.RunContinuationsAsynchronously));
                preparing[request.Id] = claim;
                ownsClaim = true;
            }
        }
        finally { admission.Release(); }
        if (!ownsClaim) return await claim.Completion.Task.WaitAsync(token).ConfigureAwait(false);

        IPreparedWork? prepared = null;
        using var preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, token);
        try
        {
            if (executor is IWorkPreparation port)
                prepared = await port.PrepareAsync(request, preparationCancellation.Token).ConfigureAwait(false);
            await admission.WaitAsync(preparationCancellation.Token).ConfigureAwait(false);
            try
            {
                preparationCancellation.Token.ThrowIfCancellationRequested();
                foreach (var completed in running.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
                {
                    running.TryRemove(completed, out _);
                    cancellations.Remove(completed, out var previous);
                    previous?.Dispose();
                    activeProjects.TryRemove(completed, out _);
                    foreach (var id in operationKeys.Where(pair => pair.Value == completed).Select(pair => pair.Key).ToArray()) operationKeys.Remove(id);
                }
                var record = new WorkRecord(request, "pending", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Metadata: metadata,
                    DispatchBoundaryTracked: true);
                await store.SaveAsync(record, CancellationToken.None).ConfigureAwait(false);
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                cancellations[claim.Key] = cancellation;
                operationKeys[request.Id] = claim.Key;
                activeProjects[claim.Key] = request.Scope?.ProjectId ?? Guid.Empty;
                var dispatch = prepared;
                running[claim.Key] = Task.Run(() => ExecuteAsync(record, cancellation.Token, dispatch));
                prepared = null;
                preparing.TryRemove(request.Id, out _);
                claim.Completion.SetResult(record);
            }
            finally { admission.Release(); }
        }
        catch (Exception error)
        {
            try { prepared?.Dispose(); }
            finally
            {
                preparing.TryRemove(request.Id, out _);
                claim.Completion.TrySetException(error);
            }
        }
        return await claim.Completion.Task.ConfigureAwait(false);
    }

    public async Task InterruptSessionAsync(Guid sessionId, CancellationToken token)
    {
        await admission.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var key = "session:" + sessionId;
            if (cancellations.TryGetValue(key, out var cancellation))
            {
                foreach (var id in operationKeys.Where(pair => pair.Value == key).Select(pair => pair.Key)) await store.RequestCancellationAsync(id, token);
                cancellation.Cancel();
            }
        }
        finally { admission.Release(); }
    }

    public async Task<bool> IsOperationActiveAsync(Guid id, CancellationToken token)
    {
        await admission.WaitAsync(token);
        try { return operationKeys.TryGetValue(id, out var key) && running.TryGetValue(key, out var task) && !task.IsCompleted; }
        finally { admission.Release(); }
    }

    internal async Task InterruptOperationAsync(Guid id, CancellationToken token)
    {
        await admission.WaitAsync(token);
        try
        {
            if (operationKeys.TryGetValue(id, out var key) && cancellations.TryGetValue(key, out var cancellation))
                cancellation.Cancel();
        }
        finally { admission.Release(); }
    }

    internal Task<WorkRecord> ChangeRequestAsync(Guid id, Guid actor, RequestChange change, CancellationToken token) =>
        store.ChangeRequestAsync(id, actor, change, token);

    public Task<IReadOnlyList<WorkRecord>> RetainedApprovalsAsync(Guid sessionId, CancellationToken token) =>
        store.RetainedApprovalsAsync(sessionId, token);
    internal Task RecordDormantApprovalAsync(Guid id, CancellationToken token) => store.RecordDormantApprovalAsync(id, token);

    public async Task ResumeDueRetriesAsync(DateTimeOffset now, CancellationToken token)
    {
        if (executor is not IRetryPreparation) return;
        foreach (var record in await store.DueRetriesAsync(now, token))
        {
            if (record.Request.SessionId is not { } sessionId) continue;
            var key = "session:" + sessionId;
            await admission.WaitAsync(token);
            try
            {
                if (stop.IsCancellationRequested || preparing.Count + running.Values.Count(task => !task.IsCompleted) >= maximumConcurrency) return;
                if (preparing.Values.Any(item => item.Key == key) || running.TryGetValue(key, out var active) && !active.IsCompleted) continue;
                if (!await store.ClaimRetryAsync(record.Request.Id, now, token)) continue;
                if (cancellations.Remove(key, out var previous)) previous.Dispose();
                foreach (var id in operationKeys.Where(pair => pair.Value == key).Select(pair => pair.Key).ToArray()) operationKeys.Remove(id);
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                cancellations[key] = cancellation;
                operationKeys[record.Request.Id] = key;
                activeProjects[key] = record.Request.Scope?.ProjectId ?? Guid.Empty;
                running[key] = Task.Run(() => ExecuteAsync(record, cancellation.Token, null, retry: true));
            }
            finally { admission.Release(); }
        }
    }

    internal async Task DemandSessionResolvedAsync(Guid sessionId, CancellationToken token, OperationScope? expectedScope = null)
    {
        var approvals = await RetainedApprovalsAsync(sessionId, token);
        var blocking = approvals.Where(item => expectedScope is null || item.Request.Scope is { } scope &&
            (scope with { SenderId = item.Request.SessionOwnerId ?? scope.SenderId }) == expectedScope).ToArray();
        if (blocking.Length != 0)
            throw new RelayException("session_awaiting_approval", "Resolve the retained session conditions before reusing it.", false)
            { Blockers = ApprovalBlockers(sessionId, blocking).ToArray() };
    }

    internal async Task<IReadOnlyList<SessionBlocker>> SessionBlockersAsync(Guid id, CancellationToken token)
    {
        var approvals = await RetainedApprovalsAsync(id, token);
        var outstanding = await store.SessionOutstandingAsync(id, token);
        var blockers = ApprovalBlockers(id, approvals).ToList();
        foreach (var record in outstanding.Where(item => !approvals.Any(approval => approval.Request.Id == item.Request.Id)))
            blockers.Add(new(record.State == "unknown" ? "delivery_unconfirmed" : "session_work_outstanding", id, record.Request.Id,
                "request_journal", record.UpdatedAt, "The session still has a retained request.", "A final result or a confirmed end to the native attempt.",
                "get_result", RelayCapabilities.ReadHistory, "authorized project participant", record.State,
                record.State == "unknown" ? "open_session" : null));
        if (blockers.Count == 0 && IsSessionActive(id))
            blockers.Add(new("session_busy", id, null, "relay_runtime", DateTimeOffset.UtcNow, "Session work is active.",
                "Completion of the active work.", "get_session"));
        return blockers;
    }

    private static IEnumerable<SessionBlocker> ApprovalBlockers(Guid id, IEnumerable<WorkRecord> records)
    {
        foreach (var record in records)
        {
            if (record.State == "awaiting_approval")
                yield return new("approval_pending", id, record.Request.Id, "request_journal", record.ApprovalWaitingSince ?? record.UpdatedAt,
                    "The request is waiting for approval.", "A decision on the current native prompt.",
                    "read_session_terminal", RelayCapabilities.DecideApproval, "participant with approval authority", record.State);
            if (record.State == "approval_expired")
                yield return new("approval_expired", id, record.Request.Id, "request_journal", record.ApprovalExpiredAt ?? record.UpdatedAt,
                    "The approval expired with native continuation unresolved.", "Proof that the original prompt or process no longer owns execution.",
                    "reopen_session", RelayCapabilities.ManageSession, "session owner or explicitly mandated participant", record.State);
            if (record.State is not ("awaiting_approval" or "approval_expired") || record.ApprovalStopRequestedAt is not null ||
                record.CancellationRequestedAt is not null || record.SessionClosedAt is not null)
                yield return new("stop_unconfirmed", id, record.Request.Id, "request_journal", record.SessionClosedAt ?? record.ApprovalStopRequestedAt ?? record.UpdatedAt,
                    "A stop or closure lacks confirmation.", "Proof that the targeted native execution and its processes are gone.",
                    record.SessionClosedAt is not null ? "reopen_session" : "close_session", RelayCapabilities.ManageSession,
                    "session owner or explicitly mandated participant; targeted closure also supports project request management", record.State);
        }
    }

    public async Task<WorkRecord> RequestCancellationAsync(Guid id, CancellationToken token, Guid? sender = null, string? text = null)
    {
        var first = text is null || await store.RequestCancellationWithFollowUpAsync(id, sender!.Value, text, token);
        if (text is null) await store.RequestCancellationAsync(id, token);
        var record = await ReadAsync(id, token);
        if (!first) return record;
        if (record is { ErrorCode: WorkExecution.RetryCancelled, CancellationRequestedAt: not null }) return record;
        if (record.State is "completed" or "failed" or "approval_expired" || record.CancellationConfirmedAt is not null)
            throw new RelayException("operation_already_finished", "The operation is already finished and cannot be cancelled.", false);
        var cancellable = record.State is "pending" or "running" or "awaiting_approval" or "awaiting_reply" ||
            record is { State: "unknown", ReplyDispatch: not null };
        if (!cancellable || record.CancellationRequestedAt is null)
            throw new RelayException("cancellation_unavailable", "This operation has no confirmed cancellable activity. Inspect the retained result.", false);
        return record;
    }

    public Task<bool> BeginApprovalStopAsync(Guid id, CancellationToken token) => store.BeginApprovalStopAsync(id, token);
    public Task ClearApprovalStopAsync(Guid id, CancellationToken token) => store.ClearApprovalStopAsync(id, token);
    public Task RecordApprovalSessionClosureAsync(Guid id, bool stopped, CancellationToken token) =>
        store.RecordApprovalSessionClosureAsync(id, stopped, token);
    internal Task<bool> RecordApprovalClosureReleaseAsync(Guid id, CancellationToken token) =>
        store.RecordApprovalClosureReleaseAsync(id, token);
    internal Task RecordApprovalSignalAsync(Guid id, string action, CancellationToken token) => store.RecordApprovalSignalAsync(id, action, token);

    internal async Task RecordTerminalInterruptionAsync(Guid sessionId, bool cancelActive, CancellationToken token)
    {
        if (cancelActive)
        {
            await InterruptSessionAsync(sessionId, token);
            // The worker may be persisting approval_required at the same time the key is sent.
            if (running.TryGetValue("session:" + sessionId, out var interrupted))
                await interrupted.WaitAsync(token);
        }
        foreach (var approval in await RetainedApprovalsAsync(sessionId, token))
            await store.RecordApprovalInterruptionAsync(approval.Request.Id, token);
    }

    private async Task ExecuteAsync(WorkRecord record, CancellationToken token, IPreparedWork? prepared, bool retry = false)
    {
        try
        {
            using var reservation = retry ? await ((IRetryPreparation)executor).PrepareRetryAsync(record, token) : prepared;
            if (token.IsCancellationRequested)
                throw new RelayException("cancelled_before_dispatch", "The request was cancelled before dispatch.", false);
            if (!retry)
                await store.SaveAsync(record with { State = "running", UpdatedAt = DateTimeOffset.UtcNow }, CancellationToken.None).ConfigureAwait(false);
            if ((await store.FindAsync(record.Request.Id, token))?.Administration?.Disposition is "disabled" or "deleted")
                throw new RelayException("request_disabled_before_dispatch", "The request was disabled or deleted before dispatch.", false);
            var result = reservation is null ? await executor.ExecuteAsync(record.Request, token).ConfigureAwait(false) :
                await reservation.ExecuteAsync(token).ConfigureAwait(false);
            await store.SaveAsync(record with { State = result.ExitCode is not (null or 0) ? "failed" : "completed", Result = result,
                Retry = null, Error = null, ErrorCode = null,
                UpdatedAt = DateTimeOffset.UtcNow }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (WorkDeferredException) { /* The store already retained the next native attempt. */ }
        catch (Exception error)
        {
            var state = error is RelayException { EffectsPossible: true } ? "unknown" : error is RelayException { Code: "approval_required" } ? "awaiting_approval" :
                error is RelayException { EffectsPossible: false } ? "failed" :
                error is RelayException { Code: "unavailable" or "command_denied" or "authentication_required" or "agent_authentication_required" or "credential_reference_unavailable" or "capability_denied" or "invalid_path" or "destination_exists" or "busy" } ? "failed" : "unknown";
            var observedAt = DateTimeOffset.UtcNow;
            await store.SaveAsync(record with { State = state, Retry = null, Error = error.Message,
                ErrorCode = error is RelayException relay ? relay.Code : error is TimeoutException ? "timeout" : "execution_unknown",
                UpdatedAt = observedAt, ApprovalWaitingSince = state == "awaiting_approval" ? observedAt : null,
                NativeTurnEnded = error is RelayException { NativeTurnEnded: true } }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<WorkRecord> ReadAsync(Guid id, CancellationToken token) =>
        await store.FindAsync(id, token).ConfigureAwait(false) ?? throw new RelayException("not_found", "Unknown operation.");
    public Task<IReadOnlyList<WorkRecord>> ListAsync(CancellationToken token) => store.ListAsync(token);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeState, 1) != 0) return;
        stop.Cancel();
        await admission.WaitAsync().ConfigureAwait(false);
        var admissions = preparing.Values.Select(item => item.Completion.Task).ToArray();
        var pending = running.Values.ToArray();
        admission.Release();
        foreach (var task in admissions)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception) { /* The submission already reports its own failure. */ }
        }
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        finally { foreach (var cancellation in cancellations.Values) cancellation.Dispose(); stop.Dispose(); admission.Dispose(); }
    }
}
