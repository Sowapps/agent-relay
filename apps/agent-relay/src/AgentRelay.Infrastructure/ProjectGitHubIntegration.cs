using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record ProjectGitHubChange(string Repository, long InboxIssue, string BaseBranch, long[] AuthorIds,
    string? SupervisorKey, bool PublishInbox, bool PublishReply, bool AcceptOperations, string ExpectedRevision);
public sealed record ProjectGitHubView(string State, string Revision, string? Repository = null, long? InboxIssue = null,
    string? ApprovalText = null, DateTimeOffset? ApprovalExpiresAt = null, string? ErrorCode = null, JsonElement? Connector = null,
    ProjectGitHubChange? Configuration = null, string? CredentialState = null, ProjectGitHubApprovalDelivery? OwnerApprovalDelivery = null);
public sealed record ProjectGitHubApprovalDelivery(Guid RequestId, string State, DateTimeOffset UpdatedAt, long? CommentId = null, string? ErrorCode = null);
internal sealed record ProjectGitHubBinding(Guid ProjectId, Guid OwnerId, ProjectGitHubChange Change, string Challenge,
    DateTimeOffset Issued, bool Enabled = false, GitHubConnectorSettings? Approved = null, long? ApprovalComment = null,
    string? ErrorCode = null, bool ProjectCredentialOnly = false, byte[]? Credential = null,
    ProjectGitHubCredentialRequest? CredentialRequest = null, Guid? CompletedCredentialRequest = null,
    ProjectGitHubApprovalDelivery? OwnerApprovalDelivery = null, long? OwnerRefusalComment = null,
    DateTimeOffset? OwnerApprovalCancelledAt = null);

/// <summary>Owns the MCP configuration and lifecycle of the existing private GitHub connector.</summary>
internal sealed class ProjectGitHubIntegration(string data, ProjectSettingsStore projects, HttpClient? http, TimeProvider clock,
    Func<string, HttpClient>? createProjectClient = null)
{
    private readonly SqliteDocuments<ProjectGitHubBinding> bindings = new(new RelayDatabase(data), "project_github");
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> leases = new();
    private readonly GitHubTraffic traffic = new(Path.Combine(data, "github"), 20, clock);
    private DateTimeOffset Now => clock.GetUtcNow();

    internal async Task<ProjectGitHubView> ReadAsync(CallerIdentity caller, Guid project, CancellationToken token)
    {
        Demand(caller, project);
        return View(await bindings.FindAsync(project, token));
    }

    internal async Task<ProjectGitHubView> ConfigureAsync(CallerIdentity caller, Guid project, ProjectGitHubChange change, CancellationToken token)
    {
        var normalized = change with { Repository = change.Repository.ToLowerInvariant(), AuthorIds = change.AuthorIds.Distinct().Order().ToArray(),
            ExpectedRevision = "" };
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            using var ownership = projects.WriteLease();
            Demand(caller, project);
            var previous = await bindings.FindAsync(project, token);
            if (previous?.OwnerId == caller.EndpointId && previous is { OwnerRefusalComment: null, OwnerApprovalCancelledAt: null } &&
                (previous.Approved is not null || Now < previous.Issued.AddHours(24)) &&
                ProjectResources.Revision(previous.Change) == ProjectResources.Revision(normalized))
                return View(previous);
            RequireRevision(previous, change.ExpectedRevision);
            if (previous is { Enabled: true } || HasRetainedWork(previous?.Approved))
                throw new RelayException("github_connector_busy", "Pause the connector and settle its retained operations before replacing the configuration.", false);
            if ((await bindings.ListAsync(token)).Any(item => item.ProjectId != project && item.Change.Repository == normalized.Repository &&
                item.Change.InboxIssue == normalized.InboxIssue && item.Approved is not null))
                throw new RelayException("github_inbox_conflict", "This repository inbox is already assigned to another project connector.", false);
            var sameRepository = previous?.Change.Repository == normalized.Repository;
            var request = new ProjectGitHubBinding(project, caller.EndpointId, normalized,
                Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)), Now,
                ProjectCredentialOnly: previous is null || previous.ProjectCredentialOnly || !sameRepository,
                Credential: sameRepository ? previous?.Credential : null);
            Settings(request, Now).Validate();
            await bindings.SaveAsync(project, request, token);
            return View(request);
        }
        finally { gate.Release(); }
    }

    internal async Task<ProjectGitHubCredentialOffer> BeginCredentialAsync(CallerIdentity caller, Guid project, Guid request,
        string revision, CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            if (binding.CompletedCredentialRequest == request)
                throw new RelayException("github_credential_request_completed", "Read the current project GitHub credential status.", false);
            if (binding.CredentialRequest is { } existing && existing.Offer.RequestId == request && existing.Offer.ExpiresAt > Now)
                return existing.Offer;
            RequireRevision(binding, revision);
            var created = ProjectGitHubCredential.Begin(request, Now.AddMinutes(15));
            await bindings.SaveAsync(project, binding with { CredentialRequest = created }, token);
            return created.Offer;
        }
        finally { gate.Release(); }
    }

    internal async Task<ProjectGitHubView> SetCredentialAsync(CallerIdentity caller, Guid project, Guid request, string ciphertext,
        CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            if (binding.CompletedCredentialRequest == request) return View(binding);
            if (binding.CredentialRequest is not { } pending || pending.Offer.RequestId != request || pending.Offer.ExpiresAt <= Now)
                throw new RelayException("github_credential_request_expired", "Start a new project GitHub credential request.", false);
            var protectedCredential = ProjectGitHubCredential.Receive(pending, ciphertext);
            using var candidate = OpenProjectCredential(protectedCredential);
            try
            {
                await new GitHubProjectApi(candidate!, binding.Approved ?? Settings(binding, Now), clock, _ => traffic.Take()).PrepareAsync(token);
            }
            catch (GitHubApiException error) { throw GitHubFailure(error); }
            Demand(caller, project);
            var updated = binding with { ProjectCredentialOnly = true, Credential = protectedCredential,
                CredentialRequest = null, CompletedCredentialRequest = request, ErrorCode = null };
            await bindings.SaveAsync(project, updated, token);
            return View(updated);
        }
        finally { gate.Release(); }
    }

    internal async Task<ProjectGitHubView> RevokeCredentialAsync(CallerIdentity caller, Guid project, string revision, CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            if (binding is { ProjectCredentialOnly: true, Credential: null, CredentialRequest: null }) return View(binding);
            RequireRevision(binding, revision);
            var updated = binding with { Enabled = false, ProjectCredentialOnly = true, Credential = null, CredentialRequest = null,
                CompletedCredentialRequest = null, ErrorCode = null };
            await bindings.SaveAsync(project, updated, token);
            return View(updated);
        }
        finally { gate.Release(); }
    }

    internal async Task<ProjectGitHubView> ApproveAsync(CallerIdentity caller, Guid project, long comment, string revision, CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            if (binding.Approved is not null && binding.ApprovalComment == comment) return View(binding);
            RequireRevision(binding, revision);
            if (binding.OwnerRefusalComment is not null || binding.OwnerApprovalCancelledAt is not null)
                throw new RelayException(binding.OwnerRefusalComment is not null ? "github_owner_approval_refused" : "github_owner_approval_cancelled",
                    "This approval request is closed. Read the connector status before renewing it.", false);
            if (binding.Approved is not null || Now >= binding.Issued.AddHours(24))
                throw new RelayException("github_owner_approval_expired", "Renew the approval request before asking the repository owner again.", false);
            using var projectClient = OpenProjectCredential(binding.Credential);
            var client = Client(binding, projectClient) ?? throw CredentialMissing();
            var pending = Settings(binding, Now);
            var api = new GitHubProjectApi(client, pending, clock, _ => traffic.Take());
            try
            {
                var (repository, owner) = await api.VerifyOwnerApprovalAsync(comment, ApprovalText(binding), binding.Issued, token);
                var approved = pending with { RepositoryId = repository, RepositoryOwnerId = owner };
                await new GitHubProjectApi(client, approved, clock, _ => traffic.Take()).PrepareAsync(token);
                using var ownership = projects.WriteLease();
                Demand(caller, project);
                var ownerMember = projects.Load().Memberships.SingleOrDefault(item => item.ProjectId == project && item.EndpointId == binding.OwnerId);
                if (ownerMember is null || !ownerMember.Capabilities.Contains(RelayCapabilities.ManageProject))
                    throw new RelayException("capability_denied", "The configured project responsible no longer manages this project.", false);
                if ((await bindings.ListAsync(token)).Any(item => item.ProjectId != project && item.Approved?.RepositoryId == repository &&
                    item.Change.InboxIssue == binding.Change.InboxIssue))
                    throw new RelayException("github_inbox_conflict", "This repository inbox is already assigned to another project connector.", false);
                var connections = new ConnectionStore(data);
                if (await connections.FindBindingAsync(approved.ConnectionId, token) is null)
                    await connections.CreateAsync(approved.ConnectionId, binding.OwnerId, [project], false, token);
                else await connections.DemandParticipantBindingAsync(approved.ConnectionId, binding.OwnerId, project, token);
                binding = binding with { Approved = approved, ApprovalComment = comment, ErrorCode = null };
                await bindings.SaveAsync(project, binding, token);
                return View(binding);
            }
            catch (GitHubApiException error)
            {
                if (error.Code == "github_rate_limited" && error.Retry is { } retry) traffic.Defer(retry);
                await bindings.SaveAsync(project, binding with { ErrorCode = error.Code }, token);
                throw GitHubFailure(error);
            }
        }
        finally { gate.Release(); }
    }

    internal async Task<ProjectGitHubView> RequestOwnerApprovalAsync(CallerIdentity caller, Guid project, Guid request,
        string revision, CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            if (binding.Approved is not null || binding.OwnerRefusalComment is not null || binding.OwnerApprovalCancelledAt is not null ||
                binding.OwnerApprovalDelivery?.State == "delivered") return View(binding);
            RequireRevision(binding, revision);
            if (Now >= binding.Issued.AddHours(24))
                throw new RelayException("github_owner_approval_expired", "Renew the project GitHub configuration request.", false);
            using var projectClient = OpenProjectCredential(binding.Credential);
            var client = Client(binding, projectClient) ?? throw CredentialMissing();
            var api = new GitHubProjectApi(client, Settings(binding, Now), clock, _ => traffic.Take());
            await api.DemandPrivateRepositoryAsync(token);
            var delivery = binding.OwnerApprovalDelivery;
            if (delivery?.State is "sending" or "unconfirmed")
            {
                var existing = await FindOwnerApprovalRequestAsync(api, binding, delivery.RequestId, token);
                var observed = new ProjectGitHubApprovalDelivery(delivery.RequestId, existing is null ? "unconfirmed" : "delivered",
                    Now, existing, existing is null ? "github_approval_delivery_unconfirmed" : null);
                binding = binding with { OwnerApprovalDelivery = observed };
                await bindings.SaveAsync(project, binding, token);
                return View(binding);
            }
            // Once the attempted delivery is recorded, a timeout or process exit only permits observation.
            var sending = new ProjectGitHubApprovalDelivery(request, "sending", Now);
            binding = binding with { OwnerApprovalDelivery = sending };
            await bindings.SaveAsync(project, binding, token);
            try
            {
                var comment = await api.PostOwnerApprovalRequestAsync(OwnerApprovalRequestText(binding, request), token);
                binding = binding with { OwnerApprovalDelivery = sending with { State = "delivered", UpdatedAt = Now, CommentId = comment } };
                await bindings.SaveAsync(project, binding, token);
                return View(binding);
            }
            catch (GitHubApiException error)
            {
                var outcome = sending with { State = error.Uncertain ? "unconfirmed" : "refused", UpdatedAt = Now, ErrorCode = error.Code };
                await bindings.SaveAsync(project, binding with { OwnerApprovalDelivery = outcome }, token);
                throw GitHubFailure(error);
            }
        }
        catch (GitHubApiException error) { throw GitHubFailure(error); }
        finally { gate.Release(); }
    }

    internal async Task<ProjectGitHubView> RefreshOwnerApprovalAsync(CallerIdentity caller, Guid project, string revision,
        CancellationToken token)
    {
        Demand(caller, project);
        var binding = await Required(project, token);
        if (binding.Approved is not null || binding.OwnerRefusalComment is not null || binding.OwnerApprovalCancelledAt is not null) return View(binding);
        RequireRevision(binding, revision);
        if (Now >= binding.Issued.AddHours(24)) return View(binding);
        using var projectClient = OpenProjectCredential(binding.Credential);
        var client = Client(binding, projectClient) ?? throw CredentialMissing();
        var api = new GitHubProjectApi(client, Settings(binding, Now), clock, _ => traffic.Take());
        try
        {
            var decision = await api.FindOwnerDecisionAsync(ApprovalText(binding), RefusalText(binding), binding.Issued, token);
            if (decision is null) return View(binding);
            if (decision.Value.Approved) return await ApproveAsync(caller, project, decision.Value.Comment, revision, token);
            await api.VerifyOwnerApprovalAsync(decision.Value.Comment, RefusalText(binding), binding.Issued, token);
            return await RecordOwnerRefusalAsync(caller, project, decision.Value.Comment, revision, token);
        }
        catch (GitHubApiException error) { throw GitHubFailure(error); }
    }

    internal async Task<ProjectGitHubView> CancelOwnerApprovalAsync(CallerIdentity caller, Guid project, string revision,
        CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            if (binding.OwnerApprovalCancelledAt is not null) return View(binding);
            RequireRevision(binding, revision);
            if (binding.Approved is not null || binding.OwnerRefusalComment is not null || Now >= binding.Issued.AddHours(24))
                throw new RelayException("state_conflict", "Only a pending repository approval can be withdrawn.", false);
            var closed = binding with { OwnerApprovalCancelledAt = Now, ErrorCode = null };
            await bindings.SaveAsync(project, closed, token);
            return View(closed);
        }
        finally { gate.Release(); }
    }

    private async Task<ProjectGitHubView> RecordOwnerRefusalAsync(CallerIdentity caller, Guid project, long comment, string revision,
        CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            if (binding.OwnerRefusalComment == comment) return View(binding);
            RequireRevision(binding, revision);
            if (Now >= binding.Issued.AddHours(24)) return View(binding);
            var refused = binding with { OwnerRefusalComment = comment, ErrorCode = "github_owner_approval_refused" };
            await bindings.SaveAsync(project, refused, token);
            return View(refused);
        }
        finally { gate.Release(); }
    }

    private static string RefusalText(ProjectGitHubBinding binding) => "Declined: " + ApprovalText(binding);

    private static string OwnerApprovalRequestText(ProjectGitHubBinding binding, Guid request) =>
        $"<!-- agent-relay:owner-approval-request:{request:D} -->\n\n" +
        "Agent Relay requests the repository owner's approval for this private connector. If approved, post a separate comment " +
        "containing exactly the text in the first block. To decline, post the second block instead.\n\n" +
        "```text\n" + ApprovalText(binding) + "\n```\n\n```text\n" + RefusalText(binding) + "\n```";

    private static async Task<long?> FindOwnerApprovalRequestAsync(GitHubProjectApi api, ProjectGitHubBinding binding,
        Guid request, CancellationToken token)
    {
        var expected = OwnerApprovalRequestText(binding, request);
        for (var page = 1; page <= 8; page++)
        {
            var comments = await api.CommentsAsync(binding.Issued, null, page, token);
            var found = comments.Comments.FirstOrDefault(comment => comment.Body == expected);
            if (found is not null) return found.Id;
            if (!comments.More) break;
        }
        return null;
    }

    internal async Task<ProjectGitHubView> SetStateAsync(CallerIdentity caller, Guid project, string state, string revision, CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            Demand(caller, project);
            var binding = await Required(project, token);
            RequireRevision(binding, revision);
            if (binding.Approved is null) throw new RelayException("github_owner_approval_required", "The repository owner must approve this configuration.", false);
            if (state is not ("enabled" or "paused" or "resume"))
                throw new RelayException("invalid_request", "Select enabled, paused, or resume.", false);
            using var projectClient = state == "paused" ? null : OpenProjectCredential(binding.Credential);
            var client = Client(binding, projectClient);
            if (state != "paused" && client is null) throw CredentialMissing();
            if (state != "paused" && File.Exists(Path.Combine(data, "github", project.ToString("N"), "state.json")))
                throw new RelayException("github_connector_conflict", "This project has a retained standalone connector. Reconcile it before enabling managed intake.", false);
            // Resume only stored publication/observation state. The connector owns non-replay and throttling.
            if (state == "resume") await Connector(binding.Approved, client!).RearmAsync(token);
            binding = binding with { Enabled = state != "paused", ErrorCode = null };
            await bindings.SaveAsync(project, binding, token);
            return View(binding);
        }
        finally { gate.Release(); }
    }

    internal async Task SweepAsync(CancellationToken token)
    {
        var saved = await bindings.ListAsync(token);
        await Task.WhenAll(saved.Where(binding => binding.Enabled && binding.Approved is not null)
            .Select(binding => SweepProjectAsync(binding.ProjectId, token)));
    }

    private async Task SweepProjectAsync(Guid project, CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        if (!await gate.WaitAsync(0, token)) return;
        try
        {
            var current = await Required(project, token);
            if (!current.Enabled || current.Approved is null) return;
            string? code = null;
            try
            {
                var configuration = projects.Load();
                if (!configuration.Projects.Any(item => item.Id == project && item.Enabled && !item.ArchiveRequested) ||
                    !configuration.Memberships.Any(item => item.ProjectId == project && item.EndpointId == current.OwnerId &&
                        item.Capabilities.Contains(RelayCapabilities.ManageProject)))
                    code = "github_project_unavailable";
                else
                {
                    using var projectClient = OpenProjectCredential(current.Credential);
                    var client = Client(current, projectClient) ?? throw CredentialMissing();
                    await Connector(current.Approved, client).TickAsync(false, token);
                }
            }
            catch (Exception error) when (error is RelayException or IOException or UnauthorizedAccessException)
            { code = McpErrors.Describe(error).Code; }
            if (current.ErrorCode != code) await bindings.SaveAsync(project, current with { ErrorCode = code }, token);
        }
        finally { gate.Release(); }
    }

    private async Task<ProjectGitHubBinding> Required(Guid project, CancellationToken token) =>
        await bindings.FindAsync(project, token) ?? throw new RelayException("github_not_configured", "Configure the project GitHub connector first.", false);

    private void Demand(CallerIdentity caller, Guid project) => projects.DemandProjectManager(projects.Load(), caller, project);

    private static GitHubConnectorSettings Settings(ProjectGitHubBinding binding, DateTimeOffset after) => new(binding.ProjectId, Guid.Empty,
        ProjectOnboarding.Identity("github-binding", binding.ProjectId, binding.OwnerId), binding.Change.Repository, binding.Change.InboxIssue,
        binding.Change.BaseBranch, binding.Change.AuthorIds, after, PublishReply: binding.Change.PublishReply, SupervisorKey: binding.Change.SupervisorKey,
        PublishInbox: binding.Change.PublishInbox, OperationsAcceptAfter: binding.Change.AcceptOperations ? after : null);

    private static string ApprovalText(ProjectGitHubBinding binding)
    {
        var change = binding.Change;
        return $"Agent Relay: approve issue reads and result publication for project {binding.ProjectId:D} in {change.Repository}, " +
            $"issue #{change.InboxIssue}, base {change.BaseBranch}; author IDs {string.Join(",", change.AuthorIds)}; " +
            $"project operations={change.AcceptOperations}, inbox exports={change.PublishInbox}, reply exports={change.PublishReply}; " +
            $"challenge {binding.Challenge}";
    }

    private ProjectGitHubView View(ProjectGitHubBinding? binding)
    {
        if (binding is null) return new("unconfigured", "new");
        var credentialState = binding.Credential is not null ? "project" : binding.ProjectCredentialOnly || http is null ? "missing" : "legacy_host";
        var status = binding.Approved is { } approved && credentialState != "missing"
            ? JsonSerializer.SerializeToElement(GitHubProjectConnector.ReadStatus(data, approved, clock), RelayJson.Options) : (JsonElement?)null;
        var state = binding switch
        {
            { OwnerRefusalComment: not null } => "approval_refused",
            { OwnerApprovalCancelledAt: not null } => "approval_cancelled",
            { Approved: null } => Now >= binding.Issued.AddHours(24) ? "approval_expired" : "awaiting_owner_approval",
            { Enabled: false } => "paused",
            _ => status?.GetProperty("suspended").GetBoolean() == true ? "suspended" : "enabled"
        };
        return new(state, Revision(binding), binding.Change.Repository, binding.Change.InboxIssue, state == "awaiting_owner_approval" ? ApprovalText(binding) : null,
            binding.Approved is null ? binding.Issued.AddHours(24) : null, binding.ErrorCode ?? (credentialState == "missing" ? "github_credential_missing" : null),
            status, binding.Change, credentialState, binding.OwnerApprovalDelivery);
    }

    private HttpClient? OpenProjectCredential(byte[]? credential) =>
        ProjectGitHubCredential.Open(credential, createProjectClient ?? GitHubHttpClient.CreateProject);

    private HttpClient? Client(ProjectGitHubBinding binding, HttpClient? projectClient) =>
        projectClient ?? (binding.ProjectCredentialOnly ? null : http);

    private GitHubProjectConnector Connector(GitHubConnectorSettings settings, HttpClient client) =>
        new(data, settings, client, new GitHubProjectRelay(data, settings), clock);

    private bool HasRetainedWork(GitHubConnectorSettings? settings) => settings is not null &&
        GitHubProjectConnector.HasRetainedWork(data, settings);

    private static string Revision(ProjectGitHubBinding? binding) =>
        binding is null ? "new" : ProjectResources.Revision(binding with { ErrorCode = null, CredentialRequest = null, OwnerApprovalDelivery = null });

    private static void RequireRevision(ProjectGitHubBinding? binding, string revision)
    {
        if (Revision(binding) != revision) throw new RelayException("state_conflict", "Read the current GitHub configuration revision.", false);
    }

    private static RelayException CredentialMissing() => new("github_credential_missing", "This project has no authorized GitHub credential. Start its credential request via MCP.", false);

    private static RelayException GitHubFailure(GitHubApiException error) => new(error.Code,
        "GitHub could not complete the repository operation. Inspect the project connector status and check the required repository access.", error.Uncertain,
        nativeRetryDelay: error.Retry is { } retry ? retry - DateTimeOffset.UtcNow : null);
}
