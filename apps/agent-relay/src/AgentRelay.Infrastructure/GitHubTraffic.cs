namespace AgentRelay.Infrastructure;

/// <summary>One outbound allowance shared by all GitHub project connectors on this relay instance.</summary>
internal sealed class GitHubTraffic(string directory, int limit, TimeProvider clock)
{
    private sealed record Window(DateTimeOffset Started, int Calls = 0, DateTimeOffset? RetryAt = null);
    private string PathName => Path.Combine(directory, "traffic.json");
    private DateTimeOffset Now => clock.GetUtcNow();
    public DateTimeOffset? Status
    {
        get
        {
            var window = Read();
            return window.RetryAt > Now ? window.RetryAt : null;
        }
    }

    public void Take()
    {
        using var lease = Lease();
        var window = Read();
        var now = Now;
        if (window.RetryAt > now)
            throw new GitHubApiException("github_traffic_budget", retry: window.RetryAt);
        if (window.Started.AddMinutes(1) <= now) window = new(now);
        if (window.Calls >= Math.Min(limit, 20))
            throw new GitHubApiException("github_traffic_budget", retry: window.Started.AddMinutes(1));
        GitHubStateFile.Write(PathName, window with { Calls = window.Calls + 1 });
    }

    public void Defer(DateTimeOffset until)
    {
        using var lease = Lease();
        var window = Read();
        GitHubStateFile.Write(PathName, window with { RetryAt = window.RetryAt > until ? window.RetryAt : until });
    }

    private Window Read() => File.Exists(PathName) ? GitHubStateFile.Read<Window>(PathName) : new(Now);

    private FileStream Lease()
    {
        RuntimePaths.DemandPrivatePath(PathName);
        Directory.CreateDirectory(directory);
        try { return RelayLocation.OpenExclusive(directory, "traffic.lock"); }
        catch (IOException error) when (RelayLocation.IsSharingConflict(error))
        {
            throw new GitHubApiException("github_traffic_busy", retry: Now.AddSeconds(5));
        }
    }
}
