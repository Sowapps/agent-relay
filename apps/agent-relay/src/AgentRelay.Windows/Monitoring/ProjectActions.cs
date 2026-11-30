using System.Text.Json;
using AgentRelay.Core;
using AgentRelay.Infrastructure;
using AgentRelay.Windows.Presentation;

namespace AgentRelay.Windows;

internal sealed partial class ProjectWindow
{
    private IEnumerable<WorkRecord> Operations => observations.Values.SelectMany(item => item.Operations);
    private IEnumerable<SessionSnapshot> Sessions => observations.Values.SelectMany(item => item.Sessions);
    private readonly HashSet<(string Group, Guid Target)> activeActions = [];
    private readonly Dictionary<Guid, SemaphoreSlim> threadReads = [];
    private static string? Value(JsonElement message, string name) => message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private bool Supports(SessionSnapshot session, string capability) => configuration.Projects.Any(item => item.Id == session.Scope.ProjectId && item.Enabled)
        && descriptors.Any(item => item.EndpointId == session.Scope.RecipientId && item.Capabilities?.Contains(capability) == true)
        && configuration.Memberships.Any(item => item.ProjectId == session.Scope.ProjectId && item.EndpointId == session.Scope.SenderId
            && item.Capabilities.Contains(capability == "session.inspect" ? RelayCapabilities.ReadHistory : capability));

    private async Task ReadThread(SessionSnapshot session,bool older,CancellationToken token, bool background = false)
    {
        if (!threadReads.TryGetValue(session.Id, out var gate)) threadReads.Add(session.Id, gate = new(1, 1));
        if (background && !gate.Wait(0)) return;
        if (!background) await gate.WaitAsync(token);
        try
        {
            if (!observations.TryGetValue(session.Scope.ProjectId, out var project)) throw new RelayException("not_found", "Project unavailable");
            if (!threads.TryGetValue(session.Id, out var thread)) threads[session.Id] = thread = new(session.Scope.ProjectId, session.Id);
            try { await source.LoadAsync(thread, older, token); }
            catch (Exception error) when (!released) { thread.Error = UserMessages.Error(error); }
            Monitoring.PipeMonitorSource.Merge(project.Operations, thread.Operations, item => item.Request.Id, out var operationsChanged);
            Monitoring.PipeMonitorSource.Merge(project.Messages, thread.Messages, item => item.Id, out var messagesChanged);
            if (operationsChanged || messagesChanged) project.Revision++;
        }
        finally { gate.Release(); }
    }

    private (string Group, Guid Target)? ActionIdentity(string? action, Guid id, JsonElement message)
    {
        var project = Guid.TryParse(Value(message, "project"), out var selected) ? selected : Guid.Empty;
        return action switch
        {
            "session-control" or "inspect-session" or "session-workspaces-save" => ("session", id),
            "interrupt-operation" => ("session", Operations.FirstOrDefault(item => item.Request.Id == id)?.Request.SessionId ?? id),
            "project-reactions-read" or "project-reactions-save" => ("reactions", project),
            "project-state" or "load-more" => (action, project),
            "cleanup-analyze" or "cleanup-execute" => ("cleanup", Guid.Empty),
            "mark-reviewed" or "operation" or "operation-events" or "inspect-partial" or "close-mcp" or "load-session" => (action, id),
            "refresh" or "startup-preference" or "edit-projects" or "legacy-history" => (action, Guid.Empty),
            _ => null
        };
    }

    private async Task HandleAction(JsonElement message)
    {
        if (released) return;
        var action = Value(message,"action"); var id = Guid.TryParse(Value(message,"id"),out var parsed) ? parsed : Guid.Empty;
        var call = Value(message, "call");
        var identity = ActionIdentity(action, id, message);
        if (identity is { } key && !activeActions.Add(key))
        {
            if (call is not null) Presentation.Send(new { type = "action-complete", call, success = false, error = "Cette action est déjà en cours." });
            return;
        }
        var success = true;
        var unconfirmed = false;
        string? failureNotice = null;
        try
        {
            switch (action)
            {
                case "project-reactions-read":
                case "project-reactions-save":
                    var reactionProject = Guid.Parse(Value(message, "project") ?? "");
                    try
                    {
                        var read = action == "project-reactions-read";
                        var replacement = read ? null : RelayJson.Deserialize<ProjectReactions>(message.GetProperty("settings").GetRawText());
                        var reply = (await client.RequestAsync(new("project", ProjectAction: new(
                            read ? "get_project_reactions" : "set_project_reactions", ProjectId: reactionProject, Reactions: replacement)), lifetime.Token)).Project!;
                        if (!released) Presentation.Send(new { type = action, project = reactionProject, settings = reply.Reactions, targets = reply.ReactionTargets });
                    }
                    catch (Exception failure) when (!released)
                    {
                        success = false;
                        if (!released) Presentation.Send(new { type = action, project = reactionProject,
                            error = failure is RelayException { Code: "state_conflict" } ? "Les réglages ont changé. Actualisez avant d’enregistrer." : failure.Message });
                    }
                    break;
                case "cleanup-analyze":
                case "cleanup-execute":
                    try
                    {
                        object result;
                        if (action == "cleanup-analyze")
                        {
                            bool Selected(string name) => message.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;
                            result = await Task.Run(() => cleanup.AnalyzeAsync(Selected("logs"), Selected("diagnostics"), lifetime.Token), lifetime.Token);
                        }
                        else
                        {
                            var plan = Guid.Parse(Value(message, "plan") ?? "");
                            result = await Task.Run(() => cleanup.ApplyAsync(plan, lifetime.Token), lifetime.Token);
                        }
                        if (!released) Presentation.Send(new { type = action, data = result });
                    }
                    catch (Exception error) when (!released)
                    { success = false; Presentation.Send(new { type = action, error = error.Message }); }
                    break;
                case "close-mcp":
                    if (!McpTransportMonitor.RequestClose(data,id)) McpConnections.RequestClose(data,id);
                    Presentation.Send(new { type = "mcp-close-requested", id });
                    Notice("Fermeture demandée après la requête en cours. Les permissions sont conservées. Sa reconnexion dépend du client.");
                    await Reload(true); break;
                case "project-state":
                    var projectId = Guid.Parse(Value(message,"project") ?? "");
                    try
                    {
                        var reply = await client.RequestAsync(new("project", ProjectAction: new("set_project_state", ProjectId: projectId,
                            State: Value(message,"state"), ExpectedState: Value(message,"expectedState"))), lifetime.Token);
                        await Reload(true);
                        Presentation.Send(new { type="project-state", project=projectId.ToString("D"), state=reply.Project!.Project!.State, archiveRequested=reply.Project.Project.ArchiveRequested, archiveCancelled=Value(message,"state")=="active" && Value(message,"expectedState")=="active" });
                    }
                    catch (Exception failure) when (!released)
                    {
                        success = false;
                        Presentation.Send(new { type="project-state", project=projectId.ToString("D"), error=UserMessages.Error(failure), diagnostic=failure.Message });
                    }
                    break;
                case "startup-preference":
                    if (settingStartup) break;
                    if (!message.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("Startup preference requires an explicit boolean.");
                    StartupPreferenceState startup;
                    settingStartup = true;
                    try { startup = await Task.Run(() => startupPreference.Set(enabled.GetBoolean()), lifetime.Token); }
                    catch (Exception failure) { success = false; startup = startupPreference.Read() with { Error = "Le réglage n’a pas pu être modifié. " + failure.Message }; }
                    finally { settingStartup = false; }
                    if (released) break;
                    Presentation.Send(new { type = "startup-preference", data = startup });
                    PublishSnapshot(true); break;
                case "stop-session": activeSession=null; break;
                case "load-session":
                    var threadSession=Sessions.FirstOrDefault(item=>item.Id==id) ?? throw new RelayException("not_found","Session unavailable");
                    activeSession=id;
                    using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    {timeout.CancelAfter(TimeSpan.FromSeconds(12));await ReadThread(threadSession,message.TryGetProperty("older",out var previous)&&previous.ValueKind==JsonValueKind.True,timeout.Token);}
                    PublishSnapshot(true); success = threads[id].Error is null; break;
                case "refresh": await Reload(true, explicitRead: true); break;
                case "load-more":
                    var projectText = Value(message,"project");
                    Guid? project = projectText is null ? null : Guid.Parse(projectText);
                    if (project is not null && !observations.ContainsKey(project.Value)) throw new RelayException("not_found","Project unavailable");
                    await Reload(false,true,project,explicitRead: true); break;
                case "operation":
                    var preview = Operations.FirstOrDefault(item => item.Request.Id == id) ?? throw new RelayException("not_found","Operation unavailable");
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(8));
                        var work = await source.OperationAsync(preview.Request.Scope!.ProjectId,id,timeout.Token);
                        Presentation.Send(new { type="operation", data=PresentationSnapshot.Operation(work,configuration,reviews) });
                    }
                    break;
                case "mark-reviewed":
                    var retained = Operations.FirstOrDefault(item=>item.Request.Id==id && item.Request.Scope!.ProjectId.ToString("D")==Value(message,"project")) ?? throw new RelayException("not_found","Operation unavailable");
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(8));
                        var current = await source.OperationAsync(retained.Request.Scope!.ProjectId,id,timeout.Token);
                        reviews.Mark(current,Value(message,"reviewToken"));
                        Presentation.Send(new { type="operation-review", id=id.ToString("D"), reviewToken=AttentionReviews.Token(current) });
                        Notice("Marqué comme examiné. L’historique est conservé ; toute évolution sera signalée.");
                    }
                    break;
                case "copy":
                    var text = Value(message,"text");
                    if (text is { Length: > 0 and <= 240000 }) { Clipboard.SetText(text); Notice("Contenu copié."); }
                    else Notice("Le contenu est vide ou trop volumineux pour cette copie.");
                    break;
                case "operation-events":
                    var eventWork = Operations.FirstOrDefault(item => item.Request.Id == id) ?? throw new RelayException("not_found","Operation unavailable");
                    var events = (await client.RequestAsync(new("project",ProjectAction:new("observe_events",Query:new(eventWork.Request.Scope!.ProjectId,TaskId:eventWork.Request.TaskId,Limit:50))),lifetime.Token)).Project!.Events!;
                    var entries = events.Items.Where(item=>item.RequestId==id).Select(item=>DisplayDateTime.Format(item.OccurredAt, seconds: true)+" · "+item.State+" · "+item.ErrorCode);
                    Presentation.Send(new { type="operation-diagnostic", id=id.ToString("D"), text=string.Join("\n",entries)+(events.HasMore ? "\nPage partielle ; historique complet accessible via MCP." : "") }); break;
                case "inspect-partial":
                    var transfer = Operations.FirstOrDefault(item=>item.Request.Id==id && item.Request.Kind=="transfer") ?? throw new RelayException("not_found","Transfer unavailable");
                    var partial = (await client.RequestAsync(new("project",ProjectAction:new("inspect_transfer",RequestId:id,ActorId:transfer.Request.Scope!.SenderId)),lifetime.Token)).Project!.Partial!;
                    Presentation.Send(new { type="operation-diagnostic", id=id.ToString("D"), text=partial.Exists ? $"Fichier partiel conservé : {partial.Bytes:N0} octets · {partial.RelativePath}. Nettoyage disponible dans la console technique." : "Aucun fichier partiel conservé." }); break;
                case "session-workspaces-save":
                    var editedSession = Sessions.FirstOrDefault(item => item.Id == id);
                    if (editedSession?.WorkspaceConfiguration is null || !Supports(editedSession, RelayCapabilities.ManageSession))
                        throw new RelayException("capability_denied", "Session workspace management is unavailable.", false);
                    if (!Guid.TryParse(Value(message, "changeId"), out var changeId) ||
                        !message.TryGetProperty("expectedRevision", out var revision) || !revision.TryGetInt64(out var expected) ||
                        !message.TryGetProperty("workspaceIds", out var folders) || folders.ValueKind != JsonValueKind.Array)
                        throw new RelayException("invalid_request", "Invalid workspace change.", false);
                    var workspaceIds = folders.EnumerateArray().Select(element => element.GetGuid()).ToArray();
                    await client.RequestAsync(new("project", ProjectAction: new("set_session_workspaces", SessionId: id,
                        ActorId: editedSession.Scope.SenderId, WorkspaceChange: new(changeId, expected, workspaceIds))), lifetime.Token);
                    await Reload(true);
                    Notice("Dossiers enregistrés. Consultez l’état d’application dans la session.");
                    break;
                case "session-control":
                case "inspect-session":
                    var session = Sessions.FirstOrDefault(item => item.Id == id) ?? throw new RelayException("not_found","Session unavailable");
                    var inspect = action == "inspect-session";
                    if (!Supports(session,inspect ? "session.inspect" : RelayCapabilities.ManageSession)) throw new RelayException("capability_denied","Permission unavailable");
                    var control = Value(message,"control") ?? "";
                    if (!inspect && control is not ("close" or "reopen") && !(control.StartsWith("rename:",StringComparison.Ordinal) && control.Length is > 7 and <= 127)) throw new RelayException("invalid_control","Unsupported action");
                    Notice(inspect ? "Inspection explicite en cours…" : "Modification de la session en cours…");
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(180));
                        var reply = (await client.RequestAsync(new("project",ProjectAction:new(inspect ? "get_session" : "control_session",SessionId:id,ActorId:session.Scope.SenderId,Control:inspect ? "inspect" : control)),timeout.Token)).Project!;
                        if (reply.Session is { } updated)
                        {
                            var records = observations[session.Scope.ProjectId]; var index = records.Sessions.FindIndex(item=>item.Id==id);
                            if (index>=0) { records.Sessions[index]=updated; records.Revision++; }
                        }
                    }
                    await Reload(true);
                    Presentation.Send(new {type="action-result",action,id,success=true,text="Session actualisée."}); break;
                case "interrupt-operation":
                    var operation = Operations.FirstOrDefault(item=>item.Request.Id==id) ?? throw new RelayException("not_found","Operation unavailable");
                    var owner = Sessions.FirstOrDefault(item=>item.Id==operation.Request.SessionId);
                    if (owner is null || !Supports(owner,RelayCapabilities.ManageSession) || operation.State is not ("pending" or "running")) throw new RelayException("capability_denied","Interruption unavailable");
                    await client.RequestAsync(new("project",ProjectAction:new("control_session",SessionId:owner.Id,ActorId:owner.Scope.SenderId,Control:"interrupt")),lifetime.Token);
                    await Reload(true); Notice("Interruption demandée ; consultez l’état confirmé."); break;
                case "legacy-history": using (var archive = new LegacyHistoryWindow(data)) archive.ShowDialog(this); break;
                case "open-console": OpenConsole(); break;
                case "edit-projects": await EditProjects(); break;
                case "quit": QuitRequested?.Invoke(this,EventArgs.Empty); break;
                default: Notice("Cette action n’est pas disponible."); break;
            }
        }
        catch (OperationCanceledException) when (released) { }
        catch (Exception error) when (!released)
        {
            success = false;
            failureNotice = error is IOException && reviews.Warning is not null ? reviews.Warning : UserMessages.Error(error);
            unconfirmed = action is "mark-reviewed" or "close-mcp" or "session-control" or "interrupt-operation" or "edit-projects" &&
                error is OperationCanceledException or TimeoutException or IOException or RelayException { EffectsPossible: true };
            if (unconfirmed) failureNotice += " Résultat à vérifier. Actualisez l’état avant de réessayer.";
            if (call is null) Presentation.Send(new { type = "action-result", action, id, success = false, text = failureNotice });
            if (error is RelayException { Code: "review_stale" }) await Reload(true);
        }
        finally
        {
            if (identity is { } completed) activeActions.Remove(completed);
            if (!released && call is not null) Presentation.Send(new { type = "action-complete", call, success, unconfirmed, error = failureNotice });
        }
    }
}
