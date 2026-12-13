using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRelay.Core;
using AgentRelay.Infrastructure;
using AgentRelay.Protocol;

internal static class McpProjectOnboardingScenarios
{
    internal static async Task RunAsync(string root, (string Distribution, string User, string Root)? wsl = null,
        (string Transport, string App)? portable = null)
    {
        if (portable is null || wsl is not { } native)
        {
            await RunFixtureAsync(root, wsl);
            return;
        }
        Check(!Directory.Exists(root), "Select a new qualification directory.");
        Check(native.Root.StartsWith("/tmp/agent-relay-mcp-onboarding.", StringComparison.Ordinal), "Require an isolated qualification root.");
        var data = McpEntryScenarios.PrepareInstallation(root, portable.Value.Transport, portable.Value.App);
        Task<ProcessOutput> Linux(string script, object input) => LocalProcess.RunAsync("wsl.exe",
            ["-d", native.Distribution, "-u", native.User, "--exec", "/usr/bin/python3", "-B", "-c", script],
            RelayJson.Serialize(input), TimeSpan.FromSeconds(25), CancellationToken.None);
        var setup = await Linux("""
            import json,pathlib,sys
            c=json.load(sys.stdin); root=pathlib.Path(c['path'])
            assert root.parent == pathlib.Path('/tmp') and root.name.startswith('agent-relay-mcp-onboarding.') and not root.is_symlink()
            (root/'fixture-owner').write_text(str(root))
            executable=root/'agent'
            executable.write_text(c['agent'])
            executable.chmod(0o700)
            """, new { Path = native.Root, Agent = LocalAgentCommunicationScenarios.FixtureAgent });
        Check(setup.ExitCode == 0, setup.Error);
        var session = Guid.NewGuid();
        string? defaultWorkspace = null;
        try { await RunFixtureAsync(data, wsl, session, path => defaultWorkspace = path); }
        finally
        {
            var cleanup = await LocalAgentCommunicationScenarios.CleanupFixtureAsync(Linux, native.Root, [session], defaultWorkspace);
            Check(cleanup.ExitCode == 0, cleanup.Error);
        }
    }

    private static async Task RunFixtureAsync(string data, (string Distribution, string User, string Root)? wsl,
        Guid? nativeSession = null, Action<string>? recordSessionWorkspace = null)
    {
        var old = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var peer = Guid.NewGuid();
        var ownerConnection = Guid.NewGuid();
        var peerConnection = Guid.NewGuid();
        var newProjectRequest = Guid.NewGuid();
        var retainedEnvironmentRequest = Guid.NewGuid();
        var token = CancellationToken.None;
        var oldWorkspace = new RelayWorkspace(Guid.NewGuid(), peer, "Existing workspace", Path.Combine(data, "existing-scope"));
        var original = new ProjectConfiguration(1, [new(old, "Existing project")],
            [new(owner, "Creator", "local-files", "fixture"), new(peer, "Peer", "local-files", "fixture")], [oldWorkspace],
            [new(old, owner, "observer", [RelayCapabilities.ReadHistory], []),
             new(old, peer, "main", [RelayCapabilities.ManageProject], [new(oldWorkspace.Id, true)])]);
        var settings = new ProjectSettingsStore(data);
        settings.Save(original);
        if (wsl is { } native)
        {
            Check(native.Root.StartsWith("/tmp/agent-relay-mcp-onboarding.", StringComparison.Ordinal), "Require an isolated qualification root.");
            new SettingsStore(data).Save(new(1, [
                new("fixture", "Isolated WSL Codex", native.Distribution, native.User,
                    RuntimePaths.NativeSession(Guid.NewGuid()), "codex", [], NativeExecutable: nativeSession is null ? null : native.Root + "/agent"),
                new("fixture-claude", "Isolated WSL Claude", native.Distribution, native.User,
                    RuntimePaths.NativeSession(Guid.NewGuid()), "claude", [])],
                ProjectEnvironmentAuthorities: [new(peerConnection)]));
        }
        else
        {
            new SettingsStore(data).Save(new(1, [new("fixture", "Synthetic WSL Codex", "Synthetic", "fixture",
                RuntimePaths.NativeSession(Guid.NewGuid()), "codex", [])]));
        }
        var bindings = new ConnectionStore(data);
        await bindings.CreateAsync(ownerConnection, owner, [old], false, token);
        await bindings.CreateAsync(peerConnection, peer, [old], false, token);
        var anticipated = ProjectOnboarding.Identity("create", ownerConnection, newProjectRequest);
        await new SqliteDocuments<ProjectCreation>(new RelayDatabase(data), "project_creations").SaveAsync(anticipated,
            new(anticipated, ownerConnection, owner, "MCP project fixture"), token);
        VerifyCredentialRestart(data);
        using var remote = new Remote();
        HttpClient Client() => new(remote, false) { BaseAddress = new("https://api.github.com/") };
        const string fixtureCredential = "github_pat_fixture_project_only_0001";
        HttpClient ProjectClient(string credential)
        {
            Check(credential == fixtureCredential, "GitHub receives only the explicitly supplied project credential");
            var client = Client();
            client.DefaultRequestHeaders.Authorization = new("Bearer", credential);
            return client;
        }
        var errors = new ConcurrentQueue<Exception>();
        Guid project;
        var create = new { request_id = newProjectRequest, name = "MCP project fixture" };
        async Task<JsonElement> Call(Guid connection, string name, object parameters)
        {
            var args = JsonSerializer.SerializeToElement(new { name, arguments = parameters,
                _meta = new { agentRelayWireHash = McpStableProtocol.WireHash } }, RelayJson.Options);
            var result = JsonSerializer.SerializeToElement(await McpFacade.CallAsync(new(data, connection), data, connection, args, null, true), RelayJson.Options);
            return result.GetProperty("structuredContent");
        }
        Task<JsonElement> Invoke(Guid connection, string operation, object args) =>
            Call(connection, "invoke_operation", new { call_id = Guid.NewGuid(), operation_id = operation, revision = 1, arguments = args });
        Task<JsonElement> Manage(string op, object args) => Invoke(ownerConnection, op, args);
        static string? Error(JsonElement reply) => reply.TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null;
        static string Revision(JsonElement result, string name) => result.GetProperty(name).GetProperty("revision").GetString()!;
        static string State(JsonElement result) => result.GetProperty("gitHub").GetProperty("state").GetString()!;

        await using (var host = RelayRuntime.Start(data, errors.Enqueue, Client(), ProjectClient))
        {
            var created = await Manage("create_project", create);
            Check(Error(created) is null, created.GetRawText());
            project = created.GetProperty("project").GetProperty("id").GetGuid();
            Check(project == anticipated, "an interrupted creation resumes its retained intent");
            var pending = await Manage("request_project_environment", new { project_id = project, request_id = retainedEnvironmentRequest, profile = "fixture" });
            Check(pending.GetProperty("environmentRequest").GetProperty("state").GetString() == "pending", pending.GetRawText());
            Check((await Manage("create_project", create)).GetProperty("project").GetProperty("id").GetGuid() == project, "request replay");
            Check(Error(await Manage("create_project", new { request_id = newProjectRequest, name = "Replaced" })) == "project_creation_conflict", "creation conflict");
            var discovery = await Call(ownerConnection, "discover_operations", new { limit = 100 });
            Check(discovery.GetProperty("context").GetProperty("projects").GetArrayLength() == 2, "same MCP connection discovers the new scope");
            Check(Error(await Invoke(peerConnection, "attach_project", new { project_id = project })) == "project_invitation_required", "uninvited attach denied");
            Check(Error(await Invoke(peerConnection, "get_project_setup", new { project_id = project })) == "capability_denied", "unrelated project setup invisible");
            var legacyConnector = new GitHubProjectRelay(data, new(old, Guid.Empty, ownerConnection, Remote.Repository,
                7, "results", [42], DateTimeOffset.UtcNow));
            await legacyConnector.CheckScopeAsync(token);
            var operation = new PipeProjectOperationConnection(new(data, ownerConnection), restrictedProjectId: old);
            var discoveryThroughConnector = await operation.DispatchAsync(new(new("configuration")), token);
            Check(discoveryThroughConnector.GetProperty("configuration").GetProperty("projects").GetArrayLength() == 1 &&
                discoveryThroughConnector.GetProperty("configuration").GetProperty("projects")[0].GetProperty("id").GetGuid() == old,
                "existing GitHub connector cannot see new projects attached to its login");
        }

        await using (var host = RelayRuntime.Start(data, errors.Enqueue, Client(), ProjectClient))
        {
            Check((await Manage("create_project", create)).GetProperty("project").GetProperty("id").GetGuid() == project, "project retained after restart");
            var history = await Manage("list_project_environment_requests", new { project_id = project });
            var retained = history.GetProperty("environmentRequests").EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == retainedEnvironmentRequest);
            Check(retained.GetProperty("nextAction").GetString() == "resume_project_environment_request", "legacy request shows direct recovery");
            var resume = new { project_id = project, request_id = retainedEnvironmentRequest,
                expected_revision = retained.GetProperty("revision").GetString() };
            const string resumeOperation = "resume_project_environment_request";
            Check(Error(await Invoke(peerConnection, resumeOperation, resume)) == "capability_denied", "unrelated project agent cannot resume");
            Check(Error(await Manage(resumeOperation, resume with { expected_revision = "stale" })) == "state_conflict", "resume validates the retained revision");
            var resumed = await Manage(resumeOperation, resume);
            var retainedResult = resumed.GetProperty("environmentRequest");
            Check(retainedResult.GetProperty("id").GetGuid() == retainedEnvironmentRequest &&
                retainedResult.GetProperty("state").GetString() == "available", resumed.GetRawText());
            Check(Revision(resumed, "environmentRequest") == Revision(await Manage(resumeOperation, resume), "environmentRequest"),
                "repeating the resume preserves the same request and revision");
            Console.WriteLine("MCP_PROJECT_WSL_RETAINED_REQUEST=PASS");
            var endpoint = Guid.NewGuid();
            var workspace = Guid.NewGuid();
            object Participant(string name, string revision) => new { project_id = project, endpoint_id = endpoint, name, role = "secondary",
                environment = "local", expected_revision = revision };
            var member = await Manage("put_project_participant", Participant("Project files", "new"));
            Check(Error(member) is null, member.GetRawText());
            Check(Error(await Manage("put_project_participant", Participant("Conflict", "new"))) == "state_conflict", "participant revision");
            Check(Error(await Manage("put_project_participant", Participant("Project files renamed", Revision(member, "participant")))) is null, "participant update");
            var createdWorkspace = await Manage("put_project_workspace", new { project_id = project, endpoint_id = endpoint,
                workspace_id = workspace, name = "Synthetic files", expected_revision = "new" });
            Check(Error(createdWorkspace) is null, createdWorkspace.GetRawText());
            Check(Directory.Exists(createdWorkspace.GetProperty("workspace").GetProperty("workspace").GetProperty("location").GetString()), "scoped allocation");
            var hiddenWorkspace = await Invoke(peerConnection, "put_project_workspace", new { project_id = old,
                endpoint_id = endpoint, workspace_id = Guid.NewGuid(), name = "Foreign", expected_revision = "new" });
            Check(Error(hiddenWorkspace) == "capability_denied", "other project cannot allocate against the managed endpoint");
            Check(Error(await Manage("invite_project_connection", new { project_id = project, connection_id = peerConnection })) is null, "invite");
            Check(Error(await Invoke(peerConnection, "attach_project", new { project_id = project })) is null, "accept existing project");
            var grants = await Manage("get_project_access", new { project_id = project, endpoint_id = peer });
            Check(Error(await Manage("set_project_access", new { project_id = project, endpoint_id = peer, expected_revision = Revision(grants, "projectAccess"),
                capabilities = new[] { "file.read" }, workspaces = new[] { new { workspace_id = oldWorkspace.Id, read = true, write = false, replace = false } },
                command_ids = Array.Empty<string>(), all_message_targets = true, message_targets = Array.Empty<Guid>(),
                session_mandates = Array.Empty<object>() })) == "capability_denied", "invited endpoints do not bring workspaces from another project");
            Check(Error(await Manage("set_project_access", new { project_id = project, endpoint_id = peer, expected_revision = Revision(grants, "projectAccess"),
                capabilities = new[] { "message.send", "message.receive" }, workspaces = Array.Empty<object>(), command_ids = Array.Empty<string>(),
                all_message_targets = true, message_targets = Array.Empty<Guid>(), session_mandates = Array.Empty<object>() })) is null, "delegate operational rights");
            var denial = await Invoke(peerConnection, "get_project_setup", new { project_id = project });
            Check(Error(denial) == "capability_denied", "invitation does not imply project management");
            if (wsl is { } nativeEnvironment)
            {
                var before = await Manage("get_project_environments", new { project_id = project });
                Check(before.GetProperty("projectEnvironments").GetArrayLength() == 3, "The registered Codex and Claude profiles are usable without a separate approval");
                foreach (var profile in new[] { "fixture", "fixture-claude" })
                {
                    var managedEndpointId = Guid.NewGuid();
                    var managedWorkspaceId = Guid.NewGuid();
                    var participant = await Manage("put_project_participant", new { project_id = project, endpoint_id = managedEndpointId,
                        name = "Default managed WSL participant", role = "secondary", environment = "wsl:" + profile, expected_revision = "new" });
                    Check(Error(participant) is null, participant.GetRawText());
                    var managed = await Manage("put_project_workspace", new { project_id = project, endpoint_id = managedEndpointId,
                        workspace_id = managedWorkspaceId, name = "Default managed WSL workspace", expected_revision = "new" });
                    Check(Error(managed) is null, managed.GetRawText());
                    var managedPath = managed.GetProperty("workspace").GetProperty("workspace").GetProperty("location").GetString()!;
                    var suffix = "/.agent-relay-workspaces/agent-relay-" + project.ToString("N") + "-" + profile +
                        "/" + project.ToString("N") + "-" + managedWorkspaceId.ToString("N");
                    Check(managedPath.EndsWith(suffix, StringComparison.Ordinal), "Allocation must use the private default, even with no approved request");
                    if (profile == "fixture" && nativeSession is { } session)
                    {
                        recordSessionWorkspace!(managedPath);
                        await VerifyNativeSessionAsync(project, managedEndpointId, managedWorkspaceId, session);
                    }
                    var cleanup = await LocalProcess.RunAsync("wsl.exe", ["-d", nativeEnvironment.Distribution, "-u", nativeEnvironment.User,
                        "--exec", "/usr/bin/rmdir", "--", managedPath, managedPath[..managedPath.LastIndexOf('/')]], "", TimeSpan.FromSeconds(10), token);
                    Check(cleanup.ExitCode == 0, cleanup.Error);
                }
                Console.WriteLine("MCP_PROJECT_WSL_DEFAULT_ALLOCATION=PASS");
                await ApproveEnvironmentAsync("fixture");
                await ApproveEnvironmentAsync("fixture-claude");
                var after = await Manage("get_project_environments", new { project_id = project });
                Check(after.GetProperty("projectEnvironments").GetArrayLength() == 3, "Both approved WSL profiles are visible");
                var nativeEndpoint = Guid.NewGuid();
                var nativeWorkspace = Guid.NewGuid();
                var result = await Manage("put_project_participant", new { project_id = project, endpoint_id = nativeEndpoint,
                    name = "Isolated Linux participant", role = "secondary", environment = "wsl:fixture", expected_revision = "new" });
                Check(Error(result) is null, result.GetRawText());
                var args = new { project_id = project, endpoint_id = nativeEndpoint, workspace_id = nativeWorkspace,
                    name = "Isolated Linux workspace", expected_revision = "new" };
                var allocated = await Manage("put_project_workspace", args);
                Check(Error(allocated) is null, allocated.GetRawText());
                var allocatedAgain = await Manage("put_project_workspace", args);
                Check(Revision(allocated, "workspace") == Revision(allocatedAgain, "workspace"), "repeat preserves the allocated workspace");
                var path = allocated.GetProperty("workspace").GetProperty("workspace").GetProperty("location").GetString();
                Check(path == nativeEnvironment.Root + "/agent-relay-" + project.ToString("N") + "-fixture/" +
                    project.ToString("N") + "-" + nativeWorkspace.ToString("N"), "WSL directory is scoped to the test project");
                Console.WriteLine("MCP_PROJECT_WSL_ALLOCATION=PASS");

                async Task ApproveEnvironmentAsync(string profile)
                {
                    var rejected = new { project_id = project, request_id = Guid.NewGuid(), profile };
                    var rejectedRequest = await Manage("request_project_environment", rejected);
                    var denial = await Invoke(peerConnection, "decide_project_environment_request", new { project_id = project,
                        rejected.request_id, expected_revision = Revision(rejectedRequest, "environmentRequest"), decision = "denied",
                        reason = "Use another approved workspace parent." });
                    Check(Error(denial) is null && denial.GetProperty("environmentRequest").GetProperty("state").GetString() == "denied", denial.GetRawText());
                    var request = new { project_id = project, request_id = Guid.NewGuid(), profile };
                    var submitted = await Manage("request_project_environment", request);
                    Check(Error(submitted) is null && submitted.GetProperty("environmentRequest").GetProperty("state").GetString() == "pending", submitted.GetRawText());
                    Check(Error(await Manage("list_host_environment_requests", new { })) == "capability_denied", "Project owners cannot read the host review queue");
                    var hostQueue = await Invoke(peerConnection, "list_host_environment_requests", new { });
                    Check(hostQueue.GetProperty("environmentRequests").EnumerateArray().Any(item =>
                        item.GetProperty("id").GetGuid() == request.request_id), "Host review authority receives newly created projects without a project-specific grant");
                    var repeated = await Manage("request_project_environment", request);
                    var revision = Revision(submitted, "environmentRequest");
                    Check(Revision(repeated, "environmentRequest") == revision, "Duplicate environment request retains its revision");
                    var decision = new { project_id = project, request_id = request.request_id, expected_revision = revision,
                        decision = "approved", workspace_parent = nativeEnvironment.Root };
                    Check(Error(await Manage("decide_project_environment_request", decision)) == "capability_denied", "Project manager cannot grant its own host request");
                    var approved = await Invoke(peerConnection, "decide_project_environment_request", decision);
                    Check(Error(approved) is null && approved.GetProperty("environmentRequest").GetProperty("state").GetString() == "approved", approved.GetRawText());
                    Check(Revision(approved, "environmentRequest") == Revision(await Invoke(peerConnection, "decide_project_environment_request", decision), "environmentRequest"),
                        "A repeated approval retains the same root and revision");
                }
            }
            var githubConfiguration = new { project_id = project, repository = Remote.Repository,
                inbox_issue = 7, base_branch = "results", author_ids = new[] { 42 }, publish_reply = true, publish_inbox = true, accept_operations = true,
                expected_revision = "new" };
            var change = await Manage("configure_project_github", githubConfiguration);
            Check(Error(change) is null && State(change) == "awaiting_owner_approval", change.GetRawText());
            var withdrawn = await Manage("cancel_project_github_approval", new { project_id = project,
                expected_revision = Revision(change, "gitHub") });
            Check(State(withdrawn) == "approval_cancelled" &&
                State(await Manage("refresh_project_github_approval", new { project_id = project,
                    expected_revision = Revision(withdrawn, "gitHub") })) == "approval_cancelled", "Withdrawal is retained without contacting GitHub");
            change = await Manage("configure_project_github", githubConfiguration with { expected_revision = Revision(withdrawn, "gitHub") });
            Check(State(change) == "awaiting_owner_approval", "A fresh request can follow a withdrawal");
            Check(Error(await Manage("set_project_github_state", new { project_id = project, state = "enabled",
                expected_revision = Revision(change, "gitHub") })) == "github_owner_approval_required", "approval before enabling");
            remote.Challenge = change.GetProperty("gitHub").GetProperty("approvalText").GetString()!;
            Check(change.GetProperty("gitHub").GetProperty("credentialState").GetString() == "missing", "New projects do not inherit the host credential");
            var credentialRequest = Guid.NewGuid();
            var startCredential = new { project_id = project, request_id = credentialRequest, expected_revision = Revision(change, "gitHub") };
            var offer = await Manage("begin_project_github_credential", startCredential);
            Check(Error(offer) is null, offer.GetRawText());
            Check(Error(await Invoke(peerConnection, "begin_project_github_credential", startCredential)) == "capability_denied", "Credential entry requires project management");
            var publicKey = offer.GetProperty("gitHubCredentialOffer").GetProperty("publicKey").GetString()!;
            Check(Error(await Manage("set_project_github_credential", new { project_id = project, request_id = credentialRequest,
                sealed_credential = "invalid-envelope" })) == "github_credential_envelope_invalid", "Reject malformed ciphertext without consuming the request");
            var sealedCredential = new { project_id = project, request_id = credentialRequest,
                sealed_credential = ProjectGitHubCredential.Seal(publicKey, fixtureCredential) };
            var supplied = await Manage("set_project_github_credential", sealedCredential);
            Check(Error(supplied) is null && supplied.GetProperty("gitHub").GetProperty("credentialState").GetString() == "project" &&
                !supplied.GetRawText().Contains(fixtureCredential), supplied.GetRawText());
            Check(Revision(supplied, "gitHub") == Revision(await Manage("set_project_github_credential", sealedCredential), "gitHub"),
                "A repeated credential submission retains its revision");
            var ownerRequest = new { project_id = project, request_id = Guid.NewGuid(), expected_revision = Revision(supplied, "gitHub") };
            var delivered = await Manage("request_project_github_owner_approval", ownerRequest);
            Check(Error(delivered) is null && delivered.GetProperty("gitHub").GetProperty("ownerApprovalDelivery").GetProperty("state").GetString() == "delivered",
                delivered.GetRawText());
            Check(State(await Manage("request_project_github_owner_approval", ownerRequest)) == "awaiting_owner_approval" &&
                remote.OwnerRequestWrites == 1, "The repository receives exactly one review request");
            var approval = new { project_id = project, comment_id = 12, expected_revision = Revision(supplied, "gitHub") };
            Check(Error(await Manage("approve_project_github", approval)) == "github_owner_approval_invalid", "reject a collaborator");
            remote.AuthorIsOwner = true;
            var approved = await Manage("refresh_project_github_approval", new { project_id = project, approval.expected_revision });
            Check(Error(approved) is null && State(approved) == "paused", approved.GetRawText());
            Check(State(await Manage("approve_project_github", approval)) == "paused", "idempotent owner approval");
            await EnableAsync();
        }

        // The MCP-created connector resumes after a host restart and uses the ordinary participant inbox.
        var mandate = Guid.NewGuid();
        remote.Comment = RelayJson.Serialize(new { version = 1, kind = "agent-relay.mission", id = mandate, recipient = peer, text = "Synthetic mandate" });
        await using (var host = RelayRuntime.Start(data, errors.Enqueue, Client(), ProjectClient))
        {
            var cutoff = DateTime.UtcNow.AddSeconds(12);
            Guid? message = null;
            while (DateTime.UtcNow < cutoff && message is null)
            {
                var inbox = await Invoke(peerConnection, "read_participant_inbox", new { project_id = project });
                if (inbox.GetProperty("messages").GetProperty("items").GetArrayLength() > 0)
                    message = inbox.GetProperty("messages").GetProperty("items")[0].GetProperty("id").GetGuid();
                else await Task.Delay(150);
            }
            Check(message is not null, "GitHub mandate reaches the participant after restart");
            var reply = await Invoke(peerConnection, "send_participant_message", new { project_id = project,
                endpoint_id = owner, message_id = Guid.NewGuid(), in_reply_to = message, text = "MCP isolated result" });
            Check(Error(reply) is null, reply.GetRawText());
            cutoff = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < cutoff && remote.Published == 0) await Task.Delay(150);
            if (remote.Published == 0)
            {
                var status = (await Manage("get_project_github", new { project_id = project })).GetProperty("gitHub").GetProperty("connector");
                if (status.GetProperty("retryAt").ValueKind == JsonValueKind.String &&
                    status.GetProperty("retryAt").TryGetDateTimeOffset(out var retry) && retry <= DateTimeOffset.UtcNow.AddMinutes(1))
                {
                    Console.WriteLine("MCP_PROJECT_GITHUB_WAIT=shared traffic budget");
                    cutoff = retry.UtcDateTime.AddSeconds(12);
                    while (DateTime.UtcNow < cutoff && remote.Published == 0) await Task.Delay(400);
                }
            }
            Check(remote.Published == 1, "one private GitHub result");
            var current = await Manage("get_project_github", new { project_id = project });
            Check(State(await Manage("set_project_github_state", new { project_id = project, state = "paused",
                expected_revision = Revision(current, "gitHub") })) == "paused", "pause via MCP");
            current = await Manage("get_project_github", new { project_id = project });
            var revoked = await Manage("revoke_project_github_credential", new { project_id = project,
                expected_revision = Revision(current, "gitHub") });
            Check(State(revoked) == "paused" && revoked.GetProperty("gitHub").GetProperty("credentialState").GetString() == "missing" &&
                Error(await Manage("set_project_github_state", new { project_id = project, state = "enabled",
                    expected_revision = Revision(revoked, "gitHub") })) == "github_credential_missing", "Revocation does not fall back to the legacy credential");
            Check(Error(await Manage("revoke_project_connection", new { project_id = project, connection_id = peerConnection })) is null, "project revocation");
            Check(Error(await Invoke(peerConnection, "read_participant_inbox", new { project_id = project })) == "capability_denied",
                "revocation removes attached access");
            Check(Error(await Invoke(peerConnection, "attach_project", new { project_id = project })) == "project_invitation_required", "revoked invitation cannot reattach");
            Check((await Invoke(peerConnection, "list_projects", new { })).GetProperty("configuration").GetProperty("projects").GetArrayLength() == 1,
                "revocation retains the previous project");
        }
        Check(settings.Load().Memberships.Where(item => item.ProjectId == old).Select(item => RelayJson.Serialize(item))
            .SequenceEqual(original.Memberships.Select(item => RelayJson.Serialize(item))), "original project rights unchanged");
        Check(errors.IsEmpty, string.Join("\n", errors.Select(item => item.ToString())));
        Console.WriteLine("MCP_PROJECT_ONBOARDING=PASS (scoped creation, restart, invitation, resources, GitHub owner approval, one result, revocation)");

        async Task EnableAsync()
        {
            var current = await Manage("get_project_github", new { project_id = project });
            Check(State(await Manage("set_project_github_state", new { project_id = project, state = "enabled",
                expected_revision = Revision(current, "gitHub") })) == "enabled", "enable via MCP");
        }

        async Task VerifyNativeSessionAsync(Guid scope, Guid endpoint, Guid workspace, Guid session)
        {
            var access = await Manage("get_project_access", new { project_id = scope, endpoint_id = endpoint });
            var assigned = await Manage("set_project_access", new { project_id = scope, endpoint_id = endpoint,
                expected_revision = Revision(access, "projectAccess"), capabilities = new[] { "message.receive", "message.send" },
                workspaces = new[] { new { workspace_id = workspace, read = true, write = false, replace = false } },
                command_ids = Array.Empty<string>(), all_message_targets = true, message_targets = Array.Empty<Guid>(),
                session_mandates = Array.Empty<object>() });
            Check(Error(assigned) is null, assigned.GetRawText());
            var opened = await Manage("open_session", new { project_id = scope, endpoint_id = endpoint,
                workspace_id = workspace, session_id = session, name = "MCP onboarding native proof" });
            Check(Error(opened) is null, opened.GetRawText());
            var cutoff = DateTime.UtcNow.AddSeconds(25);
            JsonElement current;
            do
            {
                current = await Manage("get_session", new { session_id = session });
                Check(Error(current) is null, current.GetRawText());
                if (current.GetProperty("session").GetProperty("state").GetString() == "ready") break;
                await Task.Delay(250);
            } while (DateTime.UtcNow < cutoff);
            Check(current.GetProperty("session").GetProperty("state").GetString() == "ready", current.GetRawText());
            var request = Guid.NewGuid();
            var sent = await Manage("send_session_message", new { session_id = session, request_id = request, text = "Fixture exchange" });
            Check(Error(sent) is null, sent.GetRawText());
            cutoff = DateTime.UtcNow.AddSeconds(25);
            do
            {
                current = await Call(ownerConnection, "get_result", new { request_id = request });
                Check(Error(current) is null, current.GetRawText());
                if (current.GetProperty("operation").GetProperty("state").GetString() == "completed") break;
                await Task.Delay(250);
            } while (DateTime.UtcNow < cutoff);
            var work = current.GetProperty("operation");
            Check(work.GetProperty("state").GetString() == "completed" &&
                work.GetProperty("result").GetProperty("output").GetString()?.Contains("Isolated fixture reply", StringComparison.Ordinal) == true &&
                work.GetProperty("nativeAttempts").GetArrayLength() == 1, "One correlated reply through the native WSL session.");
            var closed = await Manage("close_session", new { session_id = session });
            Check(Error(closed) is null, closed.GetRawText());
            File.WriteAllText(Path.Combine(data, "native-onboarding-proof.json"), RelayJson.Serialize(new { scope, endpoint, workspace, session, request,
                nativeAttempts = 1, result = "Isolated fixture reply", modelCalls = 0 }));
            Console.WriteLine("MCP_PROJECT_WSL_SESSION=PASS (single native reply, no model call)");
        }
    }

    private static void Check(bool state, string description)
    {
        if (!state) throw new InvalidOperationException(description);
    }

    private static void VerifyCredentialRestart(string data)
    {
        var previous = Environment.GetEnvironmentVariable(GitHubHttpClient.CredentialVariable);
        try
        {
            const string fixture = "fixture-local-only";
            Environment.SetEnvironmentVariable(GitHubHttpClient.CredentialVariable, fixture);
            using (var first = GitHubHttpClient.TakeHostCredential(data, error => throw error))
                Check(first?.DefaultRequestHeaders.Authorization?.Parameter == fixture, "existing credential loaded into managed connector");
            Check(Environment.GetEnvironmentVariable(GitHubHttpClient.CredentialVariable) is null, "native child environment cannot inherit the credential");
            Check(!File.ReadAllText(Path.Combine(data, "connections", "github-service.bin")).Contains(fixture, StringComparison.Ordinal),
                "credential does not appear in plain text");
            using var restarted = GitHubHttpClient.TakeHostCredential(data, error => throw error);
            Check(restarted?.DefaultRequestHeaders.Authorization?.Parameter == fixture, "protected credential survives process initialization");
        }
        finally { Environment.SetEnvironmentVariable(GitHubHttpClient.CredentialVariable, previous); }
    }

    private sealed class Remote : HttpMessageHandler
    {
        internal const string Repository = "fixture/private-project";
        private readonly string root = "/repos/" + Repository;
        private int published;
        private int ownerRequestWrites;
        internal int Published => Volatile.Read(ref published);
        internal int OwnerRequestWrites => Volatile.Read(ref ownerRequestWrites);
        internal bool AuthorIsOwner { get; set; }
        internal string? Challenge { get; set; }
        internal string? Comment { get; set; }
        private readonly DateTimeOffset issued = DateTimeOffset.UtcNow.AddSeconds(1);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            if (request.Method == HttpMethod.Get)
            {
                if (path == root) return Reply(new { id = 14, full_name = Repository, visibility = "private", owner = new { id = 42 } });
                if (path == root + "/issues/7") return Reply(new { state = "open" });
                if (path == root + "/issues/comments/12")
                {
                    var observed = DateTimeOffset.UtcNow;
                    return Reply(new { issue_url = "https://api.github.com" + root + "/issues/7", body = Challenge,
                        created_at = observed, updated_at = observed, author_association = AuthorIsOwner ? "OWNER" : "COLLABORATOR",
                        user = new { type = "User", id = AuthorIsOwner ? 42 : 99 } });
                }
                if (path == root + "/git/ref/heads/results") return Reply(new { @object = new { sha = "base" } });
                if (path == root + "/issues/7/comments")
                {
                    var entries = new List<object>();
                    if (AuthorIsOwner && Challenge is { } approval)
                    {
                        var observed = DateTimeOffset.UtcNow;
                        entries.Add(new { id = 12, user = new { id = 42 }, created_at = observed, updated_at = observed, body = approval });
                    }
                    if (Comment is { } body)
                        entries.Add(new { id = 21, user = new { id = 42 }, created_at = issued.AddSeconds(30), updated_at = issued.AddSeconds(30), body });
                    return Reply(entries);
                }
            }
            if (path == root + "/issues/7/comments" && request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(token);
                Check(body.Contains("agent-relay:owner-approval-request:") && !body.Contains("github_pat_"), "Approval posting contains correlation and no credential");
                Interlocked.Increment(ref ownerRequestWrites);
                return Reply(new { id = 11 });
            }
            if (path == root + "/git/refs" && request.Method == HttpMethod.Post) return Reply(new { });
            if (path.StartsWith(root + "/contents/", StringComparison.Ordinal) && request.Method == HttpMethod.Put)
                return Reply(new { content = new { sha = "blob" }, commit = new { sha = "commit" } });
            if (path == root + "/pulls" && request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(token);
                Check(body.Contains("MCP isolated result", StringComparison.Ordinal), "publication contains the isolated reply");
                Interlocked.Increment(ref published);
                return Reply(new { number = 25 });
            }
            throw new InvalidOperationException("Unexpected GitHub fixture request " + request.Method + " " + path);
        }
    }
}
