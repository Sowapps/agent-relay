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
internal sealed class ProjectResources(string data, SettingsStore technical, ProjectEnvironmentRequests requests)
{
    private sealed record Environment(ProjectEnvironmentView View, string Binding, WslProfile? Wsl = null);

    private async Task<Environment[]> AvailableAsync(Guid project, CancellationToken token)
    {
        var settings = technical.Load();
        var roots = await requests.RootsAsync(project, settings.Profiles, token);
        var profiles = settings.Profiles.Select(profile => roots.TryGetValue(profile.Id, out var root)
            ? profile with { ProjectWorkspaceRoot = root } : profile);
        return [
            new(new("local", "local-files", "Local project files"), "local"),
            ..profiles.Where(item => item.ProjectWorkspaceRoot is not null || SupportsManagedRoot(item)).Select(item =>
                new Environment(new("wsl:" + item.Id, item.Client == "command" ? "wsl-command" : "wsl-agent", item.Name), item.Id, item)),
            ..(settings.WindowsCommands ?? []).Where(item => item.AllowProjectBinding).Select(item =>
                new Environment(new("windows:" + item.Id, "windows-command", item.Id), item.Id))
        ];
    }

    internal async Task<ProjectEnvironmentView[]> EnvironmentsAsync(Guid project, CancellationToken token) =>
        (await AvailableAsync(project, token)).Select(item => item.View).ToArray();

    internal async Task<RelayEndpoint> EndpointAsync(Guid project, Guid id, string name, string environment, CancellationToken token)
    {
        var selected = (await AvailableAsync(project, token)).SingleOrDefault(item => item.View.Id == environment) ??
            throw new RelayException("project_environment_unavailable", "Select an available project environment.", false);
        return new(id, name, selected.View.Adapter, selected.Binding, project);
    }

    internal async Task<RelayWorkspace> WorkspaceAsync(Guid project, Guid id, RelayEndpoint endpoint, string name, CancellationToken token)
    {
        if (endpoint.ManagedProjectId != project)
            throw new RelayException("capability_denied", "Workspace allocation requires a participant created in this project.", false);
        var environment = (await AvailableAsync(project, token)).SingleOrDefault(item => item.View.Adapter == endpoint.AdapterId && item.Binding == endpoint.BindingId) ??
            throw new RelayException("project_environment_unavailable", "The participant's environment is no longer available for allocation.", false);
        string location;
        if (environment.Wsl is { } wsl)
        {
            var root = wsl.ProjectWorkspaceRoot ?? await PrepareManagedRootAsync(wsl, project, token);
            if (!ValidWslRoot(root))
                throw new RelayException("project_environment_unavailable", "The registered WSL workspace root is invalid.", false);
            await DemandCanonicalWslPathAsync(wsl, root, token);
            location = root + "/" + project.ToString("N") + "-" + id.ToString("N");
            await EnsurePrivateWslDirectoryAsync(wsl, location, token);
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

    internal static bool SupportsManagedRoot(WslProfile profile) =>
        profile.User != "root" && profile.Client is "codex" or "claude";

    private static async Task<string> PrepareManagedRootAsync(WslProfile profile, Guid project, CancellationToken token)
    {
        var account = await WslAsync(profile, ["/usr/bin/getent", "passwd", profile.User], token);
        var fields = account.Output.TrimEnd('\r', '\n').Split(':');
        if (account.ExitCode != 0 || fields.Length != 7 || fields[0] != profile.User ||
            !uint.TryParse(fields[2], out var uid) || uid == 0 || !ValidWslRoot(fields[5]))
            throw new RelayException("project_environment_unavailable",
                "The registered WSL account must have a non-root identity and a usable home directory.", false);

        var home = fields[5];
        await DemandCanonicalWslPathAsync(profile, home, token);
        var parent = home + "/.agent-relay-workspaces";
        await EnsurePrivateWslDirectoryAsync(profile, parent, token);
        return await PrepareProjectRootAsync(profile, project, parent, token);
    }

    internal static async Task<string> PrepareProjectRootAsync(WslProfile profile, Guid project, string? parent, CancellationToken token)
    {
        if (parent is null || !ValidWslRoot(parent) || !ValidWslRoot(parent + "/agent-relay-" + project.ToString("N") + "-" + profile.Id))
            throw new RelayException("invalid_request", "The host administrator must choose an existing canonical WSL workspace parent.", false);
        await DemandCanonicalWslPathAsync(profile, parent, token);
        var root = parent + "/agent-relay-" + project.ToString("N") + "-" + profile.Id;
        await EnsurePrivateWslDirectoryAsync(profile, root, token);
        return root;
    }

    private static async Task EnsurePrivateWslDirectoryAsync(WslProfile profile, string path, CancellationToken token)
    {
        _ = await WslAsync(profile, ["/usr/bin/mkdir", "-m", "700", "--", path], token);
        await DemandCanonicalWslPathAsync(profile, path, token);
        var uid = await WslAsync(profile, ["/usr/bin/id", "-u"], token);
        var access = await WslAsync(profile, ["/usr/bin/stat", "--format=%u:%a:%F", "--", path], token);
        if (uid.ExitCode != 0 || access.ExitCode != 0 || access.Output.Trim() != uid.Output.Trim() + ":700:directory")
            throw new RelayException("workspace_unavailable", "The allocated WSL directory must be private and owned by its registered user.", false);
    }

    private static async Task DemandCanonicalWslPathAsync(WslProfile profile, string path, CancellationToken token)
    {
        var result = await WslAsync(profile, ["/usr/bin/realpath", "--canonicalize-existing", "--", path], token);
        if (result.ExitCode != 0 || result.Output.TrimEnd('\r', '\n') != path)
            throw new RelayException("workspace_unavailable", "The allocated WSL path must resolve to its registered location.", false);
    }

    private static Task<ProcessOutput> WslAsync(WslProfile profile, string[] arguments, CancellationToken token) =>
        LocalProcess.RunAsync("wsl.exe", ["-d", profile.Distribution, "-u", profile.User, "--exec", "/usr/bin/env", "LC_ALL=C", ..arguments],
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
