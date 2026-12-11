using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record GitHubConnectorSettings(Guid ProjectId, Guid SessionId, Guid ConnectionId,
    string Repository, long InboxIssue, string BaseBranch, long[] AuthorIds, DateTimeOffset AcceptAfter,
    int PollSeconds = 60, bool PublishReply = false, int MaximumCallsPerMinute = 20, string? SupervisorKey = null, bool PublishInbox = false,
    DateTimeOffset? OperationsAcceptAfter = null, long? RepositoryId = null, long? RepositoryOwnerId = null)
{
    internal void Validate()
    {
        if (ProjectId == Guid.Empty || ConnectionId == Guid.Empty || InboxIssue < 1 ||
            AuthorIds is null || AuthorIds.Length == 0 || AuthorIds.Any(id => id <= 0) || AcceptAfter == default ||
            PollSeconds is < 30 or > 3600 || MaximumCallsPerMinute is < 5 or > 60 ||
            OperationsAcceptAfter is { } start && start < AcceptAfter ||
            RepositoryId is <= 0 || RepositoryOwnerId is <= 0 ||
            !Regex.IsMatch(Repository ?? "", @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z") ||
            !Regex.IsMatch(BaseBranch ?? "", @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,95}\z") ||
            SupervisorKey is { } supervisor && !Regex.IsMatch(supervisor, @"\A[a-z0-9][a-z0-9-]{0,39}\z"))
            throw new RelayException("github_config_invalid", "Set an exact project, scoped connection, repository, issue, base branch, authors and start time. A legacy session is optional.", false);
    }

    internal string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{ProjectId:D}/{SessionId:D}/{ConnectionId:D}/{Repository.ToLowerInvariant()}/{InboxIssue}/{BaseBranch}/{AcceptAfter:O}/{PublishReply}" +
        (SupervisorKey is null ? "" : "/" + SupervisorKey) + (PublishInbox ? "/publish-inbox" : ""))));

    internal Guid RequestId(Guid mandateId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"agent-relay/github/{ProjectId:D}/{Repository.ToLowerInvariant()}/{InboxIssue}/{mandateId:D}"));
        return new Guid(digest.AsSpan(0, 16));
    }
}

internal sealed record GitHubMandate(int Version, string Kind, Guid Id, string Text, Guid? Recipient = null, Guid? InReplyTo = null);
internal sealed record GitHubOperationMandate(int Version, string Kind, Guid Id, string Method, JsonElement Arguments);
internal sealed record GitHubMandateClaim(long CommentId, long AuthorId, string Hash, Guid? Recipient = null, Guid? InReplyTo = null);
internal sealed record GitHubComment(long Id, long AuthorId, DateTimeOffset Created, DateTimeOffset Updated, string? Body,
    string? AuthorAssociation = null);
internal sealed record GitHubJob(long? CommentId, long AuthorId, Guid RequestId, string? Text, string Stage = "queued", string? Pending = null,
    string? BaseSha = null, GitHubFileProof? File = null, long? PullRequest = null, string? Report = null, string? Outcome = null,
    DateTimeOffset? NextObservation = null, bool AttentionPublished = false, bool Attention = false, bool BranchReady = false,
    int MissingProofChecks = 0, Guid? Recipient = null, Guid? InReplyTo = null, GitHubOperationMandate? Operation = null,
    DateTimeOffset? OperationAcceptedAt = null);
internal sealed record GitHubFileProof(string BlobSha, string? CommitSha = null);
internal sealed record GitHubHealth(string Code, DateTimeOffset At, DateTimeOffset? RetryAt = null,
    int? HttpStatus = null, long? CommentId = null, string? Stage = null, Guid? RequestId = null);
internal sealed record GitHubState(string Binding, DateTimeOffset Since, long Cursor = 0, string? BaseSha = null,
    string? ETag = null, DateTimeOffset? NextFetch = null, DateTimeOffset? ThrottledUntil = null,
    int Failures = 0, bool Suspended = false, long Calls = 0, long Writes = 0, GitHubHealth? Health = null,
    DateTimeOffset? LastSuccess = null, GitHubJob[]? Jobs = null, long? ParticipantCursor = null)
{
    internal GitHubJob[] Work => Jobs ?? [];
}

internal interface IGitHubProjectRelay
{
    Task CheckScopeAsync(CancellationToken token);
    Task<GitHubDelivery> SendAsync(Guid request, string text, Guid? recipient, Guid? inReplyTo, CancellationToken token);
    Task<ReadPage<InboxMessage>> ReadInboxAsync(long? cursor, int limit, CancellationToken token);
    Task<GitHubDelivery?> FindAsync(Guid request, Guid? recipient, CancellationToken token);
}

internal sealed record GitHubDelivery(Guid Id, string State, string? ErrorCode = null, string? Reply = null);

/// <summary>Use the same scoped authorization and durable work operations as the participant MCP.</summary>
internal sealed class GitHubProjectRelay(string data, GitHubConnectorSettings settings) : IGitHubProjectRelay
{
    private readonly RelayPipeClient client = new(data, settings.ConnectionId);

    public async Task CheckScopeAsync(CancellationToken token)
    {
        var credentials = new ConnectionStore(data);
        var identity = await credentials.FindBindingAsync(settings.ConnectionId, token);
        if (identity is not { Administrator: false, Revoked: false, ProjectIds: [var project] } || project != settings.ProjectId)
            throw new RelayException("github_scope_mismatch", "The connector needs a non-administrative connection scoped to this project only.", false);
        await credentials.AuthenticateAsync(credentials.Secret(settings.ConnectionId), token);
        if (settings.SessionId == Guid.Empty) return;
        var session = (await CallAsync(new("get_session", SessionId: settings.SessionId), token)).Session;
        if (session?.Scope.ProjectId != settings.ProjectId)
            throw new RelayException("github_scope_mismatch", "The configured session does not belong to this project.", false);
    }

    public async Task<GitHubDelivery> SendAsync(Guid request, string text, Guid? recipient, Guid? inReplyTo, CancellationToken token)
    {
        if (recipient is { } endpoint)
        {
            var message = (await CallAsync(new("send_participant_message", ProjectId: settings.ProjectId, EndpointId: endpoint,
                RequestId: request, Text: text, InReplyTo: inReplyTo), token)).Message ?? throw MissingReceipt();
            return FromParticipant(new(message, null), endpoint);
        }
        var operation = (await CallAsync(new("send_message", ProjectId: settings.ProjectId, SessionId: settings.SessionId,
            RequestId: request, TaskId: request, Text: text), token)).Operation ?? throw MissingReceipt();
        return FromSession(operation);
    }

    public async Task<ReadPage<InboxMessage>> ReadInboxAsync(long? cursor, int limit, CancellationToken token) =>
        (await CallAsync(new("read_participant_inbox", Query: new(settings.ProjectId, Since: settings.AcceptAfter,
            Cursor: cursor, Limit: limit)), token)).Messages ?? throw MissingReceipt();

    public async Task<GitHubDelivery?> FindAsync(Guid request, Guid? recipient, CancellationToken token)
    {
        try
        {
            if (recipient is { } endpoint)
            {
                var result = (await CallAsync(new("get_participant_message", ProjectId: settings.ProjectId,
                    RequestId: request), token)).ParticipantMessage ?? throw MissingReceipt();
                return FromParticipant(result, endpoint);
            }
            var work = (await CallAsync(new("get_result", ProjectId: settings.ProjectId, RequestId: request), token)).Operation;
            return work is null ? null : FromSession(work);
        }
        catch (RelayException exception) when (exception.Code == "not_found") { return null; }
    }

    private GitHubDelivery FromSession(WorkRecord work)
    {
        if (work.Request.SessionId != settings.SessionId) throw MissingReceipt();
        return new(work.Request.Id, work.State, work.ErrorCode, work.Result?.Output);
    }

    private GitHubDelivery FromParticipant(ParticipantMessageStatus delivery, Guid endpoint)
    {
        if (delivery.Message.ProjectId != settings.ProjectId || delivery.Message.RecipientEndpointId != endpoint)
            throw MissingReceipt();
        return new(delivery.Message.Id, delivery.Reply is null ?
            delivery.Message.ReadAt is null ? "awaiting_read" : "awaiting_reply" : "completed", Reply: delivery.Reply?.Text);
    }

    private static RelayException MissingReceipt() =>
        new("github_missing_relay_receipt", "Inspect the retained request before retrying.", true);

    private async Task<ProjectReply> CallAsync(ProjectAction action, CancellationToken token) =>
        (await client.RequestAsync(new("project", ProjectAction: action, RestrictedProjectId: settings.ProjectId), token)).Project
        ?? throw new RelayException("github_missing_relay_receipt", "Agent Relay did not return a project response.", true);
}
