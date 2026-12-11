using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record ProjectGitHubChange(string Repository, long InboxIssue, string BaseBranch, long[] AuthorIds,
    string? SupervisorKey, bool PublishInbox, bool PublishReply, bool AcceptOperations, string ExpectedRevision);
public sealed record ProjectGitHubView(string State, string Revision, string? Repository = null, long? InboxIssue = null,
    string? ApprovalText = null, DateTimeOffset? ApprovalExpiresAt = null, string? ErrorCode = null, JsonElement? Connector = null,
    ProjectGitHubChange? Configuration = null);
internal sealed record ProjectGitHubBinding(Guid ProjectId, Guid OwnerId, ProjectGitHubChange Change, string Challenge,
    DateTimeOffset Issued, bool Enabled = false, GitHubConnectorSettings? Approved = null, long? ApprovalComment = null,
    string? ErrorCode = null);

/// <summary>Owns the MCP configuration and lifecycle of the existing private GitHub connector.</summary>
internal sealed class ProjectGitHubIntegration(string data, ProjectSettingsStore projects, HttpClient? http, TimeProvider clock)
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
            if (previous?.OwnerId == caller.EndpointId && (previous.Approved is not null || Now < previous.Issued.AddHours(24)) &&
                ProjectResources.Revision(previous.Change) == ProjectResources.Revision(normalized))
                return View(previous);
            RequireRevision(previous, change.ExpectedRevision);
            if (previous is { Enabled: true } || HasRetainedWork(previous?.Approved))
                throw new RelayException("github_connector_busy", "Pause the connector and settle its retained operations before replacing the configuration.", false);
            if ((await bindings.ListAsync(token)).Any(item => item.ProjectId != project && item.Change.Repository == normalized.Repository &&
                item.Change.InboxIssue == normalized.InboxIssue && item.Approved is not null))
                throw new RelayException("github_inbox_conflict", "This repository inbox is already assigned to another project connector.", false);
            var request = new ProjectGitHubBinding(project, caller.EndpointId, normalized,
                Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)), Now);
            Settings(request, Now).Validate();
            await bindings.SaveAsync(project, request, token);
            return View(request);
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
            if (binding.Approved is not null || Now >= binding.Issued.AddHours(24))
                throw new RelayException("github_owner_approval_expired", "Renew the approval request before asking the repository owner again.", false);
            var client = http ?? throw CredentialMissing();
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
            if (state != "paused" && http is null) throw CredentialMissing();
            if (state != "paused" && File.Exists(Path.Combine(data, "github", project.ToString("N"), "state.json")))
                throw new RelayException("github_connector_conflict", "This project has a retained standalone connector. Reconcile it before enabling managed intake.", false);
            // Resume only stored publication/observation state. The connector owns non-replay and throttling.
            if (state == "resume") await Connector(binding.Approved).RearmAsync(token);
            binding = binding with { Enabled = state != "paused", ErrorCode = null };
            await bindings.SaveAsync(project, binding, token);
            return View(binding);
        }
        finally { gate.Release(); }
    }

    internal async Task SweepAsync(CancellationToken token)
    {
        if (http is null) return;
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
                else await Connector(current.Approved).TickAsync(false, token);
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
        var status = binding.Approved is { } approved && http is not null
            ? JsonSerializer.SerializeToElement(Connector(approved).Status(), RelayJson.Options) : (JsonElement?)null;
        var state = binding.Approved is null ? Now >= binding.Issued.AddHours(24) ? "approval_expired" : "awaiting_owner_approval" :
            !binding.Enabled ? "paused" : status?.GetProperty("suspended").GetBoolean() == true ? "suspended" : "enabled";
        return new(state, Revision(binding), binding.Change.Repository, binding.Change.InboxIssue, binding.Approved is null ? ApprovalText(binding) : null,
            binding.Approved is null ? binding.Issued.AddHours(24) : null, binding.ErrorCode ?? (http is null ? "github_credential_missing" : null),
            status, binding.Change);
    }

    private GitHubProjectConnector Connector(GitHubConnectorSettings settings) =>
        new(data, settings, http ?? throw CredentialMissing(), new GitHubProjectRelay(data, settings), clock);

    private bool HasRetainedWork(GitHubConnectorSettings? settings) => settings is not null &&
        GitHubProjectConnector.HasRetainedWork(data, settings);

    private static string Revision(ProjectGitHubBinding? binding) =>
        binding is null ? "new" : ProjectResources.Revision(binding with { ErrorCode = null });

    private static void RequireRevision(ProjectGitHubBinding? binding, string revision)
    {
        if (Revision(binding) != revision) throw new RelayException("state_conflict", "Read the current GitHub configuration revision.", false);
    }

    private static RelayException CredentialMissing() => new("github_credential_missing", "The relay host has no authorized GitHub service credential.", false);

    private static RelayException GitHubFailure(GitHubApiException error) => new(error.Code,
        "GitHub could not verify the repository approval and configuration. Check the owner comment and retry if permitted.", false,
        nativeRetryDelay: error.Retry is { } retry ? retry - DateTimeOffset.UtcNow : null);
}
