using System.Collections.Concurrent;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record ProjectEnvironmentRequestView(Guid Id, string Profile, string Client, string State,
    string Revision, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, DateTimeOffset? DecidedAt,
    string? Reason, string Authority, string NextAction, Guid ProjectId);

public sealed record RequestableProjectEnvironment(string Profile, string Client, string Name);

internal sealed record ProjectEnvironmentRequest(Guid ProjectId, Guid Id, string Profile, string Client,
    string ProfileRevision, DateTimeOffset RequestedAt, Guid Requester, string State = "pending",
    DateTimeOffset? DecidedAt = null, Guid? Decider = null, string? Reason = null, string? Root = null,
    string? Parent = null);

/// <summary>Retains per-project authority to use a host-selected WSL workspace root.</summary>
internal sealed class ProjectEnvironmentRequests(string data, SettingsStore technical, TimeProvider clock)
{
    private readonly SqliteDocuments<ProjectEnvironmentRequest> requests = new(new RelayDatabase(data), "project_environment_requests");
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> leases = new();
    private DateTimeOffset Now => clock.GetUtcNow();

    internal RequestableProjectEnvironment[] Candidates() => technical.Load().Profiles
        .Where(profile => profile.Client is "codex" or "claude")
        .Select(profile => new RequestableProjectEnvironment(profile.Id, profile.Client,
            profile.Client == "codex" ? "Codex (WSL)" : "Claude (WSL)")).ToArray();

    internal async Task<ProjectEnvironmentRequestView[]> ListAsync(Guid project, CancellationToken token) =>
        (await requests.ListForProjectAsync(project, token)).Select(View).ToArray();

    internal async Task<ProjectEnvironmentRequestView[]> PendingForHostAsync(CancellationToken token) =>
        (await requests.ListAsync(token)).Select(View).Where(request => request.State == "pending").ToArray();

    internal async Task<ProjectEnvironmentRequestView> MutateAsync(Guid project,
        Func<Task<ProjectEnvironmentRequestView>> change, CancellationToken token)
    {
        var gate = leases.GetOrAdd(project, _ => new(1, 1));
        await gate.WaitAsync(token);
        try { return await change(); }
        finally { gate.Release(); }
    }

    internal async Task<Dictionary<string, string>> RootsAsync(Guid project, WslProfile[] profiles, CancellationToken token)
    {
        var known = profiles.ToDictionary(profile => profile.Id);
        var retained = await requests.ListForProjectAsync(project, token);
        return retained.Where(request => request is { State: "approved", Root: not null } &&
                known.TryGetValue(request.Profile, out var profile) && request.ProfileRevision == Identity(profile))
            .GroupBy(request => request.Profile).ToDictionary(group => group.Key, group => group.First().Root!);
    }

    internal async Task<ProjectEnvironmentRequestView> SubmitAsync(Guid project, Guid id, Guid requester,
        string profileId, CancellationToken token)
    {
        var key = Key(project, id);
        var previous = await requests.FindAsync(key, token);
        if (previous is not null)
        {
            if (previous.Profile != profileId)
                throw new RelayException("request_conflict", "This request ID already names a different WSL profile.", false);
            return View(previous);
        }
        var profile = FindProfile(profileId);
        var revision = Identity(profile);
        var equivalent = (await requests.ListForProjectAsync(project, token)).FirstOrDefault(request =>
            request.ProfileRevision == revision && State(request) is "pending" or "approved");
        if (equivalent is not null) return View(equivalent);
        var created = new ProjectEnvironmentRequest(project, id, profile.Id, profile.Client, revision, Now, requester);
        await requests.SaveAsync(key, created, token);
        return View(created);
    }

    internal async Task<ProjectEnvironmentRequestView> DecideAsync(Guid project, Guid id, Guid actor, string decision,
        string revision, string? reason, string? parent, CancellationToken token)
    {
        var key = Key(project, id);
        var request = await requests.FindAsync(key, token) ??
            throw new RelayException("not_found", "No such environment request for this project.", false);
        if (request.State == decision && request.Decider == actor && request.Reason == reason && request.Parent == parent)
            return View(request);
        if (View(request).Revision != revision || State(request) != "pending")
            throw new RelayException("state_conflict", "Read the current project environment request.", false);
        if (decision is not ("approved" or "denied" or "cancelled") ||
            decision != "approved" && (parent is not null || string.IsNullOrWhiteSpace(reason)))
            throw new RelayException("invalid_request", "Select an approval or provide a reason for denial or cancellation.", false);
        string? root = null;
        if (decision == "approved")
        {
            var profile = FindProfile(request.Profile);
            if (Identity(profile) != request.ProfileRevision)
                throw new RelayException("state_conflict", "The host profile changed. Submit a new request for the current profile.", false);
            root = await ProjectResources.PrepareProjectRootAsync(profile, project, parent, token);
        }
        var updated = request with { State = decision, Decider = actor, DecidedAt = Now, Reason = reason, Root = root, Parent = parent };
        await requests.SaveAsync(key, updated, token);
        return View(updated);
    }

    internal async Task<ProjectEnvironmentRequestView> ResumeManagedAsync(Guid project, Guid id, Guid actor,
        string revision, CancellationToken token)
    {
        var key = Key(project, id);
        var request = await requests.FindAsync(key, token) ??
            throw new RelayException("not_found", "No such environment request for this project.", false);
        if (request.State == "available") return View(request);
        if (request.State != "pending" || View(request).Revision != revision)
            throw new RelayException("state_conflict", "Read the current project environment request.", false);
        var profile = FindProfile(request.Profile);
        if (Identity(profile) != request.ProfileRevision || !ProjectResources.SupportsManagedRoot(profile))
            throw new RelayException("project_environment_unavailable",
                "The retained profile is no longer eligible for managed WSL access. Select an available project environment.", false);

        var updated = request with { State = "available", Decider = actor, DecidedAt = Now };
        await requests.SaveAsync(key, updated, token);
        return View(updated);
    }

    private static Guid Key(Guid project, Guid id) => ProjectOnboarding.Identity("environment-request", project, id);

    private WslProfile FindProfile(string id) => technical.Load().Profiles.SingleOrDefault(profile =>
        profile.Id == id && profile.Client is "codex" or "claude") ??
        throw new RelayException("project_environment_unavailable", "Select a registered Codex or Claude WSL profile.", false);

    private static string Identity(WslProfile profile) =>
        ProjectResources.Revision(new { profile.Id, profile.Distribution, profile.User, profile.Root, profile.Client, profile.NativeExecutable });

    private string State(ProjectEnvironmentRequest request)
    {
        if (request.State == "pending" && Now >= request.RequestedAt.AddHours(24)) return "expired";
        if (request.State is "pending" or "approved" or "available" && !technical.Load().Profiles.Any(profile =>
            profile.Id == request.Profile && Identity(profile) == request.ProfileRevision &&
            (request.State != "available" || ProjectResources.SupportsManagedRoot(profile)))) return "profile_changed";
        return request.State;
    }

    private ProjectEnvironmentRequestView View(ProjectEnvironmentRequest request)
    {
        var state = State(request);
        var canResume = request.State == "pending" && (state is "pending" or "expired") && technical.Load().Profiles.Any(profile =>
            profile.Id == request.Profile && Identity(profile) == request.ProfileRevision && ProjectResources.SupportsManagedRoot(profile));
        return new(request.Id, request.Profile, request.Client, state, ProjectResources.Revision(request),
            request.RequestedAt, request.RequestedAt.AddHours(24), request.DecidedAt, request.Reason,
            canResume || state == "available" ? "project_manager" : "host_administrator",
            canResume ? "resume_project_environment_request" : state switch
            {
                "pending" => "wait_for_environment_decision",
                "approved" or "available" => "get_project_environments",
                _ => "request_project_environment"
            }, request.ProjectId);
    }
}
