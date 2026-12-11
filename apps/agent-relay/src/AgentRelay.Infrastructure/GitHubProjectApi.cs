using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

internal sealed record GitHubHttp(JsonElement Body, string? ETag, bool NotModified = false, bool Missing = false, bool More = false);
internal sealed class GitHubApiException(string code, int? status = null, DateTimeOffset? retry = null, bool uncertain = false) : Exception(code)
{
    public string Code { get; } = code;
    public int? Status { get; } = status;
    public DateTimeOffset? Retry { get; } = retry;
    public bool Uncertain { get; } = uncertain;
}

internal sealed class GitHubProjectApi(HttpClient http, GitHubConnectorSettings settings, TimeProvider clock, Action<bool> account)
{
    private readonly string root = "repos/" + settings.Repository;
    private string Branch(string key) => "relay/" + settings.ProjectId.ToString("N") + "/" + key;
    private static string ReportPath(string key) => ".agent-relay/results/" + key + ".md";
    private string Title(string key) => settings.SupervisorKey is { } supervisor
        ? $"[Agent Relay {supervisor}] Résultat {settings.InboxIssue}-{key}"
        : $"[Agent Relay #{settings.InboxIssue}] Résultat {key}";

    internal string OperationPullBody(string key, string report, Guid request) => report.Length <= 12_000 ? report
        : $"<!-- agent-relay:{request:D} -->\n\n[Réponse complète du contrat](https://github.com/{settings.Repository}/blob/{Branch(key)}/{ReportPath(key)})";

    public async Task<string> PrepareAsync(CancellationToken token)
    {
        await DemandPrivateRepositoryAsync(token);
        var issue = (await ReadAsync($"/issues/{settings.InboxIssue}", token)).Body;
        if (issue.TryGetProperty("pull_request", out _) || issue.GetProperty("state").GetString() != "open")
            throw new GitHubApiException("github_inbox_invalid");
        return await BaseAsync(token);
    }

    public async Task DemandPrivateRepositoryAsync(CancellationToken token) => _ = await PrivateRepositoryAsync(token);

    private async Task<JsonElement> PrivateRepositoryAsync(CancellationToken token)
    {
        var repo = (await ReadAsync("", token)).Body;
        if (!repo.GetProperty("full_name").GetString()!.Equals(settings.Repository, StringComparison.OrdinalIgnoreCase) ||
            repo.GetProperty("visibility").GetString() != "private" ||
            settings.RepositoryId is { } id && repo.GetProperty("id").GetInt64() != id ||
            settings.RepositoryOwnerId is { } owner && repo.GetProperty("owner").GetProperty("id").GetInt64() != owner)
            throw new GitHubApiException("github_private_repository_required");
        return repo;
    }

    internal async Task<(long Repository, long Owner)> VerifyOwnerApprovalAsync(long commentId, string approval, DateTimeOffset issued,
        CancellationToken token)
    {
        var repo = await PrivateRepositoryAsync(token);
        var owner = repo.GetProperty("owner").GetProperty("id").GetInt64();
        var comment = (await ReadAsync($"/issues/comments/{commentId}", token)).Body;
        var user = comment.GetProperty("user");
        if (!string.Equals(comment.GetProperty("issue_url").GetString(),
                $"https://api.github.com/{root}/issues/{settings.InboxIssue}", StringComparison.OrdinalIgnoreCase) ||
            comment.GetProperty("body").GetString()?.Trim() != approval ||
            comment.GetProperty("created_at").GetDateTimeOffset() < issued.AddSeconds(-1) ||
            comment.GetProperty("created_at").GetDateTimeOffset() != comment.GetProperty("updated_at").GetDateTimeOffset() ||
            user.GetProperty("type").GetString() != "User" ||
            user.GetProperty("id").GetInt64() != owner && comment.GetProperty("author_association").GetString() != "OWNER")
            throw new GitHubApiException("github_owner_approval_invalid");
        return (repo.GetProperty("id").GetInt64(), owner);
    }

    public async Task<(GitHubComment[] Comments, string? ETag, bool More)> CommentsAsync(DateTimeOffset since, string? etag, int page, CancellationToken token)
    {
        var result = await CallAsync(HttpMethod.Get,
            $"/issues/{settings.InboxIssue}/comments?since={Uri.EscapeDataString(since.AddSeconds(-1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))}&per_page=100&page={page}",
            token, etag: etag);
        if (result.NotModified) return ([], etag, false);
        return (result.Body.EnumerateArray().Select(comment => new GitHubComment(comment.GetProperty("id").GetInt64(),
            comment.GetProperty("user").ValueKind == JsonValueKind.Object ? comment.GetProperty("user").GetProperty("id").GetInt64() : 0,
            comment.GetProperty("created_at").GetDateTimeOffset(), comment.GetProperty("updated_at").GetDateTimeOffset(),
            comment.GetProperty("body").GetString(),
            comment.TryGetProperty("author_association", out var association) ? association.GetString() : null))
            .OrderBy(comment => comment.Id).ToArray(), result.ETag, result.More);
    }

    internal async Task<(long Comment, bool Approved)?> FindOwnerDecisionAsync(string approval, string refusal,
        DateTimeOffset issued, CancellationToken token)
    {
        var repo = await PrivateRepositoryAsync(token);
        var owner = repo.GetProperty("owner").GetProperty("id").GetInt64();
        for (var page = 1; page <= 8; page++)
        {
            var comments = await CommentsAsync(issued, null, page, token);
            var match = comments.Comments.FirstOrDefault(comment =>
                (comment.Body?.Trim() == approval || comment.Body?.Trim() == refusal) &&
                comment.Created >= issued.AddSeconds(-1) && comment.Created == comment.Updated &&
                (comment.AuthorId == owner || comment.AuthorAssociation == "OWNER"));
            if (match is not null) return (match.Id, match.Body?.Trim() == approval);
            if (!comments.More) break;
        }
        return null;
    }

    internal async Task<long> PostOwnerApprovalRequestAsync(string body, CancellationToken token) =>
        (await CallAsync(HttpMethod.Post, $"/issues/{settings.InboxIssue}/comments", token, new { body })).Body.GetProperty("id").GetInt64();

    public async Task<string> BaseAsync(CancellationToken token) =>
        (await ReadAsync("/git/ref/heads/" + settings.BaseBranch, token)).Body.GetProperty("object").GetProperty("sha").GetString()!;

    public async Task<bool> FindBranchAsync(string id, string sha, CancellationToken token)
    {
        var result = await ReadAsync("/git/ref/heads/" + Branch(id), token, true);
        if (result.Missing) return false;
        if (result.Body.GetProperty("object").GetProperty("sha").GetString() != sha)
            throw new GitHubApiException("github_branch_conflict");
        return true;
    }

    public async Task CreateBranchAsync(string id, string sha, CancellationToken token) =>
        _ = await CallAsync(HttpMethod.Post, "/git/refs", token, new { @ref = "refs/heads/" + Branch(id), sha });

    public async Task<GitHubFileProof?> FindFileAsync(string id, string report, CancellationToken token)
    {
        var result = await ReadAsync($"/contents/{ReportPath(id)}?ref={Uri.EscapeDataString(Branch(id))}", token, true);
        if (result.Missing) return null;
        var metadata = result.Body;
        var blob = metadata.GetProperty("sha").GetString()!;
        if (metadata.TryGetProperty("encoding", out var encoding) && encoding.GetString() == "none")
            metadata = (await ReadAsync("/git/blobs/" + Uri.EscapeDataString(blob), token)).Body;
        var content = Convert.FromBase64String(metadata.GetProperty("content").GetString()!);
        if (!content.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(report))) throw new GitHubApiException("github_result_conflict");
        return new(blob);
    }

    public async Task<GitHubFileProof> CreateFileAsync(string id, string report, CancellationToken token)
    {
        var response = await CallAsync(HttpMethod.Put, "/contents/" + ReportPath(id), token,
            new { branch = Branch(id), message = "Record Agent Relay result", content = Convert.ToBase64String(Encoding.UTF8.GetBytes(report)) });
        return new(response.Body.GetProperty("content").GetProperty("sha").GetString()!,
            response.Body.GetProperty("commit").GetProperty("sha").GetString());
    }

    public async Task<long?> FindPullAsync(string id, string report, CancellationToken token)
    {
        var head = settings.Repository.Split('/')[0] + ":" + Branch(id);
        var result = (await ReadAsync($"/pulls?state=all&base={settings.BaseBranch}&head={Uri.EscapeDataString(head)}", token)).Body;
        if (result.GetArrayLength() == 0) return null;
        if (result.GetArrayLength() != 1 || result[0].GetProperty("title").GetString() != Title(id) ||
            result[0].GetProperty("body").GetString() != report ||
            result[0].GetProperty("head").GetProperty("ref").GetString() != Branch(id) ||
            result[0].GetProperty("base").GetProperty("ref").GetString() != settings.BaseBranch)
            throw new GitHubApiException("github_pull_conflict");
        return result[0].GetProperty("number").GetInt64();
    }

    public async Task<long> CreatePullAsync(string id, string report, CancellationToken token) =>
        (await CallAsync(HttpMethod.Post, "/pulls", token,
            new { title = Title(id), head = Branch(id), @base = settings.BaseBranch, body = report,
                draft = true, maintainer_can_modify = false })).Body.GetProperty("number").GetInt64();

    private Task<GitHubHttp> ReadAsync(string path, CancellationToken token, bool allowMissing = false) =>
        CallAsync(HttpMethod.Get, path, token, allowMissing: allowMissing);

    private async Task<GitHubHttp> CallAsync(HttpMethod method, string path, CancellationToken token, object? body = null,
        string? etag = null, bool allowMissing = false)
    {
        var write = method != HttpMethod.Get;
        using var request = new HttpRequestMessage(method, root + path);
        if (body is not null) request.Content = new StringContent(RelayJson.Serialize(body), Encoding.UTF8, "application/json");
        if (etag is not null) request.Headers.IfNoneMatch.ParseAdd(etag);
        account(write);
        try
        {
            using var response = await http.SendAsync(request, token);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.NotModified) return new(default, etag, NotModified: true);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return new(default, null, Missing: true);
            var raw = await response.Content.ReadAsStringAsync(token);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(raw);
                return new(document.RootElement.Clone(), response.Headers.ETag?.ToString(),
                    More: Header(response, "link")?.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase) == true);
            }
            var primary = Header(response, "x-ratelimit-remaining") == "0";
            if (status == 429 || status == 403 && (primary || response.Headers.RetryAfter is not null ||
                raw.Contains("rate limit", StringComparison.OrdinalIgnoreCase)))
                throw new GitHubApiException("github_rate_limited", status, RetryAfter(response, primary));
            if (status >= 500) throw new GitHubApiException("github_unavailable", status, uncertain: write);
            throw new GitHubApiException(status switch
            {
                401 or 403 => "github_permission_denied",
                404 => "github_resource_unavailable",
                409 or 422 => "github_write_conflict",
                _ => "github_request_refused"
            }, status, uncertain: write && status is 409 or 422);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
            exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new GitHubApiException("github_unavailable", uncertain: write);
        }
    }

    private DateTimeOffset? RetryAfter(HttpResponseMessage response, bool primary)
    {
        var now = clock.GetUtcNow();
        var retry = response.Headers.RetryAfter?.Date ?? (response.Headers.RetryAfter?.Delta is { } delay ? now + delay : null);
        if (primary && long.TryParse(Header(response, "x-ratelimit-reset"), CultureInfo.InvariantCulture, out var stamp) &&
            stamp is >= 0 and <= 253402300799)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(stamp);
            if (retry is null || reset > retry) retry = reset;
        }
        return retry;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}
