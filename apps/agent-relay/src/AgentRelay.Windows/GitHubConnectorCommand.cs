using System.Net.Http.Headers;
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
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler)
        {
            BaseAddress = new("https://api.github.com/"),
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AgentRelay-GitHub/1");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        var connector = new GitHubProjectConnector(options.DataDirectory, settings, http);
        if (mode == "status") { Print(connector); return 0; }

        var credential = Environment.GetEnvironmentVariable("AGENT_RELAY_GITHUB_TOKEN");
        if (string.IsNullOrWhiteSpace(credential))
            throw new RelayException("github_credential_missing", "Provide AGENT_RELAY_GITHUB_TOKEN in this process only.", false);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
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
