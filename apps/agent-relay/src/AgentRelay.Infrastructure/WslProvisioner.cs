using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public static class WslProvisioner
{
    public static async Task<WslProfile> PrepareSessionAsync(string dataDirectory, Guid sessionId, WslProfile template, CancellationToken token, SessionDefinition? definition = null)
    {
        var output = Path.Combine(dataDirectory, "prepared", "session-" + sessionId.ToString("N"));
        var arguments = ProvisioningArguments(output, template.Distribution, template.User);
        arguments.AddRange(["--session-id", sessionId.ToString("D")]);
        if (definition is not null)
        {
            arguments.AddRange(["--workspace", definition.Workspace.Location, "--client", template.Client,
                "--binding", RelayJson.Serialize(new { definition.Scope.ProjectId, definition.Scope.SenderId, definition.Scope.RecipientId, SessionId = definition.Id })]);
        }
        if (template.NativeExecutable is not null) arguments.AddRange(["--executable", template.NativeExecutable]);
        var result = await LocalProcess.RunAsync("python.exe", arguments, null, TimeSpan.FromSeconds(80), token);
        if (result.ExitCode != 0) throw new RelayException("session_setup_failed", "Dedicated session preparation failed: " + result.Error);
        return new SettingsStore(output).Load().Profiles.Single(profile => profile.Client == template.Client) with
        { Id = template.Id, Name = template.Name, AllowLocalWork = template.AllowLocalWork };
    }

    public static async Task<RelaySettings> PrepareAsync(string dataDirectory, string distribution, string user, CancellationToken token)
    {
        var output = Path.Combine(dataDirectory, "prepared", Guid.NewGuid().ToString("N"));
        var result = await LocalProcess.RunAsync("python.exe", ProvisioningArguments(output, distribution, user),
            null, TimeSpan.FromSeconds(40), token);
        if (result.ExitCode != 0) throw new IOException("WSL preparation failed: " + result.Error);
        var settings = new SettingsStore(output).Load();
        SettingsStore.Validate(settings);
        var suffix = Path.GetFileName(output)[..8];
        return settings with { Profiles = settings.Profiles.Select(profile => profile with { Id = profile.Id + "-" + suffix }).ToArray() };
    }

    private static List<string> ProvisioningArguments(string output, string distribution, string user) =>
        ["-B", RuntimePaths.WindowsExtendedPath(Path.Combine(AppContext.BaseDirectory, "tools", "provision-wsl.py")),
            "--output", RuntimePaths.WindowsExtendedPath(output), "--distribution", distribution, "--user", user];
}
