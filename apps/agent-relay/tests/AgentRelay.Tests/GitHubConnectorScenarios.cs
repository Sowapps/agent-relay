using System.Net;
using System.Text;
using System.Text.Json;
using AgentRelay.Core;
using AgentRelay.Infrastructure;

internal static class GitHubConnectorScenarios
{
    public static async Task RunAsync(string data)
    {
        if (Directory.Exists(data)) throw new InvalidOperationException("Use a fresh dedicated fixture.");
        Directory.CreateDirectory(data);
        await NominalAsync(Path.Combine(data, "nominal"));
        await RecoveryAsync(Path.Combine(data, "recovery"));
        await SharedThrottleAsync(Path.Combine(data, "throttle"));
        await AttentionAsync(Path.Combine(data, "attention"));
        await BurstAsync(Path.Combine(data, "burst"));
        await ScopedHostAsync(Path.Combine(data, "scoped-host"));
        Console.WriteLine("GITHUB_CONNECTOR=PASS nominal=4 duplicateWrites=0 lostResponsePullWrites=1 rateLimitShared=true burstPeak=20 attentionThenFinal=true scopedPipe=true");
    }

    private static async Task NominalAsync(string data)
    {
        var fixture = new Fixture(data);
        await fixture.TickAsync();
        Check(fixture.Remote.Calls.Count == 4, "configuration and first empty inbox");
        Check(fixture.Status().GetProperty("httpRequests").GetInt64() == 4, "setup requests remain in the durable counter");
        fixture.Remote.Calls.Clear();
        fixture.Clock.Advance(60);
        fixture.Comment(10, author: 99);
        var mandate = Guid.NewGuid();
        fixture.Comment(11, mandate: mandate);
        await fixture.TickAsync();
        Check(fixture.Remote.Calls.Select(call => call.Method).SequenceEqual(["GET", "POST", "PUT", "POST"]), "one read and three writes");
        Check(fixture.Relay.Dispatches == 1, "only the authorized author starts work");
        Check(fixture.Status().GetProperty("recent")[0].GetProperty("pullRequest").GetInt64() == 21, "durable PR identity");
        var writes = fixture.Remote.Writes;
        fixture.Clock.Advance(60);
        fixture.Comment(12, mandate: mandate);
        await fixture.TickAsync();
        Check(fixture.Relay.Dispatches == 1 && fixture.Remote.Writes == writes, "duplicate comment after restart");
    }

    private static async Task RecoveryAsync(string data)
    {
        var fixture = new Fixture(data);
        fixture.Remote.DropPullReply = true;
        await fixture.TickAsync();
        fixture.Clock.Advance(60);
        fixture.Comment(17);
        await fixture.TickAsync();
        var failed = fixture.Status();
        Check(failed.GetProperty("health").GetProperty("code").GetString() == "github_unavailable", "uncertain write retained");
        Check(failed.GetProperty("recent")[0].GetProperty("pending").GetString() == "reconcile:pull", "only pending PR needs reconciliation");
        Check(fixture.Remote.Writes == 3 && fixture.Remote.PullWrites == 1, "first publication");
        var before = fixture.Remote.Calls.Count;
        fixture.Clock.Advance(59);
        await fixture.TickAsync();
        Check(fixture.Remote.Calls.Count == before, "no early retry");
        fixture.Clock.Advance(1);
        await fixture.TickAsync();
        Check(fixture.Remote.PullWrites == 1 && fixture.Relay.Dispatches == 1, "no replay after lost response");
        Check(fixture.Status().GetProperty("recent")[0].GetProperty("stage").GetString() == "done", "existing PR found");
    }

    private static async Task SharedThrottleAsync(string data)
    {
        var first = new Fixture(data);
        await first.TickAsync();
        var second = new Fixture(data, first.Clock);
        await second.TickAsync();
        first.Clock.Advance(60);
        first.Comment(31);
        first.Remote.RateLimitBranch = true;
        await first.TickAsync();
        Check(first.Status().GetProperty("health").GetProperty("code").GetString() == "github_rate_limited", "rate limit surfaced");
        var calls = second.Remote.Calls.Count;
        await second.TickAsync();
        Check(second.Remote.Calls.Count == calls, "shared traffic limit remains effective across projects");
        first.Clock.Advance(119);
        await first.TickAsync();
        Check(first.Remote.Writes == 1, "the failed branch write waits for Retry-After");
        first.Clock.Advance(1);
        await first.TickAsync();
        Check(first.Remote.Writes == 4 && first.Relay.Dispatches == 1, "only definitively failed branch retried");
    }

    private static async Task ScopedHostAsync(string data)
    {
        await DesignScenarios.Seed(data);
        using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(data, "design-fixture.json")));
        var fixture = config.RootElement;
        var session = fixture.GetProperty("session").GetGuid();
        var project = fixture.GetProperty("project").GetGuid();
        var connection = fixture.GetProperty("connection").GetGuid();
        var settings = new GitHubConnectorSettings(project, session, connection, "Sowapps/agent-relay", 1, "main", [42], DateTimeOffset.UtcNow);
        await using var host = RelayRuntime.Start(data, _ => { });
        var scoped = new GitHubProjectRelay(data, settings);
        await scoped.CheckScopeAsync(CancellationToken.None);
        Check(await scoped.FindAsync(Guid.NewGuid(), CancellationToken.None) is null, "unknown request is not submitted through the real pipe");
        try
        {
            await new GitHubProjectRelay(data, settings with { ProjectId = Guid.NewGuid() }).CheckScopeAsync(CancellationToken.None);
            throw new InvalidOperationException("Cross-project connector accepted.");
        }
        catch (RelayException exception) when (exception.Code == "github_scope_mismatch") { }

        var configuration = new ProjectSettingsStore(data).Load();
        var scope = new OperationScope(project, configuration.Endpoints[0].Id, configuration.Endpoints[1].Id,
            configuration.Workspaces[0].Id);
        var request = new WorkRequest(settings.RequestId(Guid.NewGuid()), configuration.Endpoints[1].Id.ToString("D"),
            "message", "Fixture only", SessionId: session, Scope: scope);
        var now = DateTimeOffset.UtcNow;
        var store = new SqliteWorkStore(new RelayDatabase(data));
        await store.SaveAsync(new(request, "completed", now, now, new("fixture", "correlated retained proof")), CancellationToken.None);
        var saved = Path.Combine(data, "github", project.ToString("N"));
        Directory.CreateDirectory(saved);
        GitHubStateFile.Write(Path.Combine(saved, "state.json"), new GitHubState(settings.Fingerprint, settings.AcceptAfter,
            Jobs: [new(71, 42, request.Id, null, Stage: "submitting")]));
        var remote = new Remote();
        using var http = new HttpClient(remote) { BaseAddress = new("https://api.github.com/") };
        var connector = new GitHubProjectConnector(data, settings, http);
        await connector.TickAsync(false, CancellationToken.None);
        var status = JsonSerializer.SerializeToElement(connector.Status(), RelayJson.Options);
        var job = status.GetProperty("recent")[0];
        Check(job.GetProperty("requestId").GetGuid() == request.Id && job.GetProperty("stage").GetString() == "done" &&
            job.GetProperty("pullRequest").GetInt64() == 21 && remote.PullWrites == 1, "retained Relay result published through the scoped pipe");
    }

    private static async Task AttentionAsync(string data)
    {
        var fixture = new Fixture(data);
        fixture.Relay.State = "awaiting_approval";
        fixture.Comment(57);
        await fixture.TickAsync();
        Check(fixture.Remote.PullWrites == 1, "one attention notification");
        fixture.Clock.Advance(60);
        await fixture.TickAsync();
        Check(fixture.Remote.PullWrites == 1, "outstanding approval does not repeat notification");
        fixture.Relay.State = "completed";
        fixture.Clock.Advance(60);
        await fixture.TickAsync();
        Check(fixture.Remote.PullWrites == 2 && fixture.Relay.Dispatches == 1, "one final result follows attention without redispatch");
    }

    private static async Task BurstAsync(string data)
    {
        var fixture = new Fixture(data);
        await fixture.TickAsync();
        fixture.Clock.Advance(60);
        fixture.Remote.Calls.Clear();
        for (var index = 0; index < 7; index++) fixture.Comment(100 + index);
        await fixture.TickAsync();
        Check(fixture.Remote.Calls.Count == 20 && fixture.Remote.PullWrites == 6, "burst stops at the local ceiling");
        Check(fixture.Status().GetProperty("health").GetProperty("code").GetString() == "github_traffic_budget", "local budget explains deferral");
        fixture.Clock.Advance(60);
        await fixture.TickAsync();
        Check(fixture.Remote.PullWrites == 7 && fixture.Relay.Dispatches == 7, "the seventh result resumes without replay");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("GitHub connector: " + message);
    }

    private sealed class Fixture
    {
        private readonly string data;
        public readonly Clock Clock;
        public readonly Remote Remote = new();
        public readonly Relay Relay;
        private readonly GitHubConnectorSettings settings;
        public Fixture(string data, Clock? clock = null)
        {
            this.data = data;
            Clock = clock ?? new();
            settings = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Sowapps/agent-relay", 1, "main", [42], Clock.GetUtcNow());
            Relay = new(settings.SessionId, Clock);
        }
        public void Comment(long id, long author = 42, Guid? mandate = null) =>
            Remote.Comments.Add(new { id, user = new { id = author }, created_at = Clock.GetUtcNow(), updated_at = Clock.GetUtcNow(),
                body = JsonSerializer.Serialize(new { version = 1, kind = "agent-relay.mission", id = mandate ?? Guid.NewGuid(), text = "Read the fixture." }) });
        public async Task TickAsync()
        {
            using var http = Client();
            await new GitHubProjectConnector(data, settings, http, Relay, Clock).TickAsync(false, CancellationToken.None);
        }
        public JsonElement Status()
        {
            using var http = Client();
            return JsonSerializer.SerializeToElement(new GitHubProjectConnector(data, settings, http, Relay, Clock).Status(), RelayJson.Options);
        }
        private HttpClient Client() => new(Remote, disposeHandler: false) { BaseAddress = new("https://api.github.com/") };
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    private sealed class Relay(Guid session, Clock clock) : IGitHubProjectRelay
    {
        private readonly Dictionary<Guid, WorkRequest> requests = [];
        public int Dispatches { get; private set; }
        public string State { get; set; } = "completed";
        public Task CheckScopeAsync(CancellationToken token) => Task.CompletedTask;
        public Task<WorkRecord?> FindAsync(Guid request, CancellationToken token) =>
            Task.FromResult(requests.TryGetValue(request, out var saved) ? Record(saved) : null);
        public Task<WorkRecord> SendAsync(Guid request, string text, CancellationToken token)
        {
            Dispatches++;
            var work = new WorkRequest(request, "fixture", "message", text, SessionId: session);
            requests.Add(request, work);
            return Task.FromResult(Record(work));
        }

        private WorkRecord Record(WorkRequest work)
        {
            var now = clock.GetUtcNow();
            return new(work, State, now, now, State == "completed" ? new("fixture", "synthetic result") : null);
        }
    }

    private sealed class Remote : HttpMessageHandler
    {
        public readonly List<object> Comments = [];
        public readonly List<(string Method, string Path)> Calls = [];
        public int Writes => Calls.Count(call => call.Method != "GET");
        public int PullWrites => Calls.Count(call => call.Method == "POST" && call.Path.EndsWith("/pulls", StringComparison.Ordinal));
        public bool DropPullReply { get; set; }
        public bool RateLimitBranch { get; set; }
        private object? pull;
        private const string Root = "/repos/Sowapps/agent-relay";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method.Method, path));
            if (request.Method == HttpMethod.Get)
            {
                if (path == Root) return Json(new { full_name = "Sowapps/agent-relay", visibility = "private" });
                if (path == Root + "/issues/1") return Json(new { state = "open" });
                if (path == Root + "/git/ref/heads/main") return Json(new { @object = new { sha = "base" } });
                if (path == Root + "/issues/1/comments") return Json(Comments);
                if (path == Root + "/pulls") return Json(pull is null ? [] : new[] { pull });
            }
            if (path == Root + "/git/refs")
            {
                if (RateLimitBranch)
                {
                    RateLimitBranch = false;
                    var limited = Json(new { message = "secondary rate limit" }, HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
                    return limited;
                }
                return Json(new { ok = true }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put) return Json(new { content = new { sha = "report" }, commit = new { sha = "commit" } }, HttpStatusCode.Created);
            if (path == Root + "/pulls")
            {
                using var packet = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                pull = new { number = 21, title = packet.RootElement.GetProperty("title").GetString(),
                    body = packet.RootElement.GetProperty("body").GetString(),
                    head = new { @ref = packet.RootElement.GetProperty("head").GetString() },
                    @base = new { @ref = packet.RootElement.GetProperty("base").GetString() } };
                if (DropPullReply) { DropPullReply = false; throw new HttpRequestException("lost fixture response"); }
                return Json(pull, HttpStatusCode.Created);
            }
            throw new InvalidOperationException("Unexpected API call: " + path);
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
