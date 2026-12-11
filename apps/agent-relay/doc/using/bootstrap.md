# Prepare a relay, add a project and connect an agent

**Utility:** gives a new agent/operator a complete local preparation and configuration path before the MCP quickstart.  
**Usage:** follow in order from the checkout root in PowerShell7. Select the applicable authority branch first. Commands are examples, not permission to install or change another project.

## 1. Establish context and authority

This is the source-checkout administration path. A normal user starting from nothing should first use the accompanied-start/portable route, not compile the application by default. Preserve their existing agent organization, workspace instructions and approval rules. Supply minimal relay-specific structure only when a required project/participant/workspace/permission choice is missing; do not introduce a mandatory planner/reviewer process. Clarify an ambiguous scope before execution and do not infer permission from prerequisites, availability or acceptance of a proposal.

Read root AGENTS.md and the application README. Identify the checkout/installation directory, the chosen data directory, existing main/secondary workspaces, current host and intended agent role. Ask for missing product choices, such as which user project to connect; discover technical facts rather than asking the user to diagnose .NET. Obtain an explicit scope before installing, preparing WSL, editing configuration or replacing a host. A native agent account login is a human authentication action.

| Available access | What this agent can do |
| --- | --- |
| Only a scoped Agent Relay MCP connection | [Create and manage an isolated project](mcp-tools.md#self-service-project-setup), or accept a project invitation. Host deployment and host environment registration remain administrative actions. |
| Authorized local filesystem/shell administration | Prepare/build/deploy in the selected local data scope and apply the existing admin CLI contracts below. This authority is separate from MCP participant rights. |
| Authorized control of this application’s UI | Use its project/profile/connection dialogs. If the agent has no UI automation tool or permission, guide the human using the exact steps below instead of claiming it clicked. |
| No checkout and no connected MCP | First obtain the approved source/application location. MCP-hosted documentation cannot bootstrap a connection that does not exist; README and this guide are the offline entry points. |

Do not infer a Claude/Codex/Gemini provider or Windows/WSL/SSH connection from Main/Secondary roles. Current shipped native profiles support Codex/Claude in WSL; new providers/transports need implemented adapters. Do not use an unrelated running conversation to qualify setup.

## 2. Inspect prerequisites; prepare only what is missing

```powershell
./dev.ps1 doctor -App agent-relay -Json
Get-Command pwsh.exe, python.exe -ErrorAction Stop
```

Doctor distinguishes SDK/debugger presence from qualification. `setup` installs/verifies pinned tools in the workspace’s private local/toolchains/cache, not a global SDK. It does not install Python, WebView2, WSL or native clients. If the SDK/debugger/cache is missing, explain the local download/disk changes and obtain installation authorization before:

```powershell
./dev.ps1 setup -App agent-relay
./dev.ps1 qualify -App agent-relay
./dev.ps1 doctor -App agent-relay -Json
```

Use `-Offline` only with already cached pinned packages. Do not retry offline restores against missing packages indefinitely; an authorized online restore uses the configured official NuGet source and existing lock files. Do not install another SDK globally or change PATH as a workaround.

The normal UI requires an installed Windows WebView2 runtime. After starting the selected scope, the explicit render check below verifies the installed runtime and own-window capture boundary; an absent runtime must be reported clearly, never silently installed. A native diagnostic fallback/available relay does not prove WebView rendering succeeded. Install a missing runtime only with authorization, using the official [Microsoft WebView2 runtime distribution instructions](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution). Prefer the supported Evergreen runtime for this application; a per-user installation avoids requiring a machine-wide installation when permitted. Do not bundle/install an arbitrary browser or bypass a security prompt. Source build/startup does not install it.

For actual native WSL work, additionally establish the selected installed distribution, Linux username, native client executable/login and existing Linux workspace. If those are absent, agree on preparation separately. Do not invoke the broad `prepare` application mode blindly: it uses configured/default distribution/user and provisions WSL files. The local-only example below needs none of WSL, tmux or a model.

## 3. Build and select a fresh or existing data scope

```powershell
./dev.ps1 build -App agent-relay -Offline
./dev.ps1 test -App agent-relay -Offline
```

Omit Offline for an authorized locked restore when the private cache needs packages. Ordinary tests exercise local application processes and storage; native paid-agent acceptance is separate. Do not run its agent phase just to prepare documentation or register a connection.

Normal deployment data, runtime and reports live under this checkout’s var/apps/agent-relay. Explicit developer test scopes under local/apps/agent-relay are also accepted; local/ is never an application default. Use a clearly named scope; never silently substitute its default data directory for the operator’s selected one. This example uses a new scope and explicitly owned demonstration workspaces:

```powershell
$workspaceRoot = (Get-Location).Path
$relayData = Join-Path $workspaceRoot 'var/apps/agent-relay/bootstrap-example'
$relayReports = Join-Path $workspaceRoot 'var/apps/agent-relay/deployment/bootstrap-example'
$mainWorkspace = Join-Path $workspaceRoot 'local/apps/agent-relay/bootstrap-example/workspaces/main'
$peerWorkspace = Join-Path $workspaceRoot 'local/apps/agent-relay/bootstrap-example/workspaces/peer'
$requestDirectory = Join-Path $workspaceRoot 'local/apps/agent-relay/bootstrap-example/requests'
New-Item -ItemType Directory -Force $mainWorkspace, $peerWorkspace | Out-Null
./apps/agent-relay/tools/export-mcp.ps1 -DataDirectory $relayData -PrepareRuntime
$runtime = Get-Content -LiteralPath (Join-Path $relayData 'mcp-runtime.json') -Raw | ConvertFrom-Json
```

For a real existing project, supply its existing authorized workspaces instead of creating demo folders. Export stages the built content-addressed runtime and client fragments, not a running host or project. Default `dev.ps1 run` uses its own default data scope; use the explicit launcher/publisher below for this chosen scope.

## 4. Generate, review and apply an additive project request

The [reviewable request example](examples/new-project-request.ps1), also available as the read-only MCP resource `agent-relay://docs/new-project-request`, reads the complete existing project configuration and appends a new project, identified endpoints, workspaces and memberships. It writes proposed JSON/context only. It does not apply settings, start WSL, create sessions or call a model. UUIDs are generated; do not edit them to impersonate another participant. A resource is text to review, not an executable MCP command; local execution still requires authorized shell access and this checkout's administrative runtime.

```powershell
./apps/agent-relay/doc/using/examples/new-project-request.ps1 -DataDirectory $relayData -Name 'Bootstrap example' -MainWorkspace $mainWorkspace -PeerWorkspace $peerWorkspace -OutputDirectory $requestDirectory -LocalOnly
Get-Content -LiteralPath (Join-Path $requestDirectory 'configure-project.request.json')
```

LocalOnly declares two local-file participants and read-only discovery/history rights. It intentionally cannot run an AI session or arbitrary commands. It is the safe preparation/MCP-discovery demonstration, not a simulated agent response.

Check the full proposed configuration against the previous relay-projects.json: all earlier projects/endpoints/workspaces/memberships must be retained, and only the requested grants added. The admin contract replaces the complete configuration; never submit only the new project to an existing data scope. Apply after that review and within the already authorized scope:

```powershell
& $runtime.executable admin --data-dir $relayData --input (Join-Path $requestDirectory 'configure-project.request.json')
if ($LASTEXITCODE -ne 0) { throw 'Project configuration was not applied; inspect the returned error.' }
```

The application takes an exclusive offline ownership lock, or uses its authenticated admin pipe when the host is running. Active host work blocks configuration changes; do not bypass that guard. Before offline maintenance of an existing scope, establish that unfinished/uncertain operations do not require preserving the old context. Successful configuration returns the new project data; a retained before-file backs up existing JSON. An admin CLI route does not create authority for a scoped MCP participant.

If another administrator changed configuration after request generation, regenerate/review rather than overwriting their additions. The example is for deliberate serialized administration, not a concurrent configuration transaction protocol. To add a second project, use a fresh request directory and rerun: the existing central configuration is merged again.

### Authorize a WSL environment reviewer

The host administrator registers a trusted reviewer once by adding `{"connectionId":"<reviewer-connection-uuid>"}` to `projectEnvironmentAuthorities` in the reviewed technical configuration. That authority is limited to WSL environment requests across projects and uses `list_host_environment_requests`. To authorize only one project, include `"projectId":"<project-uuid>"`. The latter connection must already be scoped to that project and uses `list_project_environment_requests`. Both decide through `decide_project_environment_request` and acquire no other project rights. Preserve the other profiles, authorities and settings. Apply an explicit `{"operation":"configure","configuration":{...}}` request with the administrative command in this section. Project managers cannot grant this host authority. See the [request and decision procedure](mcp-tools.md#request-a-wsl-environment-through-mcp).

### Grant native approval for one project

Use the project and participant UUIDs returned by discovery. The designated principal needs `session.approval` on that project to decide a native prompt through MCP, in addition to management access on the session. Creating a principal or upgrading an installation does not add that grant.

If another authorized participant has `project.access.manage`, use [the revision-checked access operations](mcp-tools.md#local-participants-and-project-access). The access administrator cannot edit their own grants. Otherwise the authorized host administrator uses the authenticated `configure_projects` CLI procedure above. Start with the current complete configuration, add `session.approval` to the intended membership only, and compare the proposal to the current data before applying it. Preserve all workspace and command grants, message targets, mandates and other memberships. If the host reports `busy`, wait for admitted work to finish and recheck the configuration.

Verify from the participant's existing connection. `discover_operations` shows `session.approval` in the matching project membership. `read_session_terminal` should then show `canDecideApproval: true` for a recognized prompt on the selected session. The verification reads the invite without deciding or resubmitting the request. Each later decision uses that session's current approval revision.

### Register existing Git worktrees as project workspaces

In the owned WSL repository, use `git worktree list --porcelain` to discover paths and `git worktree add -b <branch> <path>` when a new tree is needed. Use `git status --short` inside the target before moving or removing it. `git worktree move`, `lock`, `unlock` and `remove` are Git commands run directly in WSL with the operator's normal rights. Reserve a separate integration worktree for the designated integrator. Avoid concurrent operations that mutate shared Git metadata even when agents edit separate trees.

In the full reviewed `configure-projects` request, add a named workspace per existing absolute Linux worktree path and endpoint. Give each workspace its own UUID. In the membership entries grant only the explicit workspace IDs and access modes needed by each sender and receiving endpoint. Assign the workspace ID when opening a session. Agents can share an authorized workspace. The project owns coordination and the Git lifecycle. For a moved worktree, verify its new path and update the authorized configuration explicitly. A retained session tied to the old assignment may require a separately assigned session. A genuinely different directory should use a new workspace UUID.

### Configure a real native participant

First create/identify a technical profile using the UI steps in section7. Then read the selected data directory’s relay-config.json and take the exact intended profile ID; do not guess it from a client name. Generate the same example without LocalOnly:

```powershell
# Values below must come from the operator’s selected workspaces and existing profile.
$profileId = '<existing-profile-id>'
$linuxWorkspace = '<existing-absolute-Linux-workspace>'
$nativeRequests = Join-Path $workspaceRoot 'local/apps/agent-relay/bootstrap-example/native-requests'
./apps/agent-relay/doc/using/examples/new-project-request.ps1 -DataDirectory $relayData -Name 'Native project' -MainWorkspace $mainWorkspace -PeerWorkspace $linuxWorkspace -ProfileId $profileId -OutputDirectory $nativeRequests
$requestDirectory = $nativeRequests # Subsequent apply/connection commands must use this chosen project.
```

Review/apply its configure-project.request.json with the same admin command, then bind its principal as below. The native example uses wsl-agent with the existing profile binding and minimal read/session/message rights; local file mutation and direct command identifiers are not granted implicitly. Workspace existence/login/native readiness are checked before use, not claimed by saving configuration. For deliberate write/transfer/direct-command permissions use the project dialog’s explicit choices or a reviewed full configuration. Do not grant every capability to make a failed test pass.

## 5. Create a scoped MCP connection, then start/deploy

The example also writes connection.request.json, binding only its new principal to its new project. Creating a project alone does not create that MCP connection. Apply the existing admin connection contract:

```powershell
& $runtime.executable admin --data-dir $relayData --input (Join-Path $requestDirectory 'connection.request.json')
if ($LASTEXITCODE -ne 0) { throw 'Scoped connection was not created.' }
$context = Get-Content -LiteralPath (Join-Path $requestDirectory 'example-context.json') -Raw | ConvertFrom-Json
```

On this offline/new scope, set only the nonsecret connection reference in its runtime pointer; actual credential material stays protected in the selected data directory, never in arguments, docs or workspaces:

```powershell
$pointerPath = Join-Path $relayData 'mcp-runtime.json'
$pointer = Get-Content -LiteralPath $pointerPath -Raw | ConvertFrom-Json -AsHashtable
$pointer.connectionId = $context.connectionId
$pointer | ConvertTo-Json | Set-Content -LiteralPath ($pointerPath + '.pending') -Encoding utf8
Move-Item -LiteralPath ($pointerPath + '.pending') -Destination $pointerPath -Force
./apps/agent-relay/tools/publish-local.ps1 -DataDirectory $relayData -ReportDirectory $relayReports -Show
if ($LASTEXITCODE -ne 0) { throw 'Publication failed; inspect its deployment result/rollback.' }
```

For a running installed scope, prefer Console technique → Paramètres → Préparer la connexion MCP de ce projet after selecting the intended project/principal, or perform serialized authorized maintenance; do not race direct pointer edits against another operator. New principal/connection selection affects newly opened facades, not an already connected participant’s identity.

The publisher preflights a copied database/configuration, checks exact recorded host identity and idle work, retains rollback material, confirms local health and preserves the scoped connection reference. Reuse that scope’s matching reports directory containing its host.json. Never copy an unrelated process record merely to force replacement. If ownership metadata is missing/ambiguous, identify the actual host before proceeding. A refused busy/foreign host must remain running.

Later manual launch/reopen uses the stable installed launcher, explicitly selecting these data:

```powershell
python.exe -B ./apps/agent-relay/tools/launch-installed.py --data-dir $relayData --show
```

Once running, verify the rendered UI on these explicit data rather than equating a healthy pipe with a working window:

```powershell
./apps/agent-relay/tools/render-interface-check.ps1 -Name bootstrap-ui -DataDirectory $relayData
```

This opens a separate own-render verification surface and captures only the application content, without a desktop screenshot or model call. It requires the test project built above and the selected relay running. It does not depend on ignored prototype fixtures that may be absent in a new checkout. Native UI interaction/notification-area gestures remain separate checks.

The installed launcher waits for exit and reuses an already running owner of the same scope. It does not register automatic startup. Use a hidden background helper/process when the agent needs to continue shell work; keep process metadata and do not leave an untracked helper. Quitter is the normal human shutdown. Closing the window only hides it. A separate data scope is a separate relay instance/icon, so do not accidentally start multiple scopes as though they were one application.

## 6. Connect the client and prove the actual MCP path

For local participant access from a WSL agent session, create an explicit non-administrative MCP connection for the receiving agent's endpoint and this project only. Set `nativeConnectionId` on that participant's central project membership. The WSL adapter attaches the installed MCP entry as `relay_project` at the next session start. The existing `relay` channel continues to carry the conversation's replies. The local adapter uses Windows interop and the installed bootstrap on the same trusted workstation. Secrets stay in the Windows credential store. Coordinate an explicit reopen of an existing conversation when applying a changed connection.

Give the project supervisor `project.access.manage` if they should configure the project's operational grants, command IDs, recipient lists and session mandates. The application administrator prepares participant identities and connections. See the [project access operations](mcp-tools.md#local-participants-and-project-access).

Read the generated mcp.codex.toml / mcp.windows.json in the selected data directory. They launch the fixed PowerShell 7 entry, which supplies the explicit var runtime path to the checked self-contained C# transport; no secret is passed on the command line. It follows the selected worker/gateway without rewriting client settings for every release. Register only the reviewed shared connection in supported client settings, preserving its explicit participant binding and unrelated configuration. Do not create a dedicated server per agent. Initial migration from a legacy typed registration remains separate from subsequent generic updates.

1. Read resources/list → agent-relay://docs/quickstart if resources are available. A new facade advertises packaged guides; an old connected facade may need the client’s normal reconnect.
2. Call list_projects. Confirm the expected project UUID and principal membership from example-context.json. Only allowed projects/rights should appear. An enabled settings row is insufficient proof.
3. For LocalOnly, call list_results and list_sessions with that project_id; empty bounded lists are a valid initial result. It has no native-agent capability. Do not call open_session just to force a response.
4. For a configured/authorized native participant, follow the [agent quickstart](agent-quickstart.md): select exact endpoint/workspace, create/reuse a named session, inspect readiness, send authorized bounded work and retain request/task IDs. Opening/inspecting a native session may start/contact WSL; a model turn requires actual task authorization. Handle native account login/approval explicitly.
5. Keep inbox cursors and inspect unknown results before any new attempt. No reply text is an instruction to execute arbitrary commands.

For repeatable preparation diagnostics, check-mcp-docs.py reads packaged documentation with a fresh stdio client and validates examples without executing their operational calls. The bootstrap verification helper described in the tools README tests actual admin/project/connection/discovery routes on separate data. Neither is a substitute for a real authorized native-agent conversation qualification.

## 7. Guide the human using the real interface

| Human goal | Exact path/action | Expected result / caution |
| --- | --- | --- |
| Find general preferences or every project | Réglages → Général / Projets | General settings retain no hidden project selection. Projets includes archived entries and offers titled icon actions for opening the project or its dedicated settings and archive/reactivate/cancel-pending, without project configuration forms. |
| Read one project's configuration context | Open that project → Réglages | Dedicated project view: participants, environment connections, its granted workspaces and permissions. Archived projects open from the general directory with history retained. |
| Archive/reactivate a project | Réglages → Projets → Archiver / Réactiver | Confirm, finish/resolve work and close sessions first. Verification is locked; failures leave the old state, and uncertain transport requires refresh. Reactivation starts no task/session. |
| Prepare a technical native profile | Réglages → Outils d’administration et de diagnostic → Console technique → Paramètres → Profils techniques | Nouveau profil offers Type(Agent Codex/Agent Claude/Commandes WSL), Distribution, Utilisateur WSL, dedicated /srv/agent-relay/var/apps/agent-relay runtime, optional executable. Replace defaults with discovered/selected facts. This runtime is distinct from the project workspace. |
| Prepare missing dedicated WSL files | In Profils techniques, fill selected distribution/user, then Préparer un espace WSL dédié, then Enregistrer et fermer | This button changes WSL-owned runtime/configuration files; it requires corresponding preparation authorization. It is not native account login and does not prove model readiness. Do not ask the human to guess paths/.NET details. |
| Add a native relay project | Réglages → Outils d’administration et de diagnostic → Ajouter un projet | Fill Nom du projet relayé, Main/Principal, existing Windows workspace, Secondary/Secondaire profile and existing absolute Linux workspace. Select only intended local-work/transfer/direct-command rights, then Créer le projet. The current UI wizard requires a configured native profile; use the admin local-only example for the diagnostic nonnative case. |
| Bind this project’s MCP principal | Console technique: select project/principal, then Paramètres → Préparer la connexion MCP de ce projet | Writes a scoped connection reference; register/reload the client separately. Existing clients do not silently change identity. |
| Find historical work | Project → Tâches / Activité / Messages; Période: Tout l’historique, États: Tous les états | Counts distinguish visible, matching and loaded records. Effacer les filtres / Charger plus explain empty/partial history. |
| Read a session discussion | Project → Sessions → Conversation | Retained requests/results/replies/reports; not a full imported native transcript. Charger les échanges précédents loads older scoped records. |
| Inspect/review an alert | Examiner opens the drawer; cross or explicit button marks that revision examined | Its actual failure remains in Activity; success offers Retrouver dans l’historique. Native approval is not granted. |
| Keep the relay running / exit | Window X hides; tray Ouvrir or installed launcher --show reopens; Réglages advanced section → Quitter Agent Relay exits | Host must run for MCP. Another data scope has another instance/icon; native sessions remain independent. |

If the agent has no approved computer-use tool, explain these steps and the expected result; do not pretend to have inspected the user’s screen. Capture/control only the owned application when authorized, never unrelated foreground windows or a locked desktop. Native client authentication must be completed by the human through its normal login flow, not by sharing credentials in chat.

## Failure and recovery checkpoints

| Symptom | Check / next action |
| --- | --- |
| doctor reports missing/unqualified tools | Use the approved local setup/qualification path; do not infer readiness from an SDK folder alone. |
| UI renderer missing | Explain WebView2 requirement/fallback; no automatic installation. |
| No native profile / wrong distribution | Select/create the intended binding in the profile editor before the project wizard; do not improvise a foreign session/root. |
| Project disappears from discovery | Check selected data pointer, new connection reference, bound project membership and actual client reload; do not add privileges to the old participant blindly. |
| Add-project/update refused while busy | Preserve running work and wait/inspect; never bypass active-work or ownership locks. |
| Empty histories | Distinguish a fresh project from date/state filters and unrequested earlier pages. An empty list is not an MCP connection failure. |
| Publication fails | Inspect that transaction’s result.json and rollback snapshot; do not report healthy from a process exit alone. |
| Native authentication/unknown outcome | Human login or retained-result investigation as appropriate; no automatic replay, reinstall or credential dump. |

Before leaving, record the selected data/report directory, runtime/host metadata, added project/participant/connection UUIDs, exact passed checks and remaining native prerequisites. Do not publish data, credentials or local history. Version/tag/GitHub work is separate.

## Updating an existing source installation

Use the standard command from the checkout, with its existing data scope (never substitute a workspace):

```powershell
./apps/agent-relay/tools/update-local.ps1 -DataDirectory <absolute-existing-relay-data-directory> -Show
```

It stages/checks the runtime, guards version/contract uniqueness, deploys with backups, exports a retained native MCP launcher and updates only matching existing repository/user agent_relay registrations. Connection UUIDs and unrelated settings remain unchanged. It authenticates each preserved principal before registration writes. This does not add projects, grant rights or publish a GitHub release. Report paths and pending client reload are part of the result. A different project-specific registration can be included explicitly using update-connections.py --config; do not scan/rewrite arbitrary projects.

Current selected-release updates require the generic transport, its four-tool wire and a qualified candidate. The C# transaction waits for owned transport readiness, publishes the fixed bootstrap and reconciles the existing startup choice before reopening admission. Its retained runner resumes only an execution-authorized transaction. Legacy registrations require the separate initial migration; a fresh client is not proof that an old typed conversation migrated. No restart-Codex or countdown completion claim is valid.
