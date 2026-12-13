using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentRelay.Core;
using AgentRelay.Infrastructure;
using AgentRelay.Protocol;

internal static class ResultPaginationScenarios
{
    internal static async Task RunAsync(string data)
    {
        if (Directory.Exists(data)) throw new IOException("Use a fresh qualification directory.");
        var project = Guid.NewGuid();
        var otherProject = Guid.NewGuid();
        var reader = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var otherBinding = Guid.NewGuid();
        var session = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var scope = new OperationScope(project, reader, agent, workspace);
        var endpoint = new RelayEndpoint(agent, "Fixture agent", "local-files", "fixture");
        var workDirectory = new RelayWorkspace(workspace, agent, "Fixture workspace", data);
        var membership = new ProjectMembership(project, reader, "main", [RelayCapabilities.ReadHistory], []);
        var config = new ProjectConfiguration(1, [new(project, "Fixture"), new(otherProject, "Other fixture")],
            [new(reader, "Fixture reader", "local-files", "fixture"), endpoint], [workDirectory],
            [membership, new(otherProject, reader, "main", [RelayCapabilities.ReadHistory], [])]);
        var projects = new ProjectSettingsStore(data);
        projects.Save(config);
        var token = CancellationToken.None;
        var bindings = new ConnectionStore(data);
        await bindings.CreateAsync(binding, reader, [project, otherProject], false, token);
        await bindings.CreateAsync(otherBinding, reader, [project], false, token);
        var database = new RelayDatabase(data);
        var store = new SqliteWorkStore(database);
        var journal = new ProjectJournal(database);
        var now = DateTimeOffset.UtcNow;
        var records = Enumerable.Range(0, 3_071).Select(i => new WorkRecord(
            new(Guid.NewGuid(), agent.ToString("D"), "message", "Fixture " + i, SessionId: session, Scope: scope),
            i == 1 ? "awaiting_reply" : "completed", now, now,
            i == 1 ? null : new(agent.ToString("D"), "original " + i))).ToArray();
        using (var sql = database.Open())
        using (var tx = sql.BeginTransaction())
        using (var command = sql.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "INSERT INTO work(id,payload) VALUES ($id,$payload)";
            var recordId = command.Parameters.AddWithValue("$id", "");
            var payload = command.Parameters.AddWithValue("$payload", "");
            foreach (var record in records)
            {
                recordId.Value = record.Request.Id.ToString("D");
                payload.Value = RelayJson.Serialize(record);
                await command.ExecuteNonQueryAsync(token);
            }
            tx.Commit();
        }

        var errors = new ConcurrentQueue<Exception>();
        await using var host = RelayRuntime.Start(data, errors.Enqueue);
        async Task<JsonElement> Invoke(Guid connectionId, int revision, object arguments)
        {
            var envelope = JsonSerializer.SerializeToElement(new
            {
                name = "invoke_operation",
                arguments = new { call_id = Guid.NewGuid(), operation_id = "list_results", revision, arguments },
                _meta = new { agentRelayWireHash = McpStableProtocol.WireHash }
            }, RelayJson.Options);
            var result = await McpFacade.CallAsync(new(data, connectionId), data, connectionId, envelope, null, true);
            return JsonSerializer.SerializeToElement(result, RelayJson.Options).GetProperty("structuredContent");
        }
        Task<JsonElement> Begin(string? search = null) => search is null
            ? Invoke(binding, 3, new { project_id = project, consistent = true, limit = 100 })
            : Invoke(binding, 3, new { project_id = project, consistent = true, search, limit = 100 });
        Task<JsonElement> Next(Guid id, long? cursor = null, string? search = null)
        {
            var args = new Dictionary<string, object> { ["project_id"] = project, ["snapshot_token"] = id, ["limit"] = 100 };
            if (cursor is { } position) args["cursor"] = position;
            if (search is not null) args["search"] = search;
            return Invoke(binding, 3, args);
        }
        static JsonElement Read(JsonElement reply)
        {
            Check(!reply.TryGetProperty("error", out _), reply.GetRawText());
            return reply.GetProperty("operations");
        }
        static string? Error(JsonElement reply) => reply.TryGetProperty("error", out var value) ? value.GetProperty("code").GetString() : null;
        static JsonElement Snapshot(JsonElement page) => page.GetProperty("snapshot");
        static long Revision(JsonElement page) => Snapshot(page).GetProperty("currentRevision").GetInt64();
        static Guid Token(JsonElement page) => Snapshot(page).GetProperty("token").GetGuid();
        static long? Cursor(JsonElement page) => page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null :
            page.GetProperty("nextCursor").GetInt64();

        foreach (var version in new[] { 1, 2 })
            Check(!Read(await Invoke(binding, version, new { project_id = project })).TryGetProperty("snapshot", out _),
                "Existing revisions still return live pages without snapshot metadata.");
        var watch = Stopwatch.StartNew();
        var first = Read(await Begin());
        var id = Token(first);
        var originalRevision = Revision(first);
        var next = Cursor(first)!.Value;
        Check(first.GetProperty("items").GetArrayLength() == 100, "The first page uses the requested page size.");
        Check(Error(await Invoke(otherBinding, 3, new { project_id = project, snapshot_token = id })) == "results_snapshot_expired",
            "A different permitted connection cannot read the token.");
        Check(Error(await Invoke(binding, 3, new { project_id = otherProject, snapshot_token = id })) == "results_snapshot_expired",
            "A different permitted project cannot read the token.");
        Check(Error(await Next(id, next, "changed filter")) == "results_snapshot_query_changed", "Changed filters are rejected.");

        var technical = new SettingsStore(data);
        var bridge = new WslBridge();
        var sessions = new SessionService(data, technical, new AgentControl(technical, bridge), bridge);
        var inbox = new ScopedInbox(sessions, bridge, store, journal, new(database, "cursors"), new(projects, sessions));
        var profile = new WslProfile("fixture", "Fixture", "Unused", "fixture", "unused", "codex", []);
        var retained = new RelaySession(session, "Fixture", profile.Id, profile, profile.Root, "ready", now, now,
            Definition: new(session, "Fixture", scope, endpoint, workDirectory, false));
        JsonElement Import(params InboxMessage[] messages) => JsonSerializer.SerializeToElement(new { messages }, RelayJson.Options);

        await inbox.ImportAsync(retained, Import(), token);
        await journal.RecordIncidentAsync(new(Guid.NewGuid(), null, project, null, null, session, reader, "alert", now,
            "inbox_import_warning"), token);
        Check(Revision(Read(await Next(id, next))) == originalRevision, "Warning-only import does not change result revision.");
        using (var sql = database.Open())
        using (var noChange = sql.CreateCommand())
        {
            noChange.CommandText = "UPDATE work SET payload=payload WHERE id=$id";
            noChange.Parameters.AddWithValue("$id", records[0].Request.Id.ToString("D"));
            Check(await noChange.ExecuteNonQueryAsync(token) == 1, "The fixture executed one identical write.");
        }
        Check(Revision(Read(await Next(id, next))) == originalRevision, "Identical writes preserve the revision.");
        var external = new WorkRecord(new(Guid.NewGuid(), agent.ToString("D"), "message", Scope: scope with { ProjectId = otherProject }),
            "completed", now, now);
        await store.SaveAsync(external, token);
        Check(Revision(Read(await Next(id, next))) == originalRevision, "Foreign project writes do not change the result revision.");
        var edited = await store.ChangeRequestAsync(records[0].Request.Id, reader,
            new(0, "edit", Label: "modified without state change"), token);
        Check(edited.State == records[0].State, "Editing a completed request preserves its execution state.");
        Check(Revision(Read(await Next(id, next))) == originalRevision + 1, "Same-state mutation increments the revision.");
        await inbox.ImportAsync(retained, Import(new InboxMessage(Guid.NewGuid(), profile.Id, "Agent", "Reader", "real fixture reply",
            records[1].Request.Id, now, session, project, agent, reader)), token);
        Check(Revision(Read(await Next(id, next))) == originalRevision + 2, "A correlated imported result also increments the revision.");
        Check((await store.FindAsync(records[1].Request.Id, token))?.Result?.Output == "real fixture reply", "The receipt reached the work record.");
        var inserted = external with { Request = external.Request with { Id = Guid.NewGuid(), Scope = scope } };
        await store.SaveAsync(inserted, token);
        Check(Revision(Read(await Next(id, next))) == originalRevision + 3, "Insertion advances the project result revision.");
        using (var sql = database.Open())
        using (var delete = sql.CreateCommand())
        {
            delete.CommandText = "DELETE FROM work WHERE id=$id";
            delete.Parameters.AddWithValue("$id", inserted.Request.Id.ToString("D"));
            Check(await delete.ExecuteNonQueryAsync(token) == 1, "The fixture removed one result.");
        }
        Check(Revision(Read(await Next(id, next))) == originalRevision + 4, "Deletion advances the project result revision.");

        var collected = new List<Guid>();
        var pages = 0;
        long responseBytes = 0;
        var current = first;
        while (true)
        {
            pages++;
            responseBytes += Encoding.UTF8.GetByteCount(current.GetRawText());
            foreach (var item in current.GetProperty("items").EnumerateArray())
            {
                var requestId = item.GetProperty("request").GetProperty("id").GetGuid();
                collected.Add(requestId);
                if (requestId == records[0].Request.Id) Check(item.GetProperty("administration").ValueKind == JsonValueKind.Null &&
                    item.GetProperty("result").GetProperty("output").GetString() == "original 0",
                    "The snapshot retained the previous result.");
                if (requestId == records[1].Request.Id) Check(item.GetProperty("state").GetString() == "awaiting_reply",
                    "The snapshot retained the state before import.");
            }
            if (Cursor(current) is not { } cursor) break;
            current = Read(await Next(id, cursor));
            Check(Snapshot(current).GetProperty("changedSinceCapture").GetBoolean(), "The client can tell that work changed.");
        }
        Check(collected.SequenceEqual(records.Reverse().Select(record => record.Request.Id)), "All previews occur once in captured order.");
        var seconds = watch.Elapsed.TotalSeconds;
        var released = Read(await Invoke(binding, 3, new { project_id = project, snapshot_token = id, release_snapshot = true }));
        Check(Snapshot(released).GetProperty("released").GetBoolean() && Error(await Next(id)) == "results_snapshot_expired",
            "Explicit release invalidates the token.");

        var rightsToken = Token(Read(await Begin("Fixture 0")));
        projects.Save(config with { Memberships = [membership with { Capabilities = [] }, config.Memberships[1]] });
        Check(Error(await Next(rightsToken, search: "Fixture 0")) == "capability_denied", "A revoked reader cannot see another page.");
        projects.Save(config);
        Check(Error(await Next(rightsToken, search: "Fixture 0")) == "results_snapshot_access_changed",
            "Restoring the same grant cannot restore the old capability snapshot.");
        var clock = new TestClock(now);
        var ownedJournal = new ProjectJournal(database, clock);
        var access = new ResultsReadAccess(binding, reader, "test policy");
        var timedQuery = new ReadQuery(project, Search: "Fixture 0", Consistent: true);
        var timed = await ownedJournal.SnapshotOperationsAsync(timedQuery, access, token);
        clock.Now += TimeSpan.FromMinutes(10);
        try
        {
            await ownedJournal.SnapshotOperationsAsync(timedQuery with { SnapshotToken = timed.Snapshot!.Token }, access, token);
            throw new InvalidOperationException("The expired snapshot was accepted.");
        }
        catch (RelayException error) when (error.Code == "results_snapshot_expired") { }

        Check(errors.IsEmpty, string.Join("\n", errors.Select(error => error.ToString())));
        var proof = new { passed = true, results = collected.Count, pages, responseBytes, seconds, modelCalls = 0, wslCalls = 0 };
        await File.WriteAllTextAsync(Path.Combine(data, "result-pagination-proof.json"), RelayJson.Serialize(proof), token);
        Console.WriteLine(RelayJson.Serialize(proof));
    }

    private static void Check(bool success, string details)
    {
        if (!success) throw new InvalidOperationException(details);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
