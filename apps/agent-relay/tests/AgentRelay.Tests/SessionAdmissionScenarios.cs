using AgentRelay.Core;
using AgentRelay.Infrastructure;
using System.Text.Json;

internal static class SessionAdmissionScenarios
{
    public static async Task Run(string data)
    {
        var token = CancellationToken.None;
        var project = Guid.NewGuid();
        var owner = new RelayEndpoint(Guid.NewGuid(), "Owner", "local-files", "local");
        var receiver = new RelayEndpoint(Guid.NewGuid(), "Codex", "wsl-agent", "codex");
        var folder = new RelayWorkspace(Guid.NewGuid(), receiver.Id, "Folder", "/fixture");
        var scope = new OperationScope(project, owner.Id, receiver.Id, folder.Id);
        var session = Guid.NewGuid();
        var caller = new CallerIdentity(owner.Id, [project]);
        var grants = new[] { RelayCapabilities.ReadHistory, RelayCapabilities.ManageSession, RelayCapabilities.SendMessage, RelayCapabilities.ReceiveMessage, RelayCapabilities.ReadFile };
        var configuration = new Configuration(new(1, [new(project, "Project")], [owner, receiver], [folder],
            [new(project, owner.Id, "main", grants, [new(folder.Id, true)]),
             new(project, receiver.Id, "secondary", [RelayCapabilities.ReceiveMessage], [])]));
        var policy = new ProjectPolicy(configuration);
        var now = DateTimeOffset.UtcNow;
        var database = new RelayDatabase(data);
        var store = new SqliteWorkStore(database);
        var adapter = new Adapter(new(session, "Retained", scope, "ready", NativeConversationId: Guid.NewGuid().ToString("D"),
            Activity: new(session, "waiting_for_input", now)));
        await using var work = new WorkService(store, adapter, () => [new(receiver.Id.ToString("D"), true, true)]);
        var journal = new ProjectJournal(database);
        var app = new RelayApplication(policy, work, adapter, journal);
        WorkRequest Request() => new(Guid.NewGuid(), "fixture", "message", "Fixture", SessionId: session, Scope: scope);
        var pending = new WorkRecord(Request(), "awaiting_approval", now, now, ApprovalWaitingSince: now);
        await store.SaveAsync(pending, token);
        var approvalError = await Refusal(() => app.ControlSessionAsync(caller, session, "start", token));
        Check(approvalError.Code == "session_awaiting_approval" &&
            approvalError.Blockers is [{ Code: "approval_pending", RequestId: { } blocked }] && blocked == pending.Request.Id,
            "pending approval has a specific condition");
        var wire = JsonSerializer.SerializeToElement(McpErrors.Result(approvalError), RelayJson.Options);
        Check(wire.GetProperty("structuredContent").GetProperty("error").GetProperty("blockers")[0].GetProperty("requestId").GetGuid() == pending.Request.Id,
            "MCP error retains request identity");
        Check(await app.SessionAsync(caller, session, token) is { Activity.State: "waiting_for_input", Admission.State: "blocked" },
            "terminal activity and admission are independent");

        var reader = new CallerIdentity(receiver.Id, [project]);
        Check((await Refusal(() => app.SessionAsync(reader, session, token))).Code == "capability_denied", "no mandate grants no read");
        var membership = configuration.Value.Memberships[1];
        configuration.Value.Memberships[1] = membership with
        {
            SessionMandates = [new(session, owner.Id, [RelayCapabilities.ReadHistory])]
        };
        Check((await app.SessionAsync(reader, session, token)).Id == session, "read mandate permits exact session inspection");
        Check((await app.SessionsAsync(reader, new(project, SessionId: session), token)).Items.Single().Id == session,
            "read mandate permits the filtered session list");
        Check((await Refusal(() => app.SessionsAsync(reader, new(project), token))).Code == "capability_denied", "cannot list the project");
        Check((await Refusal(() => app.ResultsAsync(reader, new(project, SessionId: session), token))).Code == "capability_denied",
            "a session read mandate cannot read request history");
        Check((await Refusal(() => app.ControlSessionAsync(reader, session, "close", token))).Code == "capability_denied",
            "a session read mandate cannot control the session");
        Check((await Refusal(() => app.SessionAsync(new CallerIdentity(receiver.Id, []), session, token))).Code == "capability_denied",
            "a mandate cannot widen the connection project scope");
        configuration.Value.Memberships[1] = membership;
        Check((await Refusal(() => app.SessionAsync(reader, session, token))).Code == "capability_denied", "removal revokes the read immediately");

        await store.SaveAsync(pending with { State = "approval_expired", ApprovalExpiredAt = now.AddSeconds(1) }, token);
        var expiryError = await Refusal(() => app.ControlSessionAsync(caller, session, "start", token));
        Check(expiryError.Blockers is [{ Code: "approval_expired" }], "expiry differs from pending approval");
        Check((await app.ControlSessionAsync(caller, session, "reopen", token)).Admission?.State == "ready",
            "verified expiry reopens and reports readiness");
        Check((await store.FindAsync(pending.Request.Id, token))?.State == "approval_expired", "expiry history survived");

        var stop = new WorkRecord(Request(), "failed", now, now, ApprovalStopRequestedAt: now, SessionClosedAt: now);
        await store.SaveAsync(stop, token);
        var sessions = new SqliteDocuments<RelaySession>(database, "sessions");
        var profile = new WslProfile("fixture", "Fixture", "test", "test", "/fixture", "codex", []);
        await sessions.SaveAsync(session, new(session, "Retained", profile.Id, profile, profile.Root, "closed", now, now,
            RetiredForCancellationId: stop.Request.Id), token);
        adapter.Snapshot = adapter.Snapshot with { State = "closed" };
        var stopError = await Refusal(() => app.ControlSessionAsync(caller, session, "start", token));
        Check(stopError.Blockers is [{ Code: "stop_unconfirmed", RequestId: { } stopped }] && stopped == stop.Request.Id,
            "unconfirmed closure identifies its own request");
        Check((await app.ControlSessionAsync(caller, session, "reopen", token)).Admission?.State == "ready",
            "verified closure resumes the same session");
        adapter.Snapshot = adapter.Snapshot with { State = "closed" };
        Check((await app.SessionAsync(caller, session, token)).Admission?.State == "blocked", "a closed retained session cannot accept work");
        Check((await app.ControlSessionAsync(caller, session, "reopen", token)).Admission?.State == "ready", "explicitly reopen a retained session");

        var delivery = new WorkRecord(Request(), "running", now, now);
        await store.SaveAsync(delivery, token);
        Check(await store.BeginNativeAttemptAsync(delivery.Request.Id, 1, token, new("generation", "distro", "folder")),
            "a receipt target is retained before input");
        await store.RecoverAsync(token);
        var before = (await store.FindAsync(delivery.Request.Id, token))!;
        Check(before.State == "unknown" && DeliveryProgress.From(before)?.State == "unconfirmed", "interrupted input stays uncertain");
        var receipt = new NativeDeliveryReceipt(delivery.Request.Id, session, 1, "generation", adapter.Snapshot.NativeConversationId,
            now.AddSeconds(2), "terminal_input");
        Check((await Refusal(() => store.RecordDeliveryAsync(delivery.Request.Id, receipt with { NativeGeneration = "foreign" }, token))).Code ==
            "delivery_receipt_mismatch", "unmatched receipt is refused");
        Check(await store.RecordDeliveryAsync(delivery.Request.Id, receipt, token), "late receipt persisted");
        Check(!await store.RecordDeliveryAsync(delivery.Request.Id, receipt, token), "the same receipt is idempotent");
        var after = (await new SqliteWorkStore(new RelayDatabase(data)).FindAsync(delivery.Request.Id, token))!;
        Check(after.State == "unknown" && DeliveryProgress.From(after) is { State: "delivered", AgentAcknowledged: false },
            "mechanical receipt does not fabricate an agent reply");

        async Task ConcurrentSend(Func<Task> inspect, Func<Task> entered, Action release)
        {
            var inspection = inspect();
            try
            {
                await entered().WaitAsync(TimeSpan.FromSeconds(5));
                var id = Guid.NewGuid();
                var accepted = await app.MessageAsync(caller, adapter.Snapshot.Id, id, "Fixture message", null, token);
                Check(accepted.Request.Id == id && await store.FindAsync(id, token) is not null,
                    "a concurrent consultation must not refuse a new send");
            }
            finally { release(); await inspection; }
        }
        adapter.Snapshot = adapter.Snapshot with { Id = Guid.NewGuid() };
        adapter.Inspection = new();
        await ConcurrentSend(() => app.SessionAsync(caller, adapter.Snapshot.Id, token), () => adapter.Inspection.Entered.Task,
            () => adapter.Inspection.Released.TrySetResult());
        adapter.Snapshot = adapter.Snapshot with { Id = Guid.NewGuid() };
        adapter.Inbox = new();
        await ConcurrentSend(() => app.InboxAsync(caller, new(project), token), () => adapter.Inbox.Entered.Task,
            () => adapter.Inbox.Released.TrySetResult());

        new ProjectSettingsStore(data).Save(configuration.Value);
        await using (var coordinator = new ProjectCoordinator(data))
        {
            var actor = new AuthenticatedConnection(caller, false);
            var actionId = Guid.NewGuid(); var holder = Guid.NewGuid(); var unregistered = Guid.NewGuid();
            RelayException error;
            using (coordinator.Application.Admission.Identify("configure_projects", holder))
            using (coordinator.Application.Admission.Configure())
                error = await Refusal(() => coordinator.DispatchAsync(actor, new("execute_command", ProjectId: project,
                    EndpointId: receiver.Id, WorkspaceId: folder.Id, RequestId: unregistered, CorrelationId: actionId), token));
            Check(error is { Code: "busy", EffectsPossible: false, IncidentRecorded: true,
                AdmissionConflict: { Holder.Operation: "configure_projects", RetryAfterMilliseconds: > 0 } } &&
                error.AdmissionConflict.Holder.CorrelationId == holder, "a real mutation retains the blocking operation and recovery delay");
            Check(await store.FindAsync(unregistered, token) is null, "refusal occurs before request creation");
            var found = (await coordinator.DispatchAsync(actor, new("list_events", Query: new(project, Search: actionId.ToString("D"))), token)).Events;
            Check(found?.Items.Single() is { State: "refused", Incident.Execution: "not_started" } item &&
                item.Id == error.IncidentId && item.RequestId == unregistered, "the refusal is searchable without a created request");
            Check((await Refusal(() => coordinator.DispatchAsync(new AuthenticatedConnection(new CallerIdentity(owner.Id, []), false),
                new("list_events", Query: new(project)), token))).Code == "capability_denied", "incident history is project-scoped");
        }
        Console.WriteLine("PROJECT_ADMISSION_INCIDENTS=PASS (session reads, inbox reads, configuration exclusion, correlated incident, project scope)");
        Console.WriteLine("SESSION_ADMISSION_DELIVERY=PASS (pending, expired, unconfirmed stop, retained closure, interrupted delivery, late receipt)");
    }

    private static void Check(bool condition, string requirement)
    {
        if (!condition) throw new InvalidOperationException(requirement);
    }

    private static async Task<RelayException> Refusal(Func<Task> action)
    {
        try { await action(); }
        catch (RelayException error) { return error; }
        throw new InvalidOperationException("Expected a refusal.");
    }

    private sealed record Configuration(ProjectConfiguration Value) : IProjectConfigurationStore
    {
        public ProjectConfiguration Load() => Value;
    }

    private sealed class Adapter(SessionSnapshot initial) : IRelaySessions, IWorkExecutor
    {
        public SessionSnapshot Snapshot { get; set; } = initial;
        public Hold? Inspection { get; set; }
        public Hold? Inbox { get; set; }
        public Task<SessionSnapshot> GetAsync(Guid id, CancellationToken token) => Task.FromResult(Snapshot);
        public async Task<SessionSnapshot> InspectAsync(Guid id, CancellationToken token)
        { if (Inspection is { } hold) await hold.WaitAsync(token); return Snapshot; }
        public Task<SessionSnapshot> ReopenPinnedAsync(Guid id, CancellationToken token) => ControlAsync(id, "reopen", token);
        public Task<bool> VerifyDormantApprovalAsync(WorkRequest request, CancellationToken token) => Task.FromResult(true);
        public Task VerifyClosedApprovalAsync(WorkRequest request, CancellationToken token) => Task.CompletedTask;
        public Task<SessionSnapshot> ControlAsync(Guid id, string action, CancellationToken token)
        {
            Snapshot = Snapshot with { State = "ready" };
            return Task.FromResult(Snapshot);
        }
        public Task<SessionSnapshot> OpenAsync(SessionDefinition definition, CancellationToken token) => throw new NotSupportedException();
        public Task<ReadPage<SessionSnapshot>> ListAsync(ReadQuery query, Guid ownerId, CancellationToken token) =>
            Task.FromResult(new ReadPage<SessionSnapshot>(query.SessionId == Snapshot.Id ? [Snapshot] : [], null, false));
        public async Task<IReadOnlyList<string>> RefreshMessagesAsync(Guid projectId, Guid recipientId, Guid? sessionId, CancellationToken token)
        { if (Inbox is { } hold) await hold.WaitAsync(token); return []; }
        public Task<WorkResult> ExecuteAsync(WorkRequest request, CancellationToken token) => Task.FromResult(new WorkResult("fixture", "done"));
    }

    private sealed class Hold
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task WaitAsync(CancellationToken token) { Entered.TrySetResult(); await Released.Task.WaitAsync(token); }
    }
}
