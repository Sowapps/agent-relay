using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRelay.Core;
using AgentRelay.Protocol;

namespace AgentRelay.Infrastructure;

/// <summary>Opt-in GitHub adapter. The local relay still owns sessions, permissions and work results.</summary>
public sealed class GitHubProjectConnector
{
    private readonly GitHubConnectorSettings settings;
    private readonly IGitHubProjectRelay relay;
    private readonly IProjectOperationConnection operations;
    private readonly GitHubProjectApi github;
    private readonly GitHubTraffic traffic;
    private readonly TimeProvider clock;
    private readonly string directory;
    private readonly string statePath;
    private GitHubState state = null!;

    public GitHubProjectConnector(string data, GitHubConnectorSettings settings, HttpClient http)
        : this(data, settings, http, new GitHubProjectRelay(data, settings), TimeProvider.System) { }

    internal GitHubProjectConnector(string data, GitHubConnectorSettings settings, HttpClient http, IGitHubProjectRelay relay, TimeProvider clock,
        IProjectOperationConnection? operations = null)
    {
        settings.Validate();
        RuntimePaths.DemandActive(data);
        this.settings = settings;
        this.relay = relay;
        this.operations = operations ?? new PipeProjectOperationConnection(new(data, settings.ConnectionId), restrictedProjectId: settings.ProjectId);
        this.clock = clock;
        directory = ConnectorDirectory(data, settings);
        statePath = Path.Combine(directory, "state.json");
        traffic = new(Path.Combine(data, "github"), settings.MaximumCallsPerMinute, clock);
        github = new(http, settings, clock, Account);
    }

    public object Status() => Status(statePath, settings, traffic);

    internal static object ReadStatus(string data, GitHubConnectorSettings settings, TimeProvider clock) =>
        Status(Path.Combine(ConnectorDirectory(data, settings), "state.json"), settings,
            new GitHubTraffic(Path.Combine(data, "github"), settings.MaximumCallsPerMinute, clock));

    private static object Status(string statePath, GitHubConnectorSettings settings, GitHubTraffic traffic)
    {
        RuntimePaths.DemandPrivatePath(statePath);
        var saved = Load(statePath, settings);
        var shared = traffic.Status;
        var retryAt = shared > saved.ThrottledUntil || saved.ThrottledUntil is null ? shared : saved.ThrottledUntil;
        return new
        {
            settings.ProjectId, settings.Repository, settings.InboxIssue, Prepared = saved.BaseSha is not null,
            saved.Suspended, saved.Health, saved.LastSuccess, RetryAt = retryAt, HttpRequests = saved.Calls, HttpWrites = saved.Writes,
            PendingWork = saved.Work.Count(job => job.Stage != "done"),
            Recent = saved.Work.TakeLast(25).Select(job => new
            {
                job.CommentId, job.RequestId, job.Recipient, job.InReplyTo, job.Stage, job.Pending, job.NextObservation, job.Outcome, job.PullRequest,
                job.AttentionPublished, job.File
            })
        };
    }

    public async Task TickAsync(bool resume, CancellationToken token, bool checkOnly = false)
    {
        RuntimePaths.DemandPrivatePath(statePath);
        Directory.CreateDirectory(directory);
        await using var lifetime = RelayLocation.OpenExclusive(directory, "inbox.lock");
        state = Load();
        if (resume) Rearm();
        if (state.ThrottledUntil > Now || state.Suspended && !checkOnly) return;
        var calls = state.Calls;
        try
        {
            if (state.BaseSha is null || checkOnly)
            {
                await relay.CheckScopeAsync(token);
                var baseSha = await github.PrepareAsync(token);
                Save(state with { BaseSha = baseSha });
            }
            if (checkOnly)
            {
                if (settings.PublishInbox) await relay.ReadInboxAsync(state.ParticipantCursor, 1, token);
                Save(state with { LastSuccess = Now });
                return;
            }
            if ((state.NextFetch <= Now || state.NextFetch is null) && !QueueFull)
            {
                await relay.CheckScopeAsync(token);
                if (settings.RepositoryId is not null) await github.DemandPrivateRepositoryAsync(token);
                await ReceiveAsync(token);
            }
            if (settings.PublishInbox && !QueueFull)
                await ReceiveParticipantInboxAsync(token);
            foreach (var job in state.Work.Where(job => job.Stage is not ("done" or "needs_review") &&
                (job.NextObservation <= Now || job.NextObservation is null)).Take(10).ToArray())
            {
                await ProcessAsync(job, token);
            }
            if (state.Failures != 0 || state.ThrottledUntil is not null || state.Calls != calls)
                Save(state with { Failures = 0, ThrottledUntil = null, LastSuccess = Now });
        }
        catch (GitHubApiException error) { Record(error); }
        catch (RelayException error) { Notice(error.Code); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            // Response shape can fail after a write. Retain the pending operation and its correlation.
            Notice("github_response_invalid", suspend: true);
        }
    }

    internal async Task RearmAsync(CancellationToken token)
    {
        RuntimePaths.DemandPrivatePath(statePath);
        Directory.CreateDirectory(directory);
        await using var lifetime = RelayLocation.OpenExclusive(directory, "inbox.lock");
        token.ThrowIfCancellationRequested();
        state = Load();
        Rearm();
    }

    internal static bool HasRetainedWork(string data, GitHubConnectorSettings settings)
    {
        var path = Path.Combine(ConnectorDirectory(data, settings), "state.json");
        RuntimePaths.DemandPrivatePath(path);
        return File.Exists(path) && GitHubStateFile.Read<GitHubState>(path).Work.Any(job => job.Stage != "done");
    }

    private static string ConnectorDirectory(string data, GitHubConnectorSettings settings)
    {
        var root = Path.Combine(data, "github", settings.ProjectId.ToString("N"));
        return settings.RepositoryId is not null && settings.RepositoryOwnerId is not null
            ? Path.Combine(root, "managed", settings.Fingerprint) : root;
    }

    private void Rearm() =>
        Save(state with { Suspended = false, Failures = 0, Jobs = state.Work.Select(job => job.Stage == "needs_review"
            ? job with { Stage = job.Pending is null ? "submitting" : "publishing", MissingProofChecks = 0, NextObservation = null }
            : job).ToArray() });

    private DateTimeOffset Now => clock.GetUtcNow();
    private int AvailableSlots => 250 - state.Work.Count(job => job.Stage is not ("done" or "needs_review"));
    private bool QueueFull => AvailableSlots <= 0;

    private async Task ReceiveParticipantInboxAsync(CancellationToken token)
    {
        var page = await relay.ReadInboxAsync(state.ParticipantCursor, Math.Min(20, AvailableSlots), token);
        foreach (var message in page.Items)
        {
            if (state.Work.Any(job => job.CommentId is null && job.RequestId == message.Id)) continue;
            var job = new GitHubJob(null, 0, message.Id, null, Recipient: message.SenderEndpointId, InReplyTo: message.InReplyTo);
            Keep(Output(job, "message", null, message.Text, false));
        }
        // Persist each publication intent first. A restart can reread this page without publishing a duplicate.
        if (state.ParticipantCursor != page.NextCursor)
            Save(state with { ParticipantCursor = page.NextCursor });
    }

    private async Task ReceiveAsync(CancellationToken token)
    {
        var querySince = state.Since;
        for (var page = 1; page <= 3; page++)
        {
            var (comments, etag, more) = await github.CommentsAsync(querySince, page == 1 ? state.ETag : null, page, token);
            foreach (var comment in comments.Where(comment => comment.Id > state.Cursor && comment.Created >= settings.AcceptAfter))
            {
                if (!Accept(comment)) break;
                // Commit the mandate before acknowledging its cursor. Re-reading after a crash is safe.
                Save(state with { Cursor = comment.Id, Since = comment.Created > state.Since ? comment.Created : state.Since, ETag = null });
            }
            if (!more || QueueFull)
            {
                Save(state with { ETag = page == 1 && !more && state.Since == querySince ? etag : null });
                break;
            }
        }
        Save(state with { NextFetch = Now.AddSeconds(settings.PollSeconds) });
    }

    private bool Accept(GitHubComment comment)
    {
        var body = comment.Body?.TrimStart();
        if (body?.StartsWith('{') != true) return true;
        if (ParseOperation(body) is { } operation)
        {
            if (!settings.AuthorIds.Contains(comment.AuthorId) || comment.Created != comment.Updated || !OperationEnabled(comment.Created))
            {
                Notice("github_operation_refused", commentId: comment.Id, request: settings.RequestId(operation.Id));
                return true;
            }
            var operationHash = McpStableProtocol.HashJson(JsonSerializer.SerializeToElement(operation, RelayJson.Options));
            return Claim(comment, operation.Id, new(comment.Id, comment.AuthorId, "operation:" + operationHash),
                new(comment.Id, comment.AuthorId, settings.RequestId(operation.Id), null, Operation: operation, OperationAcceptedAt: comment.Created));
        }
        var mandate = Parse(body);
        if (!settings.AuthorIds.Contains(comment.AuthorId) || comment.Created != comment.Updated || mandate is null ||
            mandate.Recipient is null && settings.SessionId == Guid.Empty || mandate.InReplyTo is not null && !settings.PublishInbox)
        {
            Notice("github_mandate_refused", commentId: comment.Id);
            return true;
        }
        var claim = new GitHubMandateClaim(comment.Id, comment.AuthorId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mandate.Text))), mandate.Recipient, mandate.InReplyTo);
        return Claim(comment, mandate.Id, claim, new(comment.Id, comment.AuthorId, settings.RequestId(mandate.Id), mandate.Text,
            Recipient: mandate.Recipient, InReplyTo: mandate.InReplyTo));
    }

    private bool OperationEnabled(DateTimeOffset? acceptedAt) =>
        settings.OperationsAcceptAfter is { } since && acceptedAt >= since;

    private bool Claim(GitHubComment comment, Guid id, GitHubMandateClaim claim, GitHubJob job)
    {
        if (state.Work.Any(job => job.CommentId == comment.Id)) return true;
        if (QueueFull)
        {
            Notice("github_queue_full", commentId: comment.Id);
            return false;
        }
        var claimPath = Path.Combine(directory, "mandates", id.ToString("N") + ".json");
        RuntimePaths.DemandPrivatePath(claimPath);
        if (File.Exists(claimPath))
        {
            var retained = GitHubStateFile.Read<GitHubMandateClaim>(claimPath);
            if (retained.Hash != claim.Hash || retained.AuthorId != claim.AuthorId || retained.Recipient != claim.Recipient ||
                retained.InReplyTo != claim.InReplyTo)
            {
                Notice("github_mandate_conflict", commentId: comment.Id, request: job.RequestId);
                return true;
            }
            if (retained.CommentId != comment.Id) return true;
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(claimPath)!);
            GitHubStateFile.Write(claimPath, claim);
        }
        Keep(job);
        return true;
    }

    private static GitHubOperationMandate? ParseOperation(string body)
    {
        if (Encoding.UTF8.GetByteCount(body) > 60_000) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.EnumerateObject().Select(property => property.Name).Order()
                .SequenceEqual(["arguments", "id", "kind", "method", "version"]) &&
                RelayJson.Deserialize<GitHubOperationMandate>(body) is { Version: 1, Kind: "agent-relay.operation" } operation &&
                operation.Id != Guid.Empty && operation.Method is { Length: > 0 and <= 100 } &&
                operation.Arguments.ValueKind == JsonValueKind.Object)
                return operation;
        }
        catch (JsonException) { }
        return null;
    }

    private static GitHubMandate? Parse(string body)
    {
        if (body.Length > 12_000) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            var properties = json.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray();
            if (!properties.SequenceEqual(["id", "kind", "text", "version"]) &&
                !properties.SequenceEqual(["id", "kind", "recipient", "text", "version"]) &&
                !properties.SequenceEqual(["id", "inReplyTo", "kind", "recipient", "text", "version"])) return null;
            var mandate = RelayJson.Deserialize<GitHubMandate>(body);
            return mandate.Version == 1 && mandate.Kind == "agent-relay.mission" && mandate.Id != Guid.Empty &&
                mandate.Recipient != Guid.Empty && mandate.InReplyTo != Guid.Empty &&
                (mandate.InReplyTo is null || mandate.Recipient is not null) &&
                !string.IsNullOrWhiteSpace(mandate.Text) && mandate.Text.Length <= 8000 ? mandate : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task ProcessAsync(GitHubJob job, CancellationToken token)
    {
        try
        {
            if (job.Stage is "queued" or "submitting" or "observing")
                job = job.Operation is { } operation
                    ? await DispatchOperationAsync(job, operation, token) : await ObserveAsync(job, token);
            if (job.Stage == "publishing")
                await PublishAsync(job, token);
        }
        catch (RelayException error)
        {
            var current = state.Work.Single(item => SameJob(item, job));
            if (current.Stage == "submitting" && error.EffectsPossible == false)
            {
                if (IsTemporaryAdmissionFailure(error))
                    Keep(current with { Stage = "queued", NextObservation = Now.AddSeconds(settings.PollSeconds) });
                else
                    Keep(Output(current, "refused", error.Code, null, false));
            }
            else Keep(current with { NextObservation = Now.AddSeconds(settings.PollSeconds) });
            Notice(error.Code, current.CommentId, current.Stage, request: current.RequestId);
        }
        catch (GitHubApiException error)
        {
            var current = state.Work.Single(item => SameJob(item, job));
            if (!error.Uncertain)
                Keep(current with { Pending = current.Pending is { } pending && pending.StartsWith("intent:", StringComparison.Ordinal) ? null : current.Pending });
            else if (current.Pending is { } pending && pending.StartsWith("intent:", StringComparison.Ordinal))
                Keep(current with { Pending = "reconcile:" + pending[7..] });
            throw;
        }
    }

    private async Task<GitHubJob> DispatchOperationAsync(GitHubJob job, GitHubOperationMandate operation, CancellationToken token)
    {
        // A persisted intent without a reply is ambiguous even for operations without a business request ID.
        if (job.Stage != "queued")
            return Keep(OperationOutput(job, new RelayException("github_operation_unconfirmed",
                "The operation may have reached Agent Relay. Inspect the session, project or retained request before submitting another operation.", true)));
        try
        {
            if (!OperationEnabled(job.OperationAcceptedAt) || !settings.AuthorIds.Contains(job.AuthorId))
                throw new RelayException("github_operation_refused", "The operation channel or author is no longer authorized.", false);
            await github.DemandPrivateRepositoryAsync(token);
            await relay.CheckScopeAsync(token);
            var call = ProjectOperationCall.Resolve(operation.Method, operation.Arguments, operation.Id);
            if (call.Action.Name is "create_project" or "invite_project_connection" or "revoke_project_connection" or "attach_project" or
                "configure_project_github" or "approve_project_github" or "set_project_github_state" or "request_project_github_owner_approval" or
                "refresh_project_github_approval" or "cancel_project_github_approval" or
                "begin_project_github_credential" or "set_project_github_credential" or "revoke_project_github_credential" or
                "decide_project_environment_request")
                throw new RelayException("capability_denied", "Project creation and connection binding require the participant's direct MCP connection.", false);
            if ((call.Action.ProjectId ?? call.Action.Query?.ProjectId) is { } project && project != settings.ProjectId)
                throw new RelayException("capability_denied", "This connector is scoped to a different project.", false);
            job = Keep(job with { Stage = "submitting" });
            var reply = await operations.DispatchAsync(call, token);
            return Keep(OperationOutput(job, reply));
        }
        catch (RelayException error)
        {
            if (IsTemporaryAdmissionFailure(error) && job.MissingProofChecks < 3)
            {
                Notice(error.Code, job.CommentId, job.Stage, request: job.RequestId);
                return Keep(job with { Stage = "queued", NextObservation = Now.AddSeconds(settings.PollSeconds),
                    MissingProofChecks = job.MissingProofChecks + 1 });
            }
            return Keep(OperationOutput(job, error));
        }
    }

    private static bool IsTemporaryAdmissionFailure(RelayException error) => error.EffectsPossible == false &&
        error.Code is "busy" or "relay_admission" or "deployment_updating" or "connection_outdated";

    private GitHubJob OperationOutput(GitHubJob job, RelayException error) =>
        OperationOutput(job, new McpFailureEnvelope(McpErrors.Describe(error)), error.EffectsPossible == false ? "refused" : "unconfirmed");

    private GitHubJob OperationOutput(GitHubJob job, object result, string outcome = "completed")
    {
        var report = Output(job, outcome, null, null, false).Report +
            $"Appel : `{job.Operation!.Id:D}`.\n\nRéponse du contrat :\n\n    {RelayJson.Serialize(result)}\n";
        return job with { Stage = "publishing", Outcome = outcome, Report = report, NextObservation = null };
    }

    private async Task<GitHubJob> ObserveAsync(GitHubJob job, CancellationToken token)
    {
        GitHubDelivery? work;
        if (job.Stage == "queued")
        {
            if (!settings.AuthorIds.Contains(job.AuthorId))
                return Keep(Output(job, "refused", "github_author_revoked", null, false));
            if (settings.RepositoryId is not null) await github.DemandPrivateRepositoryAsync(token);
            job = Keep(job with { Stage = "submitting" });
            work = await relay.SendAsync(job.RequestId, job.Text!, job.Recipient, job.InReplyTo, token);
        }
        else work = await relay.FindAsync(job.RequestId, job.Recipient, token);

        if (work is null)
        {
            Notice("github_relay_submission_unconfirmed", job.CommentId, job.Stage, request: job.RequestId);
            return CheckLater(job, settings.PollSeconds);
        }
        if (work.Id != job.RequestId)
            throw new RelayException("github_receipt_mismatch", "The retained result does not match the mandate.", true);
        job = job with { Stage = "observing", Text = null, NextObservation = Now.AddSeconds(settings.PollSeconds),
            Outcome = work.State, MissingProofChecks = 0 };
        // Accepted replies need no echo PR. When inbox export is enabled, it alone publishes a participant's reply.
        if (job.InReplyTo is not null || settings.PublishInbox && job.Recipient is not null && work.State == "completed")
            return Keep(job with { Stage = "done", NextObservation = null });
        if (work.State is "completed" or "failed" or "cancelled")
            return Keep(Output(job, work.State, work.ErrorCode, work.Reply, false));
        if (work.State is "awaiting_approval" or "approval_expired" or "unknown" or "blocked" && !job.AttentionPublished)
            return Keep(Output(job, work.State, work.ErrorCode, null, true));
        return Keep(job);
    }

    private GitHubJob Output(GitHubJob job, string outcome, string? code, string? reply, bool attention)
    {
        var reference = job.CommentId is { } comment
            ? $"Mandat : #{settings.InboxIssue}, commentaire {comment}."
            : $"Message : `{job.RequestId:D}`. Expéditeur : `{job.Recipient:D}`.";
        var report = $"<!-- agent-relay:{job.RequestId:D} -->\n\nÉtat : `{outcome}`\n\n{reference}\n\n";
        if (job.CommentId is null && job.InReplyTo is { } parent) report += $"Réponse à : `{parent:D}`.\n\n";
        if (code is not null) report += $"Diagnostic : `{code}`.\n\n";
        if ((job.CommentId is null || settings.PublishReply) && reply is not null)
        {
            // Indent all lines so agent output is data, never active Markdown or mentions.
            var bounded = reply.Length <= 12_000 ? reply : reply[..12_000] + "\n[Extrait : résultat complet dans Agent Relay.]";
            report += "Résultat (donnée de l’agent) :\n\n" + string.Join('\n', bounded.Replace("\r", "").Split('\n').Select(line => "    " + line)) + "\n";
        }
        return job with { Stage = "publishing", Report = report, Outcome = outcome, Attention = attention, Text = null, NextObservation = null };
    }

    private async Task PublishAsync(GitHubJob job, CancellationToken token)
    {
        var key = job.CommentId is { } comment ? comment.ToString(CultureInfo.InvariantCulture) + (job.Attention ? "-attention" : "") : $"message-{job.RequestId:N}";
        var sha = job.BaseSha ?? state.BaseSha!;
        // Detailed output needs a fresh privacy check before sending data outside the relay.
        if (settings.RepositoryId is not null || job.Operation is not null || job.CommentId is null ||
            settings.PublishReply && job.Report!.Contains("Résultat (donnée de l’agent) :", StringComparison.Ordinal))
            await github.DemandPrivateRepositoryAsync(token);
        if (!job.BranchReady)
        {
            if (job.Pending is not null)
            {
                if (!await github.FindBranchAsync(key, sha, token)) { Unconfirmed(job); return; }
            }
            else
            {
                job = Keep(job with { Pending = "intent:branch", BaseSha = sha });
                await github.CreateBranchAsync(key, sha, token);
            }
            job = Keep(job with { BaseSha = sha, Pending = null, BranchReady = true, MissingProofChecks = 0 });
        }
        if (job.File is null)
        {
            GitHubFileProof? proof;
            if (job.Pending is not null)
            {
                proof = await github.FindFileAsync(key, job.Report!, token);
                if (proof is null) { Unconfirmed(job); return; }
            }
            else
            {
                job = Keep(job with { Pending = "intent:file" });
                proof = await github.CreateFileAsync(key, job.Report!, token);
            }
            job = Keep(job with { File = proof, Pending = null, MissingProofChecks = 0 });
        }
        long? pr;
        var pullBody = job.Operation is not null ? github.OperationPullBody(key, job.Report!, job.RequestId) : job.Report!;
        if (job.Pending is not null)
        {
            pr = await github.FindPullAsync(key, pullBody, token);
            if (pr is null) { Unconfirmed(job); return; }
        }
        else
        {
            job = Keep(job with { Pending = "intent:pull" });
            pr = await github.CreatePullAsync(key, pullBody, token);
        }
        Keep(job.Attention
            ? job with { Stage = "observing", AttentionPublished = true, Attention = false, Pending = null, PullRequest = pr,
                BaseSha = null, BranchReady = false, File = null, Report = null, NextObservation = Now.AddSeconds(settings.PollSeconds) }
            : job with { Stage = "done", Pending = null, PullRequest = pr, Report = null, NextObservation = null,
                Operation = null, OperationAcceptedAt = null });
    }

    private void Unconfirmed(GitHubJob job)
    {
        Notice("github_write_unconfirmed", job.CommentId, job.Pending, request: job.RequestId);
        CheckLater(job, Math.Max(60, settings.PollSeconds));
    }

    private GitHubJob CheckLater(GitHubJob job, int delay)
    {
        var count = job.MissingProofChecks + 1;
        return Keep(job with { MissingProofChecks = count, Stage = count >= 4 ? "needs_review" : job.Stage,
            NextObservation = count >= 4 ? null : Now.AddSeconds(delay) });
    }

    private void Account(bool write)
    {
        traffic.Take();
        Save(state with { Calls = state.Calls + 1, Writes = state.Writes + (write ? 1 : 0) });
    }

    private void Record(GitHubApiException error)
    {
        var budget = error.Code is "github_traffic_budget" or "github_traffic_busy";
        var temporary = budget || error.Code is "github_rate_limited" or "github_unavailable" || error.Uncertain;
        var failures = state.Failures + (budget ? 0 : 1);
        var reset = error.Retry ?? Now.AddSeconds(60 * (1 << Math.Min(state.Failures, 5)));
        var retry = temporary ? reset : (DateTimeOffset?)null;
        Save(state with { ThrottledUntil = retry, Failures = failures, Suspended = !temporary || failures >= 4,
            Health = new(error.Code, Now, retry, error.Status) });
        if (error.Code == "github_rate_limited") traffic.Defer(reset);
    }

    private void Notice(string code, long? commentId = null, string? stage = null, bool suspend = false, Guid? request = null) =>
        Save(state with { Health = new(code, Now, CommentId: commentId, Stage: stage, RequestId: request), Suspended = state.Suspended || suspend });

    private static bool SameJob(GitHubJob first, GitHubJob second) =>
        first.CommentId == second.CommentId && (first.CommentId is not null || first.RequestId == second.RequestId);

    private GitHubJob Keep(GitHubJob job)
    {
        var candidates = state.Work.ToList();
        var existing = candidates.FindIndex(item => SameJob(item, job));
        if (existing < 0) candidates.Add(job);
        else candidates[existing] = job;
        var retained = candidates.Where(item => item.Stage != "done").Concat(candidates.Where(item => item.Stage == "done").TakeLast(100)).ToArray();
        Save(state with { Jobs = retained });
        return job;
    }

    private GitHubState Load() => Load(statePath, settings);

    private static GitHubState Load(string statePath, GitHubConnectorSettings settings)
    {
        var loaded = File.Exists(statePath) ? GitHubStateFile.Read<GitHubState>(statePath)
            : new GitHubState(settings.Fingerprint, settings.AcceptAfter);
        if (loaded.Binding != settings.Fingerprint)
            throw new RelayException("github_binding_changed", "This project has a retained connector for another binding. Resolve its outstanding state before changing it.", false);
        return loaded;
    }

    private void Save(GitHubState updated)
    {
        GitHubStateFile.Write(statePath, updated);
        state = updated;
    }
}

internal static class GitHubStateFile
{
    internal static T Read<T>(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream, RelayJson.Options) ?? throw new JsonException("Missing connector state.");
    }

    internal static void Write<T>(string path, T value)
    {
        var pending = path + ".tmp";
        using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, RelayJson.Options);
            stream.Flush(flushToDisk: true);
        }
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(pending, path, overwrite: true); return; }
            catch (Exception error) when (attempt < 4 &&
                (error is UnauthorizedAccessException || error is IOException io && RelayLocation.IsSharingConflict(io)))
            {
                Thread.Sleep(20 << attempt);
            }
        }
    }
}
