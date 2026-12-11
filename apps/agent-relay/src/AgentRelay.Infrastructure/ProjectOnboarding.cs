using System.Security.Cryptography;
using System.Text;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record ProjectLinkView(Guid ProjectId, Guid ConnectionId, string State);
internal sealed record ProjectCreation(Guid ProjectId, Guid ConnectionId, Guid EndpointId, string Name);
internal sealed record ProjectLink(Guid ProjectId, Guid ConnectionId, Guid EndpointId, bool Accepted, bool Revoked = false);

/// <summary>Persists creation intent and delegates project membership without modifying the original connection.</summary>
internal sealed class ProjectOnboarding(string data)
{
    private readonly RelayDatabase database = new(data);
    private readonly ProjectSettingsStore settings = new(data);
    private SqliteDocuments<ProjectCreation> Creations => new(database, "project_creations");
    private SqliteDocuments<ProjectLink> Links => new(database, "project_links");

    internal async Task<ProjectReply> CreateAsync(AuthenticatedConnection connection, Guid request, string? name, CancellationToken token)
    {
        DemandParticipant(connection);
        name = name?.Trim();
        if (request == Guid.Empty || string.IsNullOrEmpty(name) || name.Length > 200 || name.Any(char.IsControl))
            throw new RelayException("invalid_request", "Provide a request ID and a readable project name.", false);
        var creation = new ProjectCreation(Identity("create", connection.ConnectionId, request), connection.ConnectionId, connection.Caller.EndpointId, name);
        using var lease = settings.WriteLease();
        var existing = await Creations.FindAsync(creation.ProjectId, token);
        var project = settings.Load().Projects.SingleOrDefault(item => item.Id == creation.ProjectId);
        if (existing is not null && existing != creation || existing is null && project is not null)
            throw new RelayException("project_creation_conflict", "This request already has different retained project data.", false);
        if (existing is null) await Creations.SaveAsync(creation.ProjectId, creation, token);
        project = settings.EnsureCreatedProject(creation);
        var link = new ProjectLink(project.Id, connection.ConnectionId, connection.Caller.EndpointId, true);
        await Links.SaveAsync(Identity("link", link.ConnectionId, link.ProjectId), link, token);
        return new(Project: project, ProjectLink: View(link));
    }

    internal async Task<ProjectLinkView> InviteAsync(AuthenticatedConnection actor, Guid project, Guid target, CancellationToken token)
    {
        DemandParticipant(actor);
        using var lease = settings.WriteLease();
        var config = settings.Load();
        settings.DemandProjectManager(config, actor.Caller, project);
        var connection = await new ConnectionStore(data).FindBindingAsync(target, token);
        if (connection is not { Administrator: false, Revoked: false })
            throw new RelayException("project_invitation_invalid", "The invitation requires an active participant connection.", false);
        settings.DemandInvitedParticipant(config, project, connection.EndpointId);
        var id = Identity("link", target, project);
        var existing = await Links.FindAsync(id, token);
        var invitation = existing is not null && !existing.Revoked ? existing : new(project, target, connection.EndpointId, false);
        await Links.SaveAsync(id, invitation, token);
        return View(invitation);
    }

    internal async Task<ProjectLinkView> AttachAsync(AuthenticatedConnection connection, Guid project, CancellationToken token)
    {
        DemandParticipant(connection);
        using var lease = settings.WriteLease();
        if (connection.Caller.ProjectIds.Contains(project))
            return new(project, connection.ConnectionId, "attached");
        var id = Identity("link", connection.ConnectionId, project);
        var invitation = await Links.FindAsync(id, token);
        if (invitation?.EndpointId != connection.Caller.EndpointId || invitation.Revoked)
            throw new RelayException("project_invitation_required", "Ask the project responsible to invite your connection.", false);
        settings.EnsureInvitedParticipant(settings.Load(), project, connection.Caller.EndpointId);
        invitation = invitation with { Accepted = true };
        await Links.SaveAsync(id, invitation, token);
        return View(invitation);
    }

    internal async Task<ProjectLinkView> RevokeAsync(AuthenticatedConnection actor, Guid project, Guid target, CancellationToken token)
    {
        DemandParticipant(actor);
        using var lease = settings.WriteLease();
        settings.DemandProjectManager(settings.Load(), actor.Caller, project);
        if (target == actor.ConnectionId)
            throw new RelayException("capability_denied", "A responsible participant cannot revoke its acting connection.", false);
        var original = await new ConnectionStore(data).FindBindingAsync(target, token);
        if (original?.ProjectIds.Contains(project) == true)
            throw new RelayException("project_connection_managed_externally", "The original connection grant uses the existing maintenance procedure.", false);
        var id = Identity("link", target, project);
        var link = await Links.FindAsync(id, token) ?? throw new RelayException("not_found", "No invitation exists for this project and connection.", false);
        link = link with { Accepted = false, Revoked = true };
        await Links.SaveAsync(id, link, token);
        return View(link);
    }

    internal static async Task<Guid[]> ProjectsAsync(RelayDatabase database, ConnectionBinding binding, CancellationToken token)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT payload FROM project_links
            WHERE json_extract(payload,'$.connectionId')=$connection AND json_extract(payload,'$.accepted')=1
                AND coalesce(json_extract(payload,'$.revoked'),0)=0
            """;
        command.Parameters.AddWithValue("$connection", binding.Id.ToString("D"));
        using var rows = await command.ExecuteReaderAsync(token);
        var projects = binding.ProjectIds.ToHashSet();
        while (await rows.ReadAsync(token))
        {
            var link = RelayJson.Deserialize<ProjectLink>(rows.GetString(0));
            if (link.EndpointId == binding.EndpointId) projects.Add(link.ProjectId);
        }
        return projects.ToArray();
    }

    internal static Guid Identity(string domain, Guid scope, Guid request) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"agent-relay/{domain}/{scope:D}/{request:D}")).AsSpan(0, 16));

    private static ProjectLinkView View(ProjectLink link) =>
        new(link.ProjectId, link.ConnectionId, link.Revoked ? "revoked" : link.Accepted ? "attached" : "invited");

    internal static void DemandParticipant(AuthenticatedConnection connection)
    {
        if (connection.Administrator || connection.ConnectionId == Guid.Empty)
            throw new RelayException("capability_denied", "Use an authenticated participant connection.", false);
    }
}
