using AgentRelay.Core;
using AgentRelay.Infrastructure;
using System.IO.Pipes;

if (args.Length == 2 && args[0] == "result-pagination") { await ResultPaginationScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "mcp-project-onboarding") { await McpProjectOnboardingScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length is 5 or 7 && args[0] == "mcp-project-onboarding-wsl")
{
    var portable = args.Length == 7 ? (Path.GetFullPath(args[5]), Path.GetFullPath(args[6])) : ((string, string)?)null;
    await McpProjectOnboardingScenarios.RunAsync(Path.GetFullPath(args[1]), (args[2], args[3], args[4]), portable);
    return;
}
if (args.Length == 2 && args[0] == "participant-routing") { await ParticipantRoutingScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "github-connector") { await GitHubConnectorScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "ap-session-resilience") { await ApSessionResilienceScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "project-transfer-scope") { await ProjectScenarios.Run(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "ap-approval-cancellation") { await ApApprovalCancellationScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "project-lifecycle") { await ProjectLifecycleScenarios.Run(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "project-reactions") { await ProjectReactionScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "project-request-recovery") { await ProjectRequestRecoveryScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "retry-scheduler-metrics") { await WorkScenarios.MeasureRetryAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "manual-cleanup") { await ManualCleanupScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "mcp-connection-inspection") { McpConnectionInspectionScenarios.Run(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "promotion-admission") { await VerifyPromotionAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "initial-stable-activation") { SelectedUpdateScenarios.Initial(Path.GetFullPath(args[1])); return; }

if (args.Length == 4 && args[0] == "transport-fixture") { await McpTransportScenarios.FixtureAsync(args[1], args[2], args[3]); return; }
if (args.Length == 3 && args[0] == "minimal-mcp-transport") { await McpTransportScenarios.RunAsync(Path.GetFullPath(args[1]), Path.GetFullPath(args[2])); return; }
if (args.Length == 2 && args[0] == "stable-mcp-facade") { await McpStableFacadeScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "selected-update") { SelectedUpdateScenarios.Run(Path.GetFullPath(args[1])); return; }
if (args.Length == 3 && args[0] == "selected-update-crash") { SelectedUpdateScenarios.Crash(Path.GetFullPath(args[1]), args[2]); return; }
if (args.Length == 2 && args[0] == "installation-runtime") { await InstallationRuntimeScenarios.RunAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "update-host-fixture") { await InstallationRuntimeScenarios.FixtureAsync(Path.GetFullPath(args[1])); return; }
if (args.Length == 4 && args[0] == "mcp-entry") { await McpEntryScenarios.RunAsync(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3])); return; }
if (args.Length == 6 && args[0] == "local-agent-communication")
{
    await LocalAgentCommunicationScenarios.RunAsync(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]), args[4], args[5]);
    return;
}

if (args.Length == 2 && args[0] == "stable-mcp-contract") { await McpContractScenarios.RunAsync(Path.GetFullPath(args[1])); return; }

if (args.Length == 2 && args[0] == "process-fixture") { await ProcessScenarios.FixtureAsync(args[1]); return; }
if (args.Length == 1 && args[0] == "process-check") { await ProcessScenarios.RunAsync(); return; }
if (args.Length == 2 && args[0] == "design-contracts") { DesignScenarios.Contracts(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "installation-update") { InstallationUpdateScenarios.Run(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "design-fixture") { await DesignScenarios.Seed(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "design-error-fixture") { await DesignScenarios.Seed(Path.GetFullPath(args[1]), includeFailures: true); return; }

if (args.Length == 4 && args[0] == "monitor-polish") { await UiRenderScenarios.Polish(Path.GetFullPath(args[1]),Path.GetFullPath(args[2]),Path.GetFullPath(args[3])); Console.WriteLine("NATIVE_UI_POLISH=PASS"); return; }
if (args.Length == 4 && args[0] == "manual-cleanup-ui") { await UiRenderScenarios.CleanupPreview(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3])); return; }

if (args.Length == 5 && args[0] == "monitor-feedback") { await UiRenderScenarios.Feedback(Path.GetFullPath(args[1]),Path.GetFullPath(args[2]),Path.GetFullPath(args[3]),args[4]); Console.WriteLine("NATIVE_UI_FEEDBACK=PASS"); return; }

if (args.Length == 3 && args[0] == "monitor-mcp") { await UiRenderScenarios.McpClients(Path.GetFullPath(args[1]),Path.GetFullPath(args[2])); Console.WriteLine("NATIVE_MCP_CONNECTIONS=PASS"); return; }

if (args.Length == 3 && args[0] == "monitor-window") { await UiRenderScenarios.WindowOpening(Path.GetFullPath(args[1]),Path.GetFullPath(args[2])); Console.WriteLine("NATIVE_WINDOW_OPENING=PASS"); return; }

if (args.Length == 3 && args[0] == "monitor-project-settings") { await UiRenderScenarios.ProjectSettings(Path.GetFullPath(args[1]),Path.GetFullPath(args[2])); Console.WriteLine("NATIVE_PROJECT_SETTINGS=PASS"); return; }

if (args.Length == 3 && args[0] == "monitor-dates") { await UiRenderScenarios.Dates(Path.GetFullPath(args[1]),Path.GetFullPath(args[2])); Console.WriteLine("NATIVE_DATES=PASS"); return; }

if (args.Length == 3 && args[0] == "monitor-startup") { await UiRenderScenarios.Startup(Path.GetFullPath(args[1]),Path.GetFullPath(args[2])); Console.WriteLine("NATIVE_STARTUP=PASS"); return; }

if (args.Length == 2 && args[0] == "monitor-fixture") { await MonitorScenarios.Seed(Path.GetFullPath(args[1])); return; }
if (args.Length == 1 && args[0] == "monitor-projection") { MonitorScenarios.Run(); return; }
if (args.Length == 3 && args[0] == "monitor-render") { await UiRenderScenarios.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2])); Console.WriteLine("MONITOR_RENDER=PASS"); return; }
if (args.Length == 4 && args[0] == "monitor-conformance") { await UiRenderScenarios.Conformance(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3])); Console.WriteLine("NATIVE_CONFORMANCE=PASS"); return; }
if (args.Length == 3 && args[0] == "monitor-review") { await UiRenderScenarios.Review(Path.GetFullPath(args[1]),Path.GetFullPath(args[2])); Console.WriteLine("NATIVE_REVIEW=PASS"); return; }
if (args.Length == 3 && args[0] == "monitor-pending-actions") { await UiRenderScenarios.PendingActions(Path.GetFullPath(args[1]), Path.GetFullPath(args[2])); return; }
if (args.Length == 3 && args[0] == "monitor-usability") { await UiRenderScenarios.Usability(Path.GetFullPath(args[1]),Path.GetFullPath(args[2])); Console.WriteLine("NATIVE_USABILITY=PASS"); return; }
if (args.Length == 2 && args[0] == "startup-contracts") { StartupTransferScenarios.Run(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "session-workspaces") { await SessionWorkspaceScenarios.Run(Path.GetFullPath(args[1])); return; }
if (args.Length == 2 && args[0] == "session-admission-delivery") { await SessionAdmissionScenarios.Run(Path.GetFullPath(args[1])); return; }
var data = Path.GetFullPath(args.Single());
DateDisplayScenarios.Run();
await ProcessScenarios.RunAsync();
StartupTransferScenarios.Run(Path.Combine(data, "startup"));
StorageScenarios.Run(Path.Combine(data, "storage"));
InstallationUpdateScenarios.Run(Path.Combine(data, "installation-update"));
await RawPipeScenarios.Run(data+"-raw-pipe");
MonitorScenarios.Run();
AttentionReviewScenarios.Run(Path.Combine(data,"attention-reviews"));
var errors = new List<Exception>();
var request = LocalDemo.Message("Bonjour depuis le test local.");
RelayExchange first;
await using (var host = RelayRuntime.Start(data, errors.Add))
{
    var client = new RelayPipeClient(data);
    first = await client.SendAsync(request, CancellationToken.None);
    Check(first.Request == request && first.Reply.InReplyTo == request.Id && first.Reply.Body == request.Body, "correlated local exchange");
    Check(await client.SendAsync(request, CancellationToken.None) == first, "duplicate returns original exchange");
    await Refuses("id_conflict", () => client.SendAsync(request with { Body = "different" }, CancellationToken.None));
    await Refuses("invalid_message", () => client.SendAsync(request with { Id = Guid.Empty }, CancellationToken.None));
    await Refuses("route_denied", () => client.SendAsync(request with { Id = Guid.NewGuid(), Recipient = "unconfigured" }, CancellationToken.None));
    await Refuses("not_found", () => client.ReadAsync(Guid.NewGuid(), CancellationToken.None));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await using (var malformed = new NamedPipeClientStream(".", RelayLocation.PipeName(data), PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
    {
        await malformed.ConnectAsync(deadline.Token);
        await malformed.WriteAsync(new byte[] { 255, 255, 255, 127 }, deadline.Token);
        var error = await PipeFrames.ReadAsync<PipeResponse>(malformed, deadline.Token);
        Check(error.Error?.Code == "invalid_frame", "oversized malformed frame refused");
    }
    Check(await client.ReadAsync(request.Id, CancellationToken.None) == first, "listener survives malformed frame");
    await using (var slow = new NamedPipeClientStream(".", RelayLocation.PipeName(data), PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
    {
        await slow.ConnectAsync(deadline.Token);
        using var frame = new MemoryStream();
        await PipeFrames.WriteAsync(frame, new PipeRequest("read", RequestId: request.Id, AccessToken: new ConnectionStore(data).Secret(null)), deadline.Token);
        var bytes = frame.ToArray();
        await slow.WriteAsync(bytes.AsMemory(0, 2), deadline.Token);
        Check(await client.ReadAsync(request.Id, deadline.Token).WaitAsync(TimeSpan.FromSeconds(2)) == first,
            "partial client does not block another request");
        await slow.WriteAsync(bytes.AsMemory(2), deadline.Token);
        Check((await PipeFrames.ReadAsync<PipeResponse>(slow, deadline.Token)).Exchange == first, "partial client completes independently");
    }
}
await using (var restarted = RelayRuntime.Start(data, errors.Add))
{
    var client = new RelayPipeClient(data);
    Check(await client.ReadAsync(request.Id, CancellationToken.None) == first, "persisted exchange after host restart");
    Check(await client.SendAsync(request, CancellationToken.None) == first, "restart duplicate remains idempotent");
    try { await using var duplicate = RelayRuntime.Start(data, errors.Add); throw new Exception("Second host was accepted."); }
    catch (IOException) { Console.WriteLine("PASS: second host rejected"); }
}
Check(errors.Count == 0, "no hidden host errors");
var paused = new PausedResponder();
using (var busy = new ExchangeService(new SqliteExchangeStore(Path.Combine(data, "busy")), paused, [LocalDemo.Route]))
{
    var pending = busy.ExchangeAsync(LocalDemo.Message("first"), CancellationToken.None);
    await paused.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    try { await Refuses("busy", () => busy.ExchangeAsync(LocalDemo.Message("second"), CancellationToken.None)); }
    finally { paused.Release.TrySetResult(); }
    await pending;
}
Console.WriteLine("APPLICATION_INTEGRATION=PASS");
await VerifyPromotionAsync(data + "-promotion");
await WorkScenarios.Run(data);
await ManualCleanupScenarios.RunAsync(Path.Combine(data, "manual-cleanup"));
await SessionScenarios.Run(data + "-sessions");
await ProjectScenarios.Run(data + "-projects");
await ProjectApplicationScenarios.Run(data + "-application");
await ProjectLifecycleScenarios.Run(data + "-lifecycle");
var boundedInput = new BoundedLines(new StringReader(new string('x', 8193) + "\n{\"ok\":true}\n"), 8192);
try { await boundedInput.ReadAsync(); throw new Exception("Oversized unterminated input was accepted."); }
catch (InvalidDataException) { }
Check(await boundedInput.ReadAsync() == "{\"ok\":true}" && await boundedInput.ReadAsync() is null, "bounded MCP input drains oversized frames and preserves the next request");

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    Console.WriteLine("PASS: " + name);
}

static async Task VerifyPromotionAsync(string data)
{
    var connections = new ConnectionStore(data);
    connections.EnsureAdministrator();
    var responder = new PausedResponder();
    using var service = new ExchangeService(new SqliteExchangeStore(data), responder, [LocalDemo.Route]);
    using var server = new RelayPipeServer(RelayLocation.PipeName(data), service, _ => { }, connections: connections, dataDirectory: data);
    using var stop = new CancellationTokenSource();
    var listening = server.RunAsync(stop.Token);
    var client = new RelayPipeClient(data);
    var confirm = new PipeRequest("deployment_quiesce");
    var admitted = client.SendAsync(LocalDemo.Message("already admitted"), CancellationToken.None);
    try
    {
        await responder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var marker = Path.Combine(data, "promotion.lock");
        File.WriteAllText(marker, "test-owner");
        try
        {
            await RefusesBeforeExecution("busy", () => client.RequestAsync(confirm, CancellationToken.None));
            responder.Release.TrySetResult();
            await admitted;
            var ack = await client.RequestAsync(confirm, CancellationToken.None);
            Check(ack.Warnings?.Single() == "deployment-quiescent-v1", "promotion confirms drained admissions");
            await RefusesBeforeExecution("deployment_in_progress", () => client.SendAsync(LocalDemo.Message("too late"), CancellationToken.None));
        }
        finally { File.Delete(marker); }
        await client.SendAsync(LocalDemo.Message("after promotion"), CancellationToken.None);
    }
    finally
    {
        responder.Release.TrySetResult();
        stop.Cancel();
        await listening;
    }
}

static async Task RefusesBeforeExecution<T>(string code, Func<Task<T>> action)
{
    try { await action(); throw new InvalidOperationException("Expected promotion refusal: " + code); }
    catch (RelayException error) when (error.Code == code && error.EffectsPossible == false)
    { Console.WriteLine("PASS: promotion refused " + code + " before execution"); }
}

static async Task Refuses(string code, Func<Task<RelayExchange>> action)
{
    try { await action(); throw new InvalidOperationException("Expected refusal: " + code); }
    catch (RelayException error) when (error.Code == code) { Console.WriteLine("PASS: refused " + code); }
}

internal sealed class PausedResponder : IMessageResponder
{
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<RelayReply> ReplyAsync(RelayMessage message, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return await new LocalEchoResponder().ReplyAsync(message, cancellationToken);
    }
}
