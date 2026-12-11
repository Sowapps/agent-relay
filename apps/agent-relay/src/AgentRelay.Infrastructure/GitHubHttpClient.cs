using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace AgentRelay.Infrastructure;

public static class GitHubHttpClient
{
    public const string CredentialVariable = "AGENT_RELAY_GITHUB_TOKEN";
    private static readonly HttpClientHandler ProjectHandler = new() { AllowAutoRedirect = false, UseCookies = false };

    public static HttpClient Create(string credential)
        => Create(new HttpClientHandler { AllowAutoRedirect = false }, credential, disposeHandler: true);

    internal static HttpClient CreateProject(string credential)
        => Create(ProjectHandler, credential, disposeHandler: false);

    private static HttpClient Create(HttpMessageHandler handler, string credential, bool disposeHandler)
    {
        var client = new HttpClient(handler, disposeHandler)
        {
            BaseAddress = new("https://api.github.com/"),
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentRelay-GitHub/1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        if (credential.Length != 0) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return client;
    }

    internal static HttpClient? TakeHostCredential(string data, Action<Exception> reportError)
    {
        var supplied = Environment.GetEnvironmentVariable(CredentialVariable);
        // The authorized host credential belongs to the connector, not to child commands or native sessions.
        if (supplied is not null) Environment.SetEnvironmentVariable(CredentialVariable, null);
        try
        {
            // The installation already preserves this private credential directory on update and rollback.
            var path = Path.Combine(data, "connections", "github-service.bin");
            RuntimePaths.DemandPrivatePath(path);
            byte[]? clear = null;
            string? retained = null;
            try
            {
                if (File.Exists(path))
                {
                    clear = ProtectedSecret.Unprotect(File.ReadAllBytes(path));
                    retained = Encoding.UTF8.GetString(clear);
                }
            }
            finally { if (clear is not null) CryptographicOperations.ZeroMemory(clear); }
            if (!string.IsNullOrWhiteSpace(supplied) && supplied != retained && !File.Exists(Path.Combine(data, "promotion.lock")))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var next = path + ".pending";
                RuntimePaths.DemandPrivatePath(next);
                var bytes = Encoding.UTF8.GetBytes(supplied);
                try
                {
                    using (var stream = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(ProtectedSecret.Protect(bytes));
                        stream.Flush(flushToDisk: true);
                    }
                    File.Move(next, path, overwrite: true);
                    retained = supplied;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                    if (File.Exists(next)) File.Delete(next);
                }
            }
            return string.IsNullOrWhiteSpace(retained) ? null : Create(retained);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or FormatException)
        {
            reportError(new AgentRelay.Core.RelayException("github_credential_unavailable", "The relay host could not open its protected GitHub credential.", false));
            return null;
        }
    }
}
