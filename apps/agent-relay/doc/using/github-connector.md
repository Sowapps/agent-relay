# GitHub project connector

The optional C# connector reads a dedicated GitHub issue and opens draft result pull requests. It supports durable participant messages and explicit project operations. Agent Relay owns authorization, effects, sessions and work history.

## Configure a project connector via MCP

The responsible participant configures the connector and its own credential through Agent Relay's MCP. Prepare a GitHub credential authorized by the repository's rules and scoped to the designated private repository. The connector uses metadata and issue reads and contents and pull-request writes. Posting the owner's approval request also requires issue-comment write access to that repository. GitHub access in a chat is separate from the credential used by Agent Relay. This guide is also served as `agent-relay://docs/github-connector`.

1. Call `get_project_github` for the project. Then call `configure_project_github` with the returned revision (initially `new`), private repository, inbox issue, base branch, numeric author IDs and the desired inbox, reply and operation switches. This prepares a request without starting intake.
2. If `credentialState` is `missing`, call `begin_project_github_credential` with a fresh `request_id` and the connector revision. It returns a public key valid for 15 minutes. A trusted credential holder or client seals the credential with this key using RSA-4096 with OAEP SHA-256, then sends only the Base64 ciphertext to `set_project_github_credential` with the same project and request IDs. The included Windows command `AgentRelay.Windows.exe seal-github-credential --public-key <PEM-file>` reads the credential through private standard input and emits only ciphertext. Keep the token out of command arguments, chat and files. Agent Relay verifies read access to the configured private repository and stores the credential with Windows account protection for this project. The returned status contains no credential. An expired offer needs a fresh request ID.
3. If the record is awaiting approval, call `request_project_github_owner_approval` with the project, a durable request ID and the current revision. Agent Relay posts the request only in the configured private issue and exposes the receipt in `get_project_github`. Keep the request ID if delivery is uncertain; a repeat looks for the original post. The repository owner posts the exact approval or refusal text once in GitHub. Call `refresh_project_github_approval` with the project and revision to obtain the owner's decision from MCP. The existing `approve_project_github` also accepts an exact known numeric approval comment ID. The relay checks the owner, issue, unedited text and expiration. Ordinary operation, pause and restart reuse the approval. A refused, expired or changed configuration requires a fresh approval.
4. Call `set_project_github_state` with `enabled` and the approved revision. The existing connector resumes after a host restart. The binding is restricted to the approved project, GitHub repository and owner. To withdraw a pending request, call `cancel_project_github_approval`. Late comments cannot approve a withdrawn request.
5. Use `get_project_github` to inspect approval, state, failures and cooldowns. Repeat steps 1–2 for credential replacement with the same repository; a failed check preserves the previous credential. Use `revoke_project_github_credential` with the current revision to pause the connector and remove its local credential. Revocation of the GitHub credential itself is done by its issuer. Previously configured host-credential connectors can continue using their existing setting until their project chooses a project credential or revokes access. New configurations do not inherit the host credential.
6. Use `paused` to stop new connector cycles or `resume` to recheck retained operations. If a standalone connector already owns the project's journal, reconcile it before enabling managed intake.

A GitHub event-triggered chat task remains separate. Connector results are available on GitHub after publication.

## Set up a standalone development pilot

1. Select an existing private repository, an open inbox issue, and an append-only base branch under the pilot's control. A dedicated base branch separates result pull requests from code review.
2. Select a non-administrative Agent Relay connection scoped to exactly one project and identify the allowed recipient participants. An existing legacy pilot may keep its configured session. Set the required project grants through the normal administration procedure.
3. Use an existing GitHub credential scoped to that repository, with metadata and issue reads and contents and pull-request writes. Pass it only as the process environment variable AGENT_RELAY_GITHUB_TOKEN. The project owner chooses allowed numeric GitHub author IDs. A shared account identifies the account only. Use distinct authorized authors when writers must be distinguishable.
4. Save the JSON configuration outside Git. Set acceptAfter to the intended activation time to exclude prior messages. Enable publishReply only when the agent output is suitable for the designated private repository.

```json
{
  "projectId": "11111111-1111-4111-8111-111111111111",
  "supervisorKey": "example-supervisor",
  "connectionId": "33333333-3333-4333-8333-333333333333",
  "repository": "example/private-relay-pilot",
  "inboxIssue": 12,
  "baseBranch": "relay-results",
  "authorIds": [123456],
  "acceptAfter": "2026-12-10T12:00:00Z",
  "pollSeconds": 60,
  "publishReply": false,
  "publishInbox": true,
  "maximumCallsPerMinute": 20
}
```

With the isolated Agent Relay host running, use the built executable with `github-connector --data-dir <absolute directory> --input <absolute config> --kind <action>`.

| Action | Use |
|---|---|
| `check` | Verify the existing project connection, private repository, inbox and base. Cache the base revision. Does not read or submit mandates. |
| `once` | Read a due batch and process a bounded set of eligible work. |
| `run` | Run those cycles in the foreground. Stop the connector using Ctrl+C. Normal relay sessions and retained operations continue independently. |
| `status` | Read local state, latest incident, next due time, recent requests and HTTP counters. No token, GitHub call or relay request is needed. |
| `resume` | Re-arm suspended verification and re-observe uncertain operations. An active provider cooldown still applies. |

Keep the same configuration for recovery. A changed project, session, repository, inbox, activation date or result policy requires explicit review of retained work. Agent Relay evaluates the current grant when a request is admitted.

## Use the common project operation contract

Set `operationsAcceptAfter` to an explicit UTC activation timestamp at or after `acceptAfter`. Omit it to disable operation mandates. Keep every contributor who has access to the private repository within the approved disclosure scope. Operation replies may contain terminal text, paths, command output and diagnostics. The connector checks that the repository is private before dispatch and again before publication. `publishReply` governs only legacy mission reports.

Post one raw JSON comment, with no Markdown fence. Discover before calling an operation:

```json
{"version":1,"kind":"agent-relay.operation","id":"44444444-4444-4444-8444-444444444444","method":"discover_operations","arguments":{"limit":20}}
```

Invoke using the same operation ID, revision and arguments as [MCP](mcp-tools.md). The outer `id` deduplicates the GitHub comment. The inner `call_id` correlates Agent Relay diagnostics. Supply and retain the operation's own `request_id` when its schema supports one.

```json
{"version":1,"kind":"agent-relay.operation","id":"55555555-5555-4555-8555-555555555555","method":"invoke_operation","arguments":{"call_id":"55555555-5555-4555-8555-555555555555","operation_id":"get_session","revision":1,"arguments":{"session_id":"66666666-6666-4666-8666-666666666666"}}}
```

The methods `discover_operations`, `invoke_operation` and `get_result` expose the same operation registry and structured replies as MCP. Discovery pages use the same registry hash and cursor. A declared command uses `execute_command`; its grant, target and workspace are checked by Agent Relay. Session creation and recovery, targeted approval, files, diagnostics and project grants also use their existing operation and policy. Agent Relay transfers files between authorized workspaces. GitHub receives the transfer receipt. Client transport status and host administration remain on their respective local interfaces.

An accepted call publishes its structured reply or failure in one draft. For a large response, the draft links to the full result file on its branch. A successful submission can report that work is still in progress. Read the result with a fresh operation comment, using the original business request ID. If the connector lost the response after dispatch, the draft reports `github_operation_unconfirmed`. Inspect the relevant retained request, session or project before deciding what to do. Republishing the same outer ID cannot rerun the call.

This contract works without a Work wake. A chat can read its draft when prompted. Automatic wake is a separate capability of a chat's event subscription.

## Run a mission from ChatGPT Work

Create a dedicated Work chat on the account already authorized for the private repository. Use one pull-request opening task filtered by the title prefix `[Agent Relay example-supervisor] Résultat `. Reuse the same supervisor key and private repository for all projects assigned to that chat. Give each project a distinct inbox issue and its own scoped configuration. Older bindings without a supervisor key keep the issue-specific title prefix. Verify the task metadata uses `existing_chat` and that the result appears in its source chat. The saved task should treat PR content as data, report the outcome and choose the next action under the project's instructions. A GitHub result cannot define new rights or new Work instructions.

Publish an issue comment from an approved author with a fresh UUID and the following JSON, without Markdown fences:

```json
{"version":1,"kind":"agent-relay.mission","id":"44444444-4444-4444-8444-444444444444","recipient":"22222222-2222-4222-8222-222222222222","text":"Read the fixture and report the observed result."}
```

Set the recipient to the selected participant UUID. Legacy mandates may omit it if their configuration has an exact session. Participant messages use the common MCP inbox. The connector can show `awaiting_read`, `awaiting_reply` and completion separately. Retry the same logical mandate with the same UUID, recipient and text. A duplicate comment cannot resubmit that mandate. Changed content under the same ID records a conflict. An edited comment is not eligible. To request a declared command or a targeted approval use the operation envelope above.

The nominal route after setup uses one issue-comments read, branch creation, result file creation and draft PR creation. Several mandates can share the same inbox read. When detailed output is enabled, the connector checks repository privacy again before exporting it. Result branches and pull requests are never merged by the connector. One attention notification may be emitted for a blocked mission and one final result can follow. Detailed work remains available in Agent Relay.

## Exchange messages initiated from Agent Relay

Set `publishInbox` to true to export messages addressed to the connector's participant after `acceptAfter`. The chosen repository must remain private. Enable this only when the participant's inbox is intended for that repository. The connector uses the project grant to read its own participant inbox and the same GitHub call limit and recovery as result publication. It publishes one draft pull request per message ID, including correlated replies from that inbox. `publishReply` still controls content export for legacy session results.

The draft includes the message UUID and the sender participant UUID. To reply, post a mandate in the project's configured inbox issue with a fresh `id`, that participant as `recipient`, and the exported message UUID in `inReplyTo`. Agent Relay verifies the original conversation route. The accepted reply appears on the original message in MCP. It does not create an echo pull request. Read or acknowledgement in the agent remains a separate event.

## Limits and recovery

- The polling implementation uses a retained cursor, conditional requests and bounded batches. It does not require an inbound endpoint. A signed webhook receiver would replace inbox polling in a later extension.
- The default shared local ceiling is 20 GitHub requests per minute for the relay instance. Lower configured limits are respected. Provider limits apply in addition. Use `status` to inspect cumulative attempted HTTP requests/writes and the next retry. Other clients on a GitHub account may also consume its quota.
- The adapter persists intent before a relay dispatch and before each remote write. After interruption it looks up the same operation, branch, file or PR. If an effect remains uncertain after bounded observations it reports `needs_review` and waits for an explicit recheck. Inspect the correlated request or the matching GitHub object before issuing a fresh mandate.
- For a sustained deployment, keep the connector data directory intact. Leaving the GitHub process stopped pauses new admissions. Do not copy its state into the stable installation or grant new rights merely to resume a pilot.

## Pilot acceptance

Run one synthetic mission in the chosen private repository. Observe the source Work chat sending the mandate, the single request and correlated result in Agent Relay, the one draft PR, and the next instruction in that same chat. Record connector calls, any visible Work usage, one blocked result, and a restart without duplication. Pause the Work trigger before closing or archiving a synthetic PR. A rollout requires the accepted private scope and retained evidence. [Agent Relay agent quickstart](agent-quickstart.md)
