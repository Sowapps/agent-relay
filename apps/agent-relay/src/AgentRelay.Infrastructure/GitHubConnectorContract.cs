using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record GitHubConnectorSettings(Guid ProjectId, Guid SessionId, Guid ConnectionId,
    string Repository, long InboxIssue, string BaseBranch, long[] AuthorIds, DateTimeOffset AcceptAfter,
    int PollSeconds = 60, bool PublishReply = false, int MaximumCallsPerMinute = 20)
{
    internal void Validate()
    {
        if (ProjectId == Guid.Empty || SessionId == Guid.Empty || ConnectionId == Guid.Empty || InboxIssue < 1 ||
            AuthorIds is null || AuthorIds.Length == 0 || AuthorIds.Any(id => id <= 0) || AcceptAfter == default ||
            PollSeconds is < 30 or > 3600 || MaximumCallsPerMinute is < 5 or > 60 ||
            !Regex.IsMatch(Repository ?? "", @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z") ||
            !Regex.IsMatch(BaseBranch ?? "", @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,95}\z"))
            throw new RelayException("github_config_invalid", "Set an exact project, session, scoped connection, repository, issue, base branch, authors and start time.", false);
    }

    internal string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{ProjectId:D}/{SessionId:D}/{ConnectionId:D}/{Repository.ToLowerInvariant()}/{InboxIssue}/{BaseBranch}/{AcceptAfter:O}/{PublishReply}")));

    internal Guid RequestId(Guid mandateId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"agent-relay/github/{ProjectId:D}/{Repository.ToLowerInvariant()}/{InboxIssue}/{mandateId:D}"));
        return new Guid(digest.AsSpan(0, 16));
    }
}

internal sealed record GitHubMandate(int Version, string Kind, Guid Id, string Text);
internal sealed record GitHubMandateClaim(long CommentId, long AuthorId, string Hash);
internal sealed record GitHubComment(long Id, long AuthorId, DateTimeOffset Created, DateTimeOffset Updated, string? Body);
internal sealed record GitHubJob(long CommentId, long AuthorId, Guid RequestId, string? Text, string Stage = "queued", string? Pending = null,
    string? BaseSha = null, GitHubFileProof? File = null, long? PullRequest = null, string? Report = null, string? Outcome = null,
    DateTimeOffset? NextObservation = null, bool AttentionPublished = false, bool Attention = false, bool BranchReady = false,
    int MissingProofChecks = 0);
internal sealed record GitHubFileProof(string BlobSha, string? CommitSha = null);
internal sealed record GitHubHealth(string Code, DateTimeOffset At, DateTimeOffset? RetryAt = null,
    int? HttpStatus = null, long? CommentId = null, string? Stage = null, Guid? RequestId = null);
internal sealed record GitHubState(string Binding, DateTimeOffset Since, long Cursor = 0, string? BaseSha = null,
    string? ETag = null, DateTimeOffset? NextFetch = null, DateTimeOffset? ThrottledUntil = null,
    int Failures = 0, bool Suspended = false, long Calls = 0, long Writes = 0, GitHubHealth? Health = null,
    DateTimeOffset? LastSuccess = null, GitHubJob[]? Jobs = null)
{
    internal GitHubJob[] Work => Jobs ?? [];
}

internal interface IGitHubProjectRelay
{
    Task CheckScopeAsync(CancellationToken token);
    Task<WorkRecord> SendAsync(Guid request, string text, CancellationToken token);
    Task<WorkRecord?> FindAsync(Guid request, CancellationToken token);
}

/// <summary>Use the same scoped authorization and durable work operations as the participant MCP.</summary>
internal sealed class GitHubProjectRelay(string data, GitHubConnectorSettings settings) : IGitHubProjectRelay
{
    private readonly RelayPipeClient client = new(data, settings.ConnectionId);

    public async Task CheckScopeAsync(CancellationToken token)
    {
        var credentials = new ConnectionStore(data);
        var identity = await credentials.AuthenticateAsync(credentials.Secret(settings.ConnectionId), token);
        if (identity.Administrator || identity.Caller.ProjectIds is not [var project] || project != settings.ProjectId)
            throw new RelayException("github_scope_mismatch", "The connector needs a non-administrative connection scoped to this project only.", false);
        var session = (await CallAsync(new("get_session", SessionId: settings.SessionId), token)).Session;
        if (session?.Scope.ProjectId != settings.ProjectId)
            throw new RelayException("github_scope_mismatch", "The configured session does not belong to this project.", false);
    }

    public async Task<WorkRecord> SendAsync(Guid request, string text, CancellationToken token) =>
        (await CallAsync(new("send_message", ProjectId: settings.ProjectId, SessionId: settings.SessionId,
            RequestId: request, TaskId: request, Text: text), token)).Operation
        ?? throw new RelayException("github_missing_relay_receipt", "Inspect the retained request before retrying.", true);

    public async Task<WorkRecord?> FindAsync(Guid request, CancellationToken token)
    {
        try { return (await CallAsync(new("get_result", ProjectId: settings.ProjectId, RequestId: request), token)).Operation; }
        catch (RelayException exception) when (exception.Code == "not_found") { return null; }
    }

    private async Task<ProjectReply> CallAsync(ProjectAction action, CancellationToken token) =>
        (await client.RequestAsync(new("project", ProjectAction: action), token)).Project
        ?? throw new RelayException("github_missing_relay_receipt", "Agent Relay did not return a project response.", true);
}
