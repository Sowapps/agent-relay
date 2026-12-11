using AgentRelay.Core;
using AgentRelay.Protocol;

namespace AgentRelay.Infrastructure;

public sealed record ProjectEnvironmentView(string Id, string Adapter, string Name);
public sealed record ProjectParticipantView(RelayEndpoint Endpoint, string Role, string Revision);
public sealed record ProjectWorkspaceView(RelayWorkspace Workspace, string Revision);
public sealed record ProjectSetupView(ProjectParticipantView[] Participants, ProjectWorkspaceView[] Workspaces);
public sealed record ProjectParticipantChange(string Name, string Role, string Environment, string ExpectedRevision);
public sealed record ProjectWorkspaceChange(string Name, string ExpectedRevision);

/// <summary>Allocates only relay-owned directories in explicitly available environments.</summary>
internal sealed class ProjectResources(string data, SettingsStore technical)
{
    private sealed record Environment(ProjectEnvironmentView View, string Binding, WslProfile? Wsl = null);

    private Environment[] Available()
    {
        var settings = technical.Load();
        return [
            new(new("local", "local-files", "Local project files"), "local"),
            ..settings.Profiles.Where(item => item.ProjectWorkspaceRoot is not null).Select(item =>
                new Environment(new("wsl:" + item.Id, item.Client == "command" ? "wsl-command" : "wsl-agent", item.Name), item.Id, item)),
            ..(settings.WindowsCommands ?? []).Where(item => item.AllowProjectBinding).Select(item =>
                new Environment(new("windows:" + item.Id, "windows-command", item.Id), item.Id))
        ];
    }

    internal ProjectEnvironmentView[] Environments() => Available().Select(item => item.View).ToArray();

    internal RelayEndpoint Endpoint(Guid project, Guid id, string name, string environment)
    {
        var selected = Available().SingleOrDefault(item => item.View.Id == environment) ??
            throw new RelayException("project_environment_unavailable", "Select an available project environment.", false);
        return new(id, name, selected.View.Adapter, selected.Binding, project);
    }

    internal async Task<RelayWorkspace> WorkspaceAsync(Guid project, Guid id, RelayEndpoint endpoint, string name, CancellationToken token)
    {
        if (endpoint.ManagedProjectId != project)
            throw new RelayException("capability_denied", "Workspace allocation requires a participant created in this project.", false);
        var environment = Available().SingleOrDefault(item => item.View.Adapter == endpoint.AdapterId && item.Binding == endpoint.BindingId) ??
            throw new RelayException("project_environment_unavailable", "The participant's environment is no longer available for allocation.", false);
        string location;
        if (environment.Wsl is { } wsl)
        {
            var root = wsl.ProjectWorkspaceRoot!;
            if (!ValidWslRoot(root))
                throw new RelayException("project_environment_unavailable", "The registered WSL workspace root is invalid.", false);
            await DemandCanonicalWslPathAsync(wsl, root, token);
            location = root + "/" + project.ToString("N") + "-" + id.ToString("N");
            _ = await WslAsync(wsl, ["/usr/bin/mkdir", "-m", "700", "--", location], token);
            await DemandCanonicalWslPathAsync(wsl, location, token);
            var uid = await WslAsync(wsl, ["/usr/bin/id", "-u"], token);
            var access = await WslAsync(wsl, ["/usr/bin/stat", "--format=%u:%a", "--", location], token);
            if (uid.ExitCode != 0 || access.ExitCode != 0 || access.Output.Trim() != uid.Output.Trim() + ":700")
                throw new RelayException("workspace_unavailable", "The allocated WSL directory must be private and owned by its registered user.", false);
        }
        else
        {
            var root = RuntimePaths.ManagedProjectWorkspaces(data);
            location = Path.Combine(root, project.ToString("N"), id.ToString("N"));
            // Validate every existing ancestor before and after creating the isolated directory.
            _ = FileTransferService.WorkspacePath(location, "workspace-probe");
            Directory.CreateDirectory(location);
            _ = FileTransferService.WorkspacePath(location, "workspace-probe");
        }
        var workspace = new RelayWorkspace(id, endpoint.Id, name, location, ManagedProjectId: project);
        if (environment.Wsl is { } profile)
            await WorkspaceIdentity.VerifyNativeAsync(new RelayDatabase(data), profile, workspace, token);
        return workspace;
    }

    private static async Task DemandCanonicalWslPathAsync(WslProfile profile, string path, CancellationToken token)
    {
        var result = await WslAsync(profile, ["/usr/bin/realpath", "--canonicalize-existing", "--", path], token);
        if (result.ExitCode != 0 || result.Output.TrimEnd('\r', '\n') != path)
            throw new RelayException("workspace_unavailable", "The allocated WSL path must resolve to its registered location.", false);
    }

    private static Task<ProcessOutput> WslAsync(WslProfile profile, string[] arguments, CancellationToken token) =>
        LocalProcess.RunAsync("wsl.exe", ["-d", profile.Distribution, "-u", profile.User, "--exec", ..arguments],
            "", TimeSpan.FromSeconds(10), token);

    internal static string Name(string input)
    {
        var value = input.Trim();
        return value.Length is > 0 and <= 200 && !value.Any(char.IsControl) ? value :
            throw new RelayException("invalid_request", "Provide a readable name.", false);
    }

    internal static bool ValidWslRoot(string path) => path.StartsWith('/') && path.Length is > 1 and <= 400 && !path.EndsWith('/') &&
        path.Split('/').Skip(1).All(part => part.Length > 0 && part is not ("." or "..") && !part.Any(char.IsControl));

    internal static string Revision(object value) => McpStableProtocol.Hash(RelayJson.Serialize(value));
}
