using System.Net;
using System.Text;
using System.Text.Json;
using AgentRelay.Core;
using AgentRelay.Infrastructure;

internal static class ParticipantRoutingScenarios
{
    public static async Task RunAsync(string data)
    {
        if (Directory.Exists(data)) throw new InvalidOperationException("Use an isolated data directory.");
        Directory.CreateDirectory(data);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var github = Guid.NewGuid();
        var desktop = Guid.NewGuid();
        var wsl = Guid.NewGuid();
        var other = Guid.NewGuid();
        var participants = new[]
        {
            new RelayEndpoint(github, "GitHub", "local-files", "gateway"),
            new RelayEndpoint(desktop, "Desktop MCP", "local-files", "desktop"),
            new RelayEndpoint(wsl, "WSL participant", "wsl-agent", "inert-fixture"),
            new RelayEndpoint(other, "Other MCP", "local-files", "other")
        };
        var members = new[] { first, second }.SelectMany(project => participants.Select(endpoint =>
            new ProjectMembership(project, endpoint.Id, endpoint.Id == github ? "main" : "secondary",
                [RelayCapabilities.SendMessage, RelayCapabilities.ReceiveMessage], []))).ToArray();
        new ProjectSettingsStore(data).Save(new(1, [new(first, "Routing A"), new(second, "Routing B")], participants, [], members));
        var connections = new ConnectionStore(data);
        var credentials = new Dictionary<Guid, Guid>();
        foreach (var endpoint in participants)
        {
            var id = Guid.NewGuid();
            await connections.CreateAsync(id, endpoint.Id, endpoint.Id == github ? [first] : [first, second], false, CancellationToken.None);
            credentials.Add(endpoint.Id, id);
        }
        var secondGitHub = Guid.NewGuid();
        await connections.CreateAsync(secondGitHub, github, [second], false, CancellationToken.None);

        var clock = new TestClock();
        var a = new GitHubConnectorSettings(first, Guid.Empty, credentials[github], "Example/Private", 41, "main", [42], clock.GetUtcNow(), SupervisorKey: "test-supervisor");
        var b = a with { ProjectId = second, ConnectionId = secondGitHub, InboxIssue = 42 };
        var remote = new GitHubFixture(clock, desktop);
        using var http = new HttpClient(remote) { BaseAddress = new("https://api.github.com/") };
        var tokens = CancellationToken.None;
        var firstConnector = new GitHubProjectConnector(data, a, http, new GitHubProjectRelay(data, a), clock);
        var secondConnector = new GitHubProjectConnector(data, b, http, new GitHubProjectRelay(data, b), clock);
        Guid firstMessage;
        Guid secondMessage;

        await using (var host = RelayRuntime.Start(data, _ => { }))
        {
            await firstConnector.TickAsync(false, tokens);
            await secondConnector.TickAsync(false, tokens);
            Check(remote.Pulls.Count == 0, "queued messages do not publish a result");
            var firstInbox = await McpAsync(data, credentials[desktop], "read_participant_inbox", new { project_id = first });
            var secondInbox = await McpAsync(data, credentials[desktop], "read_participant_inbox", new { project_id = second });
            firstMessage = firstInbox.Messages!.Items.Single().Id;
            secondMessage = secondInbox.Messages!.Items.Single().Id;
            Check(firstMessage != secondMessage && firstInbox.Messages.Items.Single().Text == "Mission 41" &&
                secondInbox.Messages.Items.Single().Text == "Mission 42", "the same Desktop participant receives each message in its project");
            Check(firstInbox.Messages.Items.Single().ReadAt is null, "a read does not acknowledge the model received the message");
            var ack = await McpAsync(data, credentials[desktop], "ack_participant_message",
                new { project_id = first, message_id = firstMessage });
            var again = await McpAsync(data, credentials[desktop], "ack_participant_message",
                new { project_id = first, message_id = firstMessage });
            Check(ack.Message?.ReadAt is not null && ack.Message.ReadAt == again.Message?.ReadAt, "ack is durable and idempotent");

            var reply = Guid.NewGuid();
            var args = new { project_id = first, endpoint_id = github, message_id = reply, in_reply_to = firstMessage, text = "Reply 41" };
            await McpAsync(data, credentials[desktop], "send_participant_message", args);
            await McpAsync(data, credentials[desktop], "send_participant_message", args);
            await RefusesAsync("message_reply_mismatch", () => McpAsync(data, credentials[desktop], "send_participant_message",
                new { project_id = first, endpoint_id = other, message_id = Guid.NewGuid(), in_reply_to = firstMessage, text = "Mismatch" }));
            await RefusesAsync("not_found", () => McpAsync(data, credentials[other], "get_participant_message",
                new { project_id = first, message_id = firstMessage }));
            await McpAsync(data, credentials[desktop], "send_participant_message",
                new { project_id = second, endpoint_id = github, message_id = Guid.NewGuid(), in_reply_to = secondMessage, text = "Reply 42" });

            await McpAsync(data, credentials[desktop], "send_participant_message",
                new { project_id = first, endpoint_id = other, message_id = Guid.NewGuid(), text = "MCP to MCP" });
            await McpAsync(data, credentials[desktop], "send_participant_message",
                new { project_id = first, endpoint_id = wsl, message_id = Guid.NewGuid(), text = "MCP to WSL participant" });
            var wslInbox = await McpAsync(data, credentials[wsl], "read_participant_inbox", new { project_id = first });
            var otherInbox = await McpAsync(data, credentials[other], "read_participant_inbox", new { project_id = first });
            Check(wslInbox.Messages!.Items.Count == 1 && otherInbox.Messages!.Items.Count == 1, "same route regardless of binding");
        }
        clock.Advance(61);
        await using (var restarted = RelayRuntime.Start(data, _ => { }))
        {
            await firstConnector.TickAsync(false, tokens);
            await secondConnector.TickAsync(false, tokens);
            Check(remote.Pulls.Count == 2 && remote.Pulls.All(pull => pull.Title.StartsWith("[Agent Relay test-supervisor] ", StringComparison.Ordinal)) &&
                remote.Pulls.Any(pull => pull.Body.Contains(firstMessage.ToString("D"), StringComparison.Ordinal)) &&
                remote.Pulls.Any(pull => pull.Body.Contains(secondMessage.ToString("D"), StringComparison.Ordinal)),
                "two correlated results share one supervisor filter after restart");
            clock.Advance(61);
            await firstConnector.TickAsync(false, tokens);
            await secondConnector.TickAsync(false, tokens);
            Check(remote.Pulls.Count == 2, "restart and repeated inbox never publish twice");
        }
        Console.WriteLine("PARTICIPANT_ROUTING=PASS scopedPipe=true projects=2 supervisorFilters=1 modelCalls=0");
    }

    private static async Task<ProjectReply> McpAsync(string data, Guid connection, string operation, object arguments)
    {
        var action = McpToolCatalog.ResolveOperation(new(Guid.NewGuid(), operation, 1, JsonSerializer.SerializeToElement(arguments)));
        return (await new RelayPipeClient(data, connection).RequestAsync(new("project", ProjectAction: action), CancellationToken.None)).Project!;
    }

    private static async Task RefusesAsync(string code, Func<Task<ProjectReply>> action)
    {
        try { await action(); }
        catch (RelayException error) when (error.Code == code) { return; }
        throw new InvalidOperationException("Expected " + code);
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("Participant routing: " + description);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    private sealed class GitHubFixture(TestClock clock, Guid desktop) : HttpMessageHandler
    {
        private readonly Dictionary<int, object[]> comments = [];
        public List<(string Title, string Body)> Pulls { get; } = [];
        private const string Root = "/repos/Example/Private";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path == Root) return Json(new { full_name = "Example/Private", visibility = "private" });
                if (path == Root + "/git/ref/heads/main") return Json(new { @object = new { sha = "base" } });
                if (path.EndsWith("/comments", StringComparison.Ordinal))
                {
                    var issue = int.Parse(path.Split('/')[^2], System.Globalization.CultureInfo.InvariantCulture);
                    if (!comments.TryGetValue(issue, out var value))
                    {
                        var date = clock.GetUtcNow();
                        value = [new { id = issue + 100, user = new { id = 42 }, created_at = date, updated_at = date,
                            body = JsonSerializer.Serialize(new { version = 1, kind = "agent-relay.mission", id = Guid.NewGuid(),
                                recipient = desktop, text = "Mission " + issue }) }];
                        comments.Add(issue, value);
                    }
                    return Json(value);
                }
                if (path.Contains("/issues/", StringComparison.Ordinal)) return Json(new { state = "open" });
            }
            if (path == Root + "/git/refs") return Json(new { ok = true });
            if (request.Method == HttpMethod.Put) return Json(new { content = new { sha = "file" }, commit = new { sha = "commit" } });
            if (path == Root + "/pulls")
            {
                using var input = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Pulls.Add((input.RootElement.GetProperty("title").GetString()!, input.RootElement.GetProperty("body").GetString()!));
                return Json(new { number = Pulls.Count });
            }
            throw new InvalidOperationException("Unexpected GitHub request " + path);
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
