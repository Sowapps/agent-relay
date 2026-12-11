using System.IO.Pipes;
using System.Text.Json;
using AgentRelay.Core;
using Microsoft.Data.Sqlite;

namespace AgentRelay.Infrastructure;

public sealed class RelayPipeServer : IDisposable
{
    private readonly string name;
    private readonly ExchangeService service;
    private readonly Action<Exception> reportError;
    private readonly MvpCoordinator? mvp;
    private readonly ConnectionStore? connections;
    private readonly ProjectCoordinator? projects;
    private readonly string? dataDirectory;
    private readonly Func<bool>? showWindow;
    private readonly PromotionAdmission? promotion;
    private NamedPipeServerStream listener;

    public RelayPipeServer(string name, ExchangeService service, Action<Exception> reportError, MvpCoordinator? mvp = null,
        ConnectionStore? connections = null, ProjectCoordinator? projects = null, string? dataDirectory = null, Func<bool>? showWindow = null)
        : this(name, service, reportError, mvp, connections, projects, dataDirectory, showWindow,
            dataDirectory is null ? null : new PromotionAdmission(dataDirectory)) { }

    internal RelayPipeServer(string name, ExchangeService service, Action<Exception> reportError, MvpCoordinator? mvp,
        ConnectionStore? connections, ProjectCoordinator? projects, string? dataDirectory, Func<bool>? showWindow, PromotionAdmission? promotion)
    {
        this.name = name;
        this.service = service;
        this.reportError = reportError;
        this.mvp = mvp;
        this.connections = connections; this.projects = projects;
        this.dataDirectory = dataDirectory;
        this.showWindow = showWindow;
        this.promotion = promotion;
        listener = CreateListener();
    }

    public async Task RunAsync(CancellationToken stop)
    {
        var requests = new List<Task>();
        try
        {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await listener.WaitForConnectionAsync(stop).ConfigureAwait(false);
                var connected = listener;
                listener = CreateListener(first: false);
                requests.RemoveAll(task => task.IsCompleted);
                requests.Add(HandleAsync(connected, stop));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
        }
        finally { await Task.WhenAll(requests).ConfigureAwait(false); }
    }

    private async Task HandleAsync(NamedPipeServerStream connection, CancellationToken stop)
    {
        using (connection)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            try
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                PipeResponse response;
                try
                {
                    var request = await PipeFrames.ReadAsync<PipeRequest>(connection, deadline.Token).ConfigureAwait(false);
                    deadline.CancelAfter(PipeDeadlines.For(request.Operation));
                    if (request.Version != 1) throw new RelayException("unsupported_version", "Unsupported local protocol version.");
                    var authenticated = connections is null ? null : await connections.AuthenticateAsync(request.AccessToken, deadline.Token);
                    // Authenticated host identity remains a read-only deployment control, not MCP client admission.
                    // McpGateway owns client initialization; PromotionAdmission owns work admission and drain.
                    var passive = request.Operation is "mcp_handshake" or "configuration" or "history" or "read" or "show_window" ||
                        request.Operation == "project" && request.ProjectAction is { } query &&
                        (query.Name is "configuration" or "describe_endpoints" or "get_result" or "cancel_operation" or "reconcile_operation" or "list_sessions" or "list_results" or "list_events" or "read_participant_inbox" or "get_participant_message" ||
                            query.Name.StartsWith("observe_", StringComparison.Ordinal));
                    using var admissionLease = passive || request.Operation == "deployment_quiesce" ? null : promotion?.Enter();
                    if (dataDirectory is not null && File.Exists(Path.Combine(dataDirectory, "maintenance.json")))
                    {
                        // McpFacade needs this authenticated read-only handshake before scoped reads during migration.
                        // Keep handshake availability coupled to migration.qualify; it grants no work admission.
                        var migrationRead = passive || request.Operation == "result" ||
                            request.Operation == "project" && request.ProjectAction?.Name == "get_result";
                        if (!migrationRead) throw new RelayException("maintenance", "La migration est en cours. Les nouvelles opérations restent bloquées jusqu’à sa validation.");
                    }
                    if (request.Operation == "deployment_quiesce")
                    {
                        if (authenticated is not { Administrator: true } || promotion is null)
                            throw new RelayException("capability_denied", "Only local deployment can confirm quiescence.", effectsPossible: false);
                        promotion.Confirm(() => projects?.Work.IsActive == true || mvp?.Work.IsActive == true);
                        response = new(Warnings: ["deployment-quiescent-v1"]);
                    }
                    else if (request.Operation == "mcp_handshake")
                    {
                        if (authenticated is not { Administrator: false }) throw new RelayException("capability_denied", "An MCP connection must retain its explicit participant identity.");
                        response = new(Mcp: new(McpIdentity.Current, authenticated.ConnectionId, authenticated.Caller.EndpointId, authenticated.Caller.ProjectIds,
                            Environment.ProcessId, AgentRelay.Protocol.McpProcessIdentity.StartedAt));
                    }
                    else if (request.Operation == "show_window")
                    {
                        if (authenticated is not { Administrator: true }) throw new RelayException("capability_denied", "Only the local application can activate its window.");
                        if (showWindow?.Invoke() != true) throw new RelayException("unavailable", "No application window is attached to this relay host.");
                        response = new();
                    }
                    else if (authenticated is { Administrator: true } && request.Operation is "configure_projects" or "connection" && projects is not null && dataDirectory is not null)
                    {
                        using var operation = projects.Application.Admission.Identify(request.Operation, Guid.NewGuid());
                        using var admission = request.Operation == "configure_projects" ? projects.Application.Admission.Configure() : null;
                        if (request.Operation == "configure_projects" && (projects.Work.IsActive || mvp?.Work.IsActive == true)) throw new RelayException("busy", "Wait for active work before changing central project policy.");
                        response = await ProjectMaintenance.ApplyAsync(dataDirectory, request, deadline.Token);
                    }
                    else if (request.Operation == "project" && request.ProjectAction is not null && projects is not null && authenticated is not null)
                    {
                        if (request.RestrictedProjectId is { } scoped)
                        {
                            if (authenticated.Administrator || !authenticated.Caller.ProjectIds.Contains(scoped))
                                throw new RelayException("capability_denied", "The requested connection restriction is outside the participant's scope.", false);
                            authenticated = authenticated with { Caller = authenticated.Caller with { ProjectIds = [scoped] } };
                        }
                        response = new(Project: await projects.DispatchAsync(authenticated, request.ProjectAction, deadline.Token));
                    }
                    else if (authenticated is { Administrator: false }) throw new RelayException("legacy_unassigned", "This connection must use project-scoped operations; legacy records are not implicitly assigned.");
                    else if (authenticated is not null && request.Operation is "submit" or "start_profile" or "open_session" or "session_send" or "session_transfer" or "session_start" or "session_reopen")
                        throw new RelayException("legacy_unassigned", "Select an authorized project and use its scoped operation; legacy profile actions cannot infer project rights.");
                    else if (request.Operation == "configure" && projects is not null && mvp is not null)
                    {
                        using var operation = projects.Application.Admission.Identify(request.Operation, Guid.NewGuid());
                        using var admission = projects.Application.Admission.Configure();
                        if (projects.Work.IsActive || mvp.Work.IsActive) throw new RelayException("busy", "Wait for active project work before changing technical endpoint bindings.");
                        response = await mvp.DispatchAsync(request, deadline.Token).ConfigureAwait(false);
                    }
                    else if (request.Operation is not ("exchange" or "read") && mvp is not null)
                        response = await mvp.DispatchAsync(request, deadline.Token).ConfigureAwait(false);
                    else
                    {
                        var exchange = request.Operation switch
                        {
                            "exchange" when request.Message is not null => await service.ExchangeAsync(request.Message, deadline.Token).ConfigureAwait(false),
                            "read" when request.RequestId is { } id && id != Guid.Empty => await service.ReadAsync(id, deadline.Token).ConfigureAwait(false),
                            _ => throw new RelayException("invalid_operation", "The operation or its arguments are invalid.")
                        };
                        response = new(exchange, null);
                    }
                }
                catch (SqliteException error) { reportError(error); response = new(Error: new("storage_unavailable", "Relay storage is unavailable. Inspect the local diagnostic; no replacement database or permission change was attempted.")); }
                catch (RelayException error) { response = new(null, new(error.Code, error.Message, error.EffectsPossible, error.Blockers,
                    error.AdmissionConflict, error.IncidentId, error.IncidentRecorded)); }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                { response = new(null, new("invalid_frame", "The local request is malformed.")); }
                catch (Exception error) when (error is not OperationCanceledException and not IOException)
                {
                    reportError(error);
                    response = new(null, new("internal_error", "The local exchange could not be completed."));
                }
                await PipeFrames.WriteAsync(connection, response, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or OperationCanceledException) { reportError(error); }
        }
    }

    private NamedPipeServerStream CreateListener(bool first = true) => new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 4096, 4096);

    public void Dispose() => listener.Dispose();
}
