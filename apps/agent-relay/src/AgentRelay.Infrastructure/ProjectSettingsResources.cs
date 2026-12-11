using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed partial class ProjectSettingsStore
{
    internal ProjectSetupView ReadSetup(CallerIdentity caller, Guid project)
    {
        var config = Load();
        DemandProjectManager(config, caller, project);
        var members = config.Memberships.Where(item => item.ProjectId == project).ToArray();
        return new(members.Select(member => ParticipantView(config.Endpoints.Single(item => item.Id == member.EndpointId), member)).ToArray(),
            config.Workspaces.Where(item => item.ManagedProjectId == project ||
                members.Any(member => member.Workspaces.Any(access => access.WorkspaceId == item.Id))).Select(WorkspaceView).ToArray());
    }

    internal async Task<ProjectParticipantView> PutParticipantAsync(CallerIdentity caller, Guid project, Guid id,
        ProjectParticipantChange change, ProjectResources resources, CancellationToken token)
    {
        var name = ProjectResources.Name(change.Name);
        if (change.Role is not ("main" or "secondary" or "reviewer" or "observer"))
            throw new RelayException("invalid_request", "Select a project participant role.", false);
        using var lease = WriteLease();
        var config = Load();
        DemandProjectManager(config, caller, project);
        var requested = await resources.EndpointAsync(project, id, name, change.Environment, token);
        var previous = config.Endpoints.SingleOrDefault(item => item.Id == id);
        if (previous is not null && (previous.ManagedProjectId != project || previous.AdapterId != requested.AdapterId ||
            previous.BindingId != requested.BindingId))
            throw new RelayException("project_participant_scope_conflict", "This participant is retained in another scope or environment.", false);
        var member = config.Memberships.SingleOrDefault(item => item.ProjectId == project && item.EndpointId == id);
        if (previous == requested && member?.Role == change.Role) return ParticipantView(requested, member);
        DemandRevision(previous is null || member is null ? "new" : ParticipantView(previous, member).Revision, change.ExpectedRevision);
        member = member is null ? new(project, id, change.Role, [], []) : member with { Role = change.Role };
        if (requested.AdapterId == "wsl-agent" && member.NativeConnectionId is null)
        {
            var connections = new ConnectionStore(dataDirectory);
            var binding = ProjectOnboarding.Identity("native-participant", project, id);
            var retained = await connections.FindBindingAsync(binding, token);
            if (retained is null) await connections.CreateAsync(binding, id, [project], false, token);
            else await connections.DemandParticipantBindingAsync(binding, id, project, token);
            member = member with { NativeConnectionId = binding };
        }
        var updated = config with { Endpoints = [..config.Endpoints.Where(item => item.Id != id), requested],
            Memberships = [..config.Memberships.Where(item => item.EndpointId != id || item.ProjectId != project), member] };
        ProjectPolicy.Validate(updated);
        SaveCore(updated);
        return ParticipantView(requested, member);
    }

    internal async Task<ProjectWorkspaceView> PutWorkspaceAsync(CallerIdentity caller, Guid project, Guid id, Guid endpointId,
        ProjectWorkspaceChange change, ProjectResources resources, CancellationToken token)
    {
        var name = ProjectResources.Name(change.Name);
        var initial = Load();
        DemandProjectManager(initial, caller, project);
        var endpoint = SelectManagedEndpoint(initial, project, endpointId);
        var previous = SelectWorkspace(initial, project, id, endpointId);
        if (previous?.Name == name) return WorkspaceView(previous);
        DemandRevision(previous is null ? "new" : WorkspaceView(previous).Revision, change.ExpectedRevision);
        var requested = previous is null ? await resources.WorkspaceAsync(project, id, endpoint, name, token) : previous with { Name = name };

        using var lease = WriteLease();
        var config = Load();
        DemandProjectManager(config, caller, project);
        if (SelectManagedEndpoint(config, project, endpointId) != endpoint)
            throw new RelayException("state_conflict", "The workspace participant changed. Read the current project setup.", false);
        previous = SelectWorkspace(config, project, id, endpointId);
        if (previous == requested) return WorkspaceView(previous);
        DemandRevision(previous is null ? "new" : WorkspaceView(previous).Revision, change.ExpectedRevision);
        var owner = SelectMembership(config, project, caller.EndpointId);
        var updated = config with { Workspaces = [..config.Workspaces.Where(item => item.Id != id), requested],
            Memberships = previous is null ? config.Memberships.Select(member => member == owner ?
                member with { Workspaces = [..member.Workspaces, new(id, true, true, true)] } : member).ToArray() : config.Memberships };
        ProjectPolicy.Validate(updated);
        SaveCore(updated);
        return WorkspaceView(requested);
    }

    internal void EnsureInvitedParticipant(ProjectConfiguration config, Guid project, Guid endpoint)
    {
        if (config.Memberships.Any(member => member.ProjectId == project && member.EndpointId == endpoint)) return;
        DemandInvitedParticipant(config, project, endpoint);
        var updated = config with { Memberships = [..config.Memberships, new(project, endpoint, "observer", [], [])] };
        ProjectPolicy.Validate(updated);
        SaveCore(updated);
    }

    internal void DemandInvitedParticipant(ProjectConfiguration config, Guid project, Guid endpoint)
    {
        if (!config.Projects.Any(item => item.Id == project && item.Enabled && !item.ArchiveRequested) ||
            !config.Endpoints.Any(item => item.Id == endpoint))
            throw new RelayException("project_invitation_invalid", "The invited connection cannot be used in this project.", false);
    }

    private static RelayEndpoint SelectManagedEndpoint(ProjectConfiguration config, Guid project, Guid id) =>
        config.Endpoints.SingleOrDefault(item => item.Id == id && item.ManagedProjectId == project) ??
        throw new RelayException("capability_denied", "Select a participant allocated inside this project.", false);

    private static RelayWorkspace? SelectWorkspace(ProjectConfiguration config, Guid project, Guid id, Guid endpoint)
    {
        var workspace = config.Workspaces.SingleOrDefault(item => item.Id == id);
        if (workspace is not null && (workspace.ManagedProjectId != project || workspace.EndpointId != endpoint))
            throw new RelayException("capability_denied", "The workspace is retained in another scope.", false);
        return workspace;
    }

    private static ProjectParticipantView ParticipantView(RelayEndpoint endpoint, ProjectMembership member) =>
        new(endpoint with { BindingId = "protected" }, member.Role, ProjectResources.Revision(new { endpoint, member.Role }));

    private static ProjectWorkspaceView WorkspaceView(RelayWorkspace workspace) => new(workspace, ProjectResources.Revision(workspace));

    private static void DemandRevision(string current, string expected)
    {
        if (!string.Equals(current, expected, StringComparison.Ordinal))
            throw new RelayException("state_conflict", "Project configuration changed. Read the current revision before retrying.", false);
    }
}
