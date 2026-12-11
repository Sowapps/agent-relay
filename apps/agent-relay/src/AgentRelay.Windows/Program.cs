using AgentRelay.Core;
using AgentRelay.Infrastructure;

namespace AgentRelay.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        try
        {
            if (arguments.FirstOrDefault() == "seal-github-credential")
                return GitHubCredentialCommand.Run(arguments);
            var options = LaunchOptions.Parse(arguments);
            if (options.Mode is "mcp" or "mcp-worker" or "mcp-stable-worker" or "mcp-contract" or "mcp-operations" or "portable-layout" or "startup-entry" or "maintenance-idle" or "wsl-maintenance" or "installation-update" or "mcp-connections" or "github-connector")
            {
                Console.InputEncoding = new System.Text.UTF8Encoding(false);
                Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            }
            return options.Mode == "tray" ? RunTray(options) : RunClientAsync(options).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            if (arguments.FirstOrDefault() == "installation-resume")
            {
                var index = Array.IndexOf(arguments, "--data-dir");
                _ = InstallationUpdateDiagnostics.Capture(index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null, error);
                return 1; // Detached continuation never writes into an inherited MCP stream.
            }
            if (arguments.FirstOrDefault() == "installation-update")
            {
                var index = Array.IndexOf(arguments, "--data-dir");
                var data = index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
                Console.Error.WriteLine(RelayJson.Serialize(InstallationUpdateDiagnostics.Capture(data, error)));
                return 1;
            }
            var code = error is RelayException relay ? relay.Code : error is OperationCanceledException ? "unavailable_or_timeout" : "application_error";
            Console.Error.WriteLine(RelayJson.Serialize(new RelayFailure(code, error.Message, (error as RelayException)?.EffectsPossible)));
            return 1;
        }
    }

    private static async Task<int> RunClientAsync(LaunchOptions options)
    {
        if (options.Mode == "github-connector") return await GitHubConnectorCommand.RunAsync(options);
        if (options.Mode == "mcp-connections")
        {
            var query = options.InputFile is null ? new McpConnectionQuery()
                : RelayJson.Deserialize<McpConnectionQuery>(AgentRelay.Protocol.McpPrivateFiles.ReadText(options.InputFile, 16384));
            if (query is null) throw new ArgumentException("Connection query cannot be null.");
            Console.WriteLine(RelayJson.Serialize(McpConnectionInspection.Capture(options.DataDirectory, query)));
            return 0;
        }
        if (options.Mode == "installation-resume") return await InstallationUpdateRecovery.ContinueAsync(options.DataDirectory, CancellationToken.None);
        if (options.Mode == "installation-update")
        {
            var request = RelayJson.Deserialize<InstallationUpdateRequest>(await Console.In.ReadToEndAsync());
            if (!string.Equals(Path.GetFullPath(request.Data), options.DataDirectory, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The update request and selected data scope disagree.");
            if (request.Action == "report-error")
            {
                Console.WriteLine(RelayJson.Serialize(InstallationUpdateDiagnostics.Capture(options.DataDirectory,
                    request.Failure ?? throw new ArgumentException("Missing adapter failure details."))));
                return 0;
            }
            if (request.Action == "read-error")
            {
                Console.WriteLine(RelayJson.Serialize(InstallationUpdateDiagnostics.Read(options.DataDirectory,
                    request.Candidate ?? throw new ArgumentException("Missing diagnostic identifier."))));
                return 0;
            }
            if (request.LegacyHost is not null && request.Action != "prepare-initial")
                throw new ArgumentException("Legacy process proof is only accepted for explicit initial preparation.");
            var update = new InstallationUpdate(request.Installation, request.Data, legacyHost: request.LegacyHost);
            Console.WriteLine(RelayJson.Serialize(request.Action == "start-resume" ? InstallationUpdateRecovery.Start(request.Data) ?? update.Run("status") : update.Run(request.Action, request.Candidate)));
            return 0;
        }
        if (options.Mode == "wsl-maintenance")
        {
            var request = RelayJson.Deserialize<WslMaintenanceRequest>(await Console.In.ReadToEndAsync());
            var result = await WslMaintenance.RunAsync(request, CancellationToken.None);
            Console.WriteLine(RelayJson.Serialize(result));
            return result.TimedOut || result.ExitCode != 0 ? 1 : 0;
        }
        if (options.Mode == "maintenance-idle")
        {
            await SqliteWorkStore.DemandIdleAsync(options.DataDirectory, options.AllowUninitialized, CancellationToken.None);
            Console.WriteLine(RelayJson.Serialize(new { idle = true }));
            return 0;
        }
        if (options.Mode == "startup") { StartupRegistration.Launch(options.DataDirectory, options.LifetimeMilliseconds); return 0; }
        if (options.Mode == "startup-entry")
        {
            RuntimePaths.DemandPrivatePath(Path.Combine(options.DataDirectory, "mcp-runtime.json"));
            var snapshot = options.Apply
                ? StartupRegistration.Change(options.DataDirectory, RelayJson.Deserialize<StartupEntryChange>(await Console.In.ReadToEndAsync()))
                : StartupRegistration.Capture(options.DataDirectory);
            Console.WriteLine(RelayJson.Serialize(snapshot));
            return 0;
        }
        if (options.Mode == "startup-transfer")
        {
            var result = StartupPreferenceTransfer.Run(options.DataDirectory, options.PreviousDataDirectory!, options.Apply);
            Console.WriteLine(RelayJson.Serialize(result));
            return 0;
        }
        if (options.Mode is "startup-enable" or "startup-disable" or "startup-status")
        {
            var preference = new WindowsStartupPreference(options.DataDirectory);
            var state = options.Mode == "startup-status" ? preference.Read() : preference.Set(options.Mode == "startup-enable");
            Console.WriteLine(RelayJson.Serialize(state)); return 0;
        }
        if (options.Mode == "initialize") { await PortableConfiguration.InitializeAsync(options.DataDirectory, options.ConnectionId); return 0; }
        if (options.Mode == "mcp-contract") { Console.WriteLine(RelayJson.Serialize(McpIdentity.Current)); return 0; }
        if (options.Mode == "mcp-operations") { Console.WriteLine(RelayJson.Serialize(McpToolCatalog.Manifest)); return 0; }
        if (options.Mode == "portable-layout") { Console.WriteLine(RelayJson.Serialize(McpTransportInstallation.PortableLayout(RuntimePaths.InstallationRoot() ?? throw new IOException("Installation ownership missing.")))); return 0; }
        if (options.Mode is "mcp-worker" or "mcp-stable-worker")
        {
            var startup = string.Equals(Path.GetFileName(Environment.ProcessPath), "AgentRelay.Windows.exe", StringComparison.OrdinalIgnoreCase)
                ? new RelayHostStartup(options.DataDirectory, () => StartupRegistration.ResolveRuntime(options.DataDirectory)) : null;
            await McpFacade.RunAsync(options.DataDirectory, options.ConnectionId, startup, options.Mode == "mcp-stable-worker");
            return 0;
        }
        if (options.Mode == "mcp") { await McpBroker.RunAsync(options.DataDirectory, options.ConnectionId); return 0; }
        if (options.Mode == "admin")
        {
            if (options.InputFile is null) throw new ArgumentException("Administrative maintenance requires an explicit input file.");
            var text = await File.ReadAllTextAsync(options.InputFile);
            var request = RelayJson.Deserialize<PipeRequest>(text);
            if (request.Operation is not ("configure_projects" or "connection" or "configure"))
                throw new ArgumentException("Only explicit technical settings, project configuration and connection maintenance are accepted.");
            Directory.CreateDirectory(options.DataDirectory);
            FileStream? ownership = null;
            try { ownership = RelayLocation.OpenHostOwnership(options.DataDirectory); }
            catch (IOException) { /* Host owns the directory: use its authenticated administrative route. */ }
            if (ownership is null)
            {
                Console.WriteLine(RelayJson.Serialize(await new RelayPipeClient(options.DataDirectory).RequestAsync(request, CancellationToken.None))); return 0;
            }
            using (ownership)
            {
                var connections = new ConnectionStore(options.DataDirectory); connections.EnsureAdministrator();
                if (request.Operation == "configure")
                {
                    if (request.Configuration is null) throw new ArgumentException("Expected full technical settings.");
                    var settings = new SettingsStore(options.DataDirectory);
                    settings.Save(request.Configuration);
                    Console.WriteLine(RelayJson.Serialize(new PipeResponse(Configuration: settings.Load())));
                    return 0;
                }
                Console.WriteLine(RelayJson.Serialize(await ProjectMaintenance.ApplyAsync(options.DataDirectory, request, CancellationToken.None))); return 0;
            }
        }

        if (options.Mode == "prepare")
        {
            var store = new SettingsStore(options.DataDirectory);
            var existing = store.Load();
            var distribution = existing.Profiles.FirstOrDefault()?.Distribution ?? "Ubuntu-24.04";
            var user = existing.Profiles.FirstOrDefault()?.User ?? "sowapps";
            var prepared = await WslProvisioner.PrepareAsync(options.DataDirectory, distribution, user, CancellationToken.None);
            var combined = new RelaySettings(1, existing.Profiles.Concat(prepared.Profiles).ToArray(), existing.MaximumConcurrency, existing.Transfers);
            store.Save(combined);
            Console.WriteLine(RelayJson.Serialize(combined));
            return 0;
        }
        var client = new RelayPipeClient(options.DataDirectory);
        if (options.Mode is not ("send" or "read"))
        {
            var request = options.Mode switch
            {
                "submit" => new PipeRequest("submit", Work: new(options.Id ?? Guid.NewGuid(), options.Profile ?? "", options.Kind ?? "message", options.Message ?? "", options.Command)),
                "result" => new PipeRequest("result", RequestId: options.Id),
                "history" => new PipeRequest("history"),
                "inbox" => new PipeRequest("refresh_inbox"),
                "profiles" => new PipeRequest("configuration"),
                "deployment-quiesce" => new PipeRequest("deployment_quiesce"),
                "start-profile" => new PipeRequest("start_profile", ProfileId: options.Profile),
                _ => throw new ArgumentException("Unknown client mode.")
            };
            Console.WriteLine(RelayJson.Serialize(await client.RequestAsync(request, CancellationToken.None)));
            return 0;
        }
        var exchange = options.Mode == "send"
            ? await client.SendAsync(LocalDemo.Message(options.Message!, options.Id), CancellationToken.None)
            : await client.ReadAsync(options.Id!.Value, CancellationToken.None);
        Console.WriteLine(RelayJson.Serialize(exchange));
        return 0;
    }

    private static int RunTray(LaunchOptions options)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        void Report(Exception error)
        {
            try { File.AppendAllText(Path.Combine(options.DataDirectory, "diagnostics.log"), $"{DateTimeOffset.UtcNow:o} {error}\n"); }
            catch (IOException) { Console.Error.WriteLine(error); }
        }
        RelayRuntime runtime;
        try { runtime = RelayRuntime.Start(options.DataDirectory, Report, options.OnDemand); }
        catch (RelayAlreadyRunningException)
        {
            if (options.Show) new RelayPipeClient(options.DataDirectory).RequestAsync(new("show_window"), CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        }
        try
        {
            using var context = new TrayContext(options, runtime.Completion);
            runtime.ShowWindowRequested += context.RequestOpen;
            try { Application.Run(context); }
            finally { runtime.ShowWindowRequested -= context.RequestOpen; }
            return context.HostFailed ? 1 : 0;
        }
        finally { runtime.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
}
