using AgentRelay.Core;
using AgentRelay.Infrastructure;
using AgentRelay.Protocol;

namespace AgentRelay.Windows;

internal static class GitHubConnectorCommand
{
    public static async Task<int> RunAsync(LaunchOptions options)
    {
        var settings = RelayJson.Deserialize<GitHubConnectorSettings>(McpPrivateFiles.ReadText(options.InputFile!, 32_768));
        var mode = options.Kind ?? "status";
        if (mode is not ("status" or "check" or "once" or "run" or "resume"))
            throw new RelayException("github_config_invalid", "Choose status, check, once, run or resume.", false);
        var credential = Environment.GetEnvironmentVariable(GitHubHttpClient.CredentialVariable);
        if (mode != "status" && string.IsNullOrWhiteSpace(credential))
            throw new RelayException("github_credential_missing", "Provide AGENT_RELAY_GITHUB_TOKEN in this process only.", false);
        using var http = GitHubHttpClient.Create(credential ?? "");
        var connector = new GitHubProjectConnector(options.DataDirectory, settings, http);
        if (mode == "status") { Print(connector); return 0; }
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (mode != "run")
            {
                await connector.TickAsync(mode == "resume", stop.Token, mode == "check");
                Print(connector);
                return 0;
            }
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do
            {
                await connector.TickAsync(false, stop.Token);
            } while (await timer.WaitForNextTickAsync(stop.Token));
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static void Print(GitHubProjectConnector connector) => Console.WriteLine(RelayJson.Serialize(connector.Status()));
}
