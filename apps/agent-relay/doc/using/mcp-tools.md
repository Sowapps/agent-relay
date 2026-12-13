# MCP tool reference

**Utility:** lists the shipped participant-facing tool contract.  
**Usage:** discover `tools/list` for the live schema; start with the [agent guide](agent-quickstart.md). Served as resource `agent-relay://docs/tools`.

## Fixed tool envelope

| Tool | Arguments | Purpose |
| --- | --- | --- |
| `get_connection_status` | `{}` | Bound identity, compatibility and common update state |
| `discover_operations` | Optional `project_id`, `cursor`, `limit` (1–100), `registry_hash` | Current operation schemas/revisions and authorized context; follow returned cursors |
| `invoke_operation` | `call_id`, `operation_id`, positive `revision`, object `arguments` | Invoke once using a discovered supported revision and existing project policy |
| `get_result` | `request_id` | Read the retained work outcome without replay |

`call_id` is correlation only. Preserve business `request_id` inside operation arguments separately. Discovery does not grant permission. The operation registry can change while this four-tool wire stays unchanged. Inspect actual `inputSchema`, supported revision and schema hash rather than memorizing a release's input format. `operation_revision_unsupported` requires rediscovery for a new submission, never automatic replay of uncertain work.

For example, after discovery returns an operation ID/revision:

```json
{"tool":"invoke_operation","arguments":{"call_id":"<new-uuid>","operation_id":"list_projects","revision":"<discovered-positive-integer>","arguments":{}}}
```

Replace the revision placeholder with a JSON integer. All rows below are **operation** arguments passed inside this envelope. `get_result` is also directly available. Use the fixed `get_connection_status` tool for connection status. An older typed server needs the initial maintainer migration, not new project grants.

## Operation arguments

Parameters ending in `_id` are UUIDs except a declared `command_id` and GitHub's numerical IDs. Generate request/session IDs locally and obtain existing resource IDs from discovery.

## Self-service project setup

An authenticated participant can create an isolated project and become its responsible participant using the same MCP connection. Existing project grants remain in place. The relay binds creation to the authenticated connection and the business request ID. Keep that ID until the outcome is confirmed. Project names are labels and can repeat.

1. Invoke `create_project` with `name` and `request_id`. If a response was lost, repeat both original values. The response includes the project ID and its link. Call `list_projects` or `discover_operations` with that ID to confirm visibility.
2. Read `get_project_setup` and `get_project_environments` for the new `project_id`. Use `put_project_participant` with a new `endpoint_id`, a name, role and an available environment. Use `put_project_workspace` with that endpoint and a new `workspace_id`. Allocation uses a relay-managed directory. Pass `expected_revision: "new"` on creation and preserve the returned revision for edits. Existing settings keep their current workspace grants.
3. Use `get_project_access` and `set_project_access` to grant the participant the required operational capabilities. Role labels do not imply capabilities. Existing policy checks prevent self-assignment of additional rights and keep imported workspaces within the authorized project.
4. To invite an existing MCP agent, obtain its connection ID from its own connection status. Call `invite_project_connection` with the project and that ID. The recipient calls `attach_project` with the project ID. The initial membership carries no operational rights. The responsible participant can revoke this added link with `revoke_project_connection`. Other project links remain in place.
5. To connect a private GitHub inbox, follow the [project connector setup](github-connector.md#configure-a-project-connector-via-mcp). Use direct MCP for creation, connection linking and connector setup.

Local file allocation is available by default. Windows command profiles appear when the host explicitly allows project binding. For a legacy workspace outside those managed directories, use an existing host-approved mapping. Registration through MCP does not grant filesystem access outside the selected environment.

### Request a WSL environment through MCP

For ordinary managed WSL access, the project agent selects a profile from `get_project_environments`, creates a participant and workspace, then opens the session. This uses the private project workspace and needs no reviewer. The legacy request and decision operations below apply to an explicitly selected alternate host resource.

To recover an existing WSL request for a profile now available through managed access, find the original ID and revision with `list_project_environment_requests`. If its `nextAction` is `resume_project_environment_request`, call that operation with `project_id`, `request_id` and `expected_revision`. It records the original request as `available` and can be repeated safely. The state confirms eligibility for the managed route. Creating the participant, workspace and session remains explicit.

1. For the existing project, call `get_project_environments` and use a registered Codex or Claude profile from `projectEnvironments` directly. If no custom root is configured for a registered non-root account, Agent Relay creates the project workspace in its private managed directory inside that account's WSL home. Existing folders and sessions retain their paths. Use `requestableEnvironments` when you need an explicitly approved alternate root or when no eligible profile is available.
2. Call `request_project_environment` with `project_id`, a durable `request_id`, and the selected `profile`. Keep the returned ID. Equivalent pending requests reuse the existing request. Use `list_project_environment_requests` to see the revision, decision, reason and next action. Use `cancel_project_environment_request` to withdraw a pending request, with its current revision and a reason. Requests expire after 24 hours; request again with a fresh ID after a refusal, expiry or change of profile.
3. The host-authorized connection for that project reads the same queue and calls `decide_project_environment_request` with its revision and an approval or refusal. Approval selects an existing canonical parent writable by the profile's WSL account; Agent Relay creates a private directory specific to the project and profile. Refusals include a reason. Host authority is assigned separately from project permissions; see [administrator setup](bootstrap.md#authorize-a-wsl-environment-reviewer).
4. On approval, re-read `get_project_environments`, then use the existing participant and workspace operations. Existing host-approved roots and existing workspaces are retained. The host selects separate WSL accounts where isolation from native processes sharing one Linux account is required.

## Project work operations

| Operation | Required arguments | Optional arguments / effect |
| --- | --- | --- |
| list_projects | none | Authorized contexts and explicit rights |
| create_project | name, request_id | Create an isolated project and attach the caller |
| attach_project | project_id | Attach this connection after a project invitation |
| invite_project_connection | project_id, connection_id | Invite a connection to this project |
| revoke_project_connection | project_id, connection_id | Remove a project invitation or the access attached through it |
| get_project_setup | project_id | Read project participants, workspaces and revisions |
| get_project_environments | project_id | Read available and requestable project environments |
| put_project_participant | project_id, endpoint_id, name, role, environment, expected_revision | Configure a participant in an available environment |
| put_project_workspace | project_id, endpoint_id, workspace_id, name, expected_revision | Allocate or rename a managed workspace |
| list_host_environment_requests | none | Pending WSL requests for a registered host reviewer |
| list_project_environment_requests | project_id | Retained requests for the selected project |
| request_project_environment | project_id, request_id, profile | Request a Codex or Claude WSL environment |
| resume_project_environment_request | project_id, request_id, expected_revision | Recover an existing request through managed WSL access, retaining its ID |
| cancel_project_environment_request | project_id, request_id, expected_revision, reason | Withdraw a pending WSL request |
| decide_project_environment_request | project_id, request_id, expected_revision, decision | Host reviewer only. Approval needs workspace_parent, refusal needs reason |
| begin_project_github_credential | project_id, request_id, expected_revision | Open sealed credential entry for a connector |
| get_project_github | project_id | Read connector configuration, approval, status and diagnostics |
| configure_project_github | project_id, repository, inbox_issue, base_branch, author_ids, publish_inbox, publish_reply, accept_operations, expected_revision | Prepare a private connector. Optionally select supervisor_key |
| approve_project_github | project_id, comment_id, expected_revision | Verify a known exact owner's approval comment |
| set_project_github_state | project_id, state, expected_revision | Enable, pause or resume the configured connector |
| set_project_github_credential | project_id, request_id, sealed_credential | Validate and retain the sealed credential for the project |
| revoke_project_github_credential | project_id, expected_revision | Pause and remove the connector credential |
| request_project_github_owner_approval | project_id, request_id, expected_revision | Deliver the private approval request or observe a retained delivery |
| refresh_project_github_approval | project_id, expected_revision | Verify the repository owner's decision |
| cancel_project_github_approval | project_id, expected_revision | Withdraw a pending GitHub approval request |
| send_participant_message | project_id, endpoint_id, message_id, text | Register a durable message. Optionally supply in_reply_to |
| read_participant_inbox | project_id | Read durable messages for the bound participant |
| ack_participant_message | project_id, message_id | Retain acknowledgement of a delivered message |
| get_participant_message | project_id, message_id | Read a message, acknowledgement and first reply |
| set_project_state | project_id, state, expected_state | Explicit project.manage grant; active/archived transition, guarded preflight; never stops or replays work |
| get_project_access | project_id, endpoint_id | Read one participant's operational grants and revision with project.access.manage |
| set_project_access | project_id, endpoint_id, expected_revision, capabilities, workspaces, command_ids, all_message_targets, message_targets, session_mandates | Replace one participant's operational grants with project.access.manage |
| get_project_reactions | project_id | Read the revision, rules and declared project command targets |
| set_project_reactions | project_id, expected_revision, rules | Replace the rules for an existing project |
| list_reaction_results | project_id, source_request_id | Read the receipt and decision for each reaction to the source message |
| list_profiles | none | Compatibility alias of list_projects |
| inspect_host | project_id, endpoint_id | Explicit environment inspection |
| execute_command | project_id, endpoint_id, workspace_id, command_id | request_id, after_request_id (revision 2); configured direct command, no model |
| open_session | project_id, endpoint_id, workspace_id, session_id, name | `additional_workspace_ids` in revision 2. Prepare/start a conversation without a model prompt |
| set_session_workspaces | session_id, change_id, expected_revision, workspace_ids | Record the full additional write-root list for a retained Codex WSL session |
| list_sessions | project_id | Query fields below; project managers can also see other participants’ retained sessions |
| get_session | session_id | Inspect native readiness |
| read_session_terminal | session_id | Read the live viewport. Requires session management access on the session or its project |
| decide_session_approval | session_id, decision, revision | Approve once or refuse a reviewed Codex or Claude prompt. Also requires session.approval |
| input_session_terminal | session_id, input_id, viewport_revision | Supply exactly one of `key` or `text` to send a reviewed key or paste a printable line. Also requires session.approval |
| send_session_escape | session_id | Send one Escape with session management access on the session or its project |
| get_agent_status | session_id | Alias of get_session |
| rename_session | session_id, name | Preserve conversation UUID/context |
| start_session | session_id | Explicit model-free start/reconnection |
| start_agent | session_id | Alias of start_session |
| reopen_session | session_id | Reopen the same retained conversation |
| send_session_message | session_id, text | request_id, task_id, after_request_id (revision 2), wait_for_delivery and delivery_wait_seconds (revision 3); starts an authorized model turn |
| send_agent_message | session_id, text | request_id, task_id; compatibility alias |
| interrupt_session | session_id | Request interruption, not rollback |
| close_session | session_id | Revision 2 accepts optional request_id to guard the exact approval cancellation; also closes an idle terminal |
| get_result | request_id | Retained result; uncertain receipt recovery never replays execution |
| change_project_request | request_id, expected_revision, action | Edit a project's request, disable it, remove it from ordinary listings or restore it |
| reschedule_project_request | request_id, new_request_id | Submit an explicitly linked new attempt; optional session_id and message text |
| cancel_operation | request_id | Record targeted cancellation; optional text in revision 2 |
| inspect_transfer | request_id | Inspect owned partial of an idle transfer |
| cleanup_transfer | request_id | Explicitly remove only owned temporary partial, preserve final file |
| list_results | project_id | Query fields below; newest-first previews. Revision 3 supports consistent pagination |
| list_events | project_id | Newest-first state events and project incidents. Search by diagnostic, call or request ID, operation or error code |
| read_inbox | project_id | Query fields below; native import, oldest-first consumer cursor |
| transfer_file | session_id, source, destination | request_id, replace; one file with explicit artifact identities |

Common query fields: endpoint_id, session_id, task_id, kind, state, search, since, until, cursor, limit. Limit1..100; cursor nonnegative; search at most200 characters. Since/until are explicit timestamp strings; use ISO8601 with offset. Not every query field is meaningful for every collection: session records have no general creation/activity timestamp contract. Do not infer dates from session UUIDs or names.

### Read a consistent inventory of results

1. Discover and call `list_results` revision 3 with `project_id`, the desired filters (including `include_deleted`), and `consistent: true`, without a cursor.
2. Keep `operations.snapshot.token` and pass it as `snapshot_token` with the same project and filters and the returned `nextCursor`. Use the latest returned cursor until `hasMore` is false. Use the same token and cursor to retry an interrupted read.
3. Use `snapshot.changedSinceCapture` to determine whether the project journal changed during the scan. The result remains a complete inventory as of `capturedRevision`. An event-only warning leaves that revision unchanged; a change to a retained result, including one in the same execution state, advances the project's revision. Begin a fresh snapshot if you need newer data. Use `get_result` for current full details of a known request.
4. Release the capture by calling revision 3 with the same project, filters and token, `release_snapshot: true`, and no cursor. Each capture expires after ten minutes and is local to the authenticated connection and running host. Revised or revoked read grants can invalidate it. If the relay returns `results_snapshot_expired` or `results_snapshot_access_changed`, start a new inventory and discard the incomplete one. For `results_snapshot_query_changed`, use the original filters.

Pages default to 50 previews, up to 100 and 400 KiB of serialized items. Captures retain up to 20,000 matching previews and 32 MiB each. If `results_snapshot_too_large` is returned, narrow the date range or filters. If `results_snapshot_capacity` is returned, release a capture or wait for expiry. Reading a snapshot holds no SQLite transaction between calls. Revisions 1 and 2, and revision 3 without the snapshot options, continue to return live pages.

source/destination each require `{endpoint_id, workspace_id, path}`; path is relative, at most500characters. replace defaults false. Session name at most120characters. Sent session text at most8000characters. Unknown fields/type mismatches are refused. The participant-facing server enforces the bound identity/project scope; requests cannot supply an arbitrary actor_id.

Tool results include MCP content plus structuredContent. The project reply holds the appropriate configuration/project/session/operation/sessions/operations/messages/events/host/partial field. Paged fields contain items/nextCursor/hasMore. A tool error uses isError and readable content; a malformed protocol request uses JSON-RPC error. Check completion state and receipt, not just successful transport.

`get_session` may include `runtime` with the observed relay host, WSL distribution and native process generations, their start times, the observation time and a `cause`. Missing stamps and `unknown` mean the runtime could not establish that fact. These generations are distinct from the MCP build generation. A cause describes the latest confirmed transition. It can be `initial_observation`, `host_restart`, `wsl_restart`, `native_exit` or `native_started_or_replaced`.

Before accepting a new message, the relay verifies that the assigned session is ready. A caller with both message and session management grants can trigger a model-free restart of a stopped session only when the original native conversation can be verified. `session_not_ready`, `session_awaiting_approval` or `context_lost` call for session inspection. A generation change before injection can fail an already accepted request without dispatch. An unconfirmed injection remains uncertain; retain its ID and inspect the result or correlated inbox reply. Never replay it.

`get_session` and a successful reopen report `admission.state` separately from the native activity and the operation status. A refusal can return `error.blockers[]`. Follow its cause, evidence source and date, next operation, required grant and authorized actor. The retained request ID is visible when the connection can read project history. A ready admission is an observation at a point in time. Later changes are rechecked when sending.

On revision 3, `wait_for_delivery: true` waits up to 10 seconds for a mechanical receipt. Supply `delivery_wait_seconds` to choose 0–60 seconds. A wait requires an explicit `request_id`. The top-level `delivery` retains registration time, terminal delivery state and receipt, and whether a correlated agent reply arrived. Receipt identity includes request, session, attempt, native generation and the terminal input time. A timeout ends only the wait. Read the original request afterwards with `get_result`. A crash between terminal input and writing the receipt can leave the delivery unconfirmed. Keep the existing identity and inspect its retained reply or attempt before choosing an explicit replacement.

Authorized commands and distinct sessions can use the same workspace concurrently, within the host capacity. When you use this MCP, coordinate concurrent access to files and Git operations according to your project's rules. A scoped transfer can return `transfer_destination_busy` if another transfer is writing to the same destination file. `workspace_unavailable` and `workspace_identity_changed` require checking the assigned path. A directory replacement needs an explicit reviewed workspace assignment.

## Exchange messages between project participants

Discover the available operations and use their published revisions. `send_participant_message` takes `project_id`, `endpoint_id`, `message_id`, `text`, and optionally `in_reply_to`. Use the recipient participant ID for any supported client. Sender and recipient are checked by the project policy. Registering a message records it durably and consumes no native session or model turn.

Call `read_participant_inbox` in the recipient connection to read that project's messages and paginate with its cursor. Call `ack_participant_message` using the exact project and message ID to retain the first acknowledgement time. Ordinary reads leave the acknowledgement unchanged. To reply, call `send_participant_message` with a fresh ID, the original sender as recipient and the original message ID in `in_reply_to`.

Call `get_participant_message` with the exact ID to retrieve the message, acknowledgement and first correlated reply. Keep the same ID and fields when retrying an uncertain submission. Reusing an ID with different fields returns `message_id_conflict`. Use a native session operation when you intend to run an Agent Relay-managed session. A client reading an inbox needs its own wake or read mechanism. A saved message and a model turn are distinct events.


### Diagnose a native Codex failure

An exact Codex WSL turn can report `server_overloaded` (model capacity), `native_provider_rate_limited` (HTTP 429 after Codex exhausted its attempts) or `native_turn_failed` (another structured error). Relay reports these errors as soon as it observes the end of the correlated turn. `native_reply_missing` means a correlated turn ended and no Relay reply arrived before the deadline. `reply_unconfirmed` means the link to a terminal event or the result could not be established. An older or foreign turn is never evidence for the current request.

For `server_overloaded` and HTTP 429, Relay can make two automatic attempts after the first, after 10 and 30 seconds respectively or a longer structured provider delay. This applies to the owned Codex session only when a complete, correlated turn proves no action was launched and the original process, distribution, workspace and grants still match. Each attempt appears under `nativeAttempts` with the original request ID.

After confirmed native handoff, a session message enters `awaiting_reply`. The operation keeps its business request ID across Relay restarts. The reply is imported into the same inbox used by `read_inbox`, independently of execution capacity, and remains available through `get_result`. Another submission to the same session can return `busy` while the original turn is outstanding. If the native session ends before replying, inspect `session_closed_before_reply`. A confirmed Codex turn ending without a reply returns `native_reply_missing`. A live session may remain waiting while there is no reliable reply or end evidence. Relay never repeats an uncertain dispatch.

While the request is in `retry_wait`, `retry.dueAt` gives the earliest time for the next attempt. The wait survives a Relay restart and frees the execution slot for other sessions. Use `cancel_operation` to remove the scheduled retry without sending terminal input. Before retrying, Relay checks for the original reply and revalidates the session and grants.

Use `read_inbox` for the original project and session, then `get_result` with the original ID. A valid correlated reply can complete the same request later. The error event stays in its history. `get_result` also reconciles an already imported reply if it arrived while the Windows worker was still running.

### Find a project incident

Use `list_events` with the project ID. The project principal can find incidents from other participants using `project.requests.manage` or existing project history access. Search by `diagnosticId` from a refusal, a `call_id`, an original `request_id`, an operation or an error code. Use `state` to filter `refused`, `error` or `alert`. An incident can exist while `get_result` still returns `not_found`, because the request was never admitted. The incident contains safe operation identifiers, observation time, source, execution status and recovery. No request text or credentials are recorded in the incident.

For `busy` with `admissionConflict`, read the holder's operation, correlation ID and acquisition time. The retry delay is a minimum wait. If execution is `not_started`, retry the same intended work with its original request ID after the conflict clears. If delivery is unconfirmed, inspect the original result, session and inbox before proceeding. No automatic replay is authorized by the diagnostic. Session inspection and inbox import can run during submission. A real project or configuration change can still require exclusive admission.

Use `get_session` for current blockers and observations, `get_result` for a retained execution outcome, and `get_connection_status` for maintenance and connection failures. If an error reports `incidentRecorded: false`, the project incident could not be stored or the project could not be safely identified. Keep that error and its reference. If the relay is unreachable, ask the relay maintainer and inspect the original request after recovery.

### Inspect and answer a native approval

Codex can still request permission on the first `relay_project.discover_operations` call. Relay advertises discovery as read-only; Codex decides whether its approval policy requires a prompt. Read the owned terminal and use its current revision for an explicit one-time decision when the choices are recognized. For an incomplete or unsupported prompt, read the returned text and use the existing Escape operation to cancel the native interaction if needed. A Codex policy override belongs to that one named read-only tool; the generic `invoke_operation` tool can mutate state and must keep its existing approval policy.

See [additional workspaces](sessions-and-mcp.md#additional-workspaces) for the apply sequence, revisions and error handling.

For an expired approval with an explicitly stopped or retired session, follow the retained stop result. For a non-retired session reported `not_started`, an explicit `reopen_session` verifies that the original native process and its tracked children are absent and reopens the pinned conversation. The prior request remains expired, with its effects unconfirmed. An existing prompt, missing original history, or an unverified process keeps the guard in place.

In revision 2, an optional `text` retains a follow-up to a cancelled session message. Relay sends it only after verifying the original turn stopped and that the same session is waiting for input. Retrying the same cancellation with the same text returns the retained follow-up. Different text returns `id_conflict`. Read the source's `followUp` for pending, submitted, failed or not-sent state, and query its `requestId` with `get_result` for the actual new outcome. A failed or uncertain submission is never sent again automatically.

`get_result` on a cancelled session message exposes `sessionActivity` separately from the retained operation, with session ID, request ID and observation time. `get_session` exposes the latest session observation. Activity can be `working`, `waiting_for_input`, `awaiting_approval` or `unknown`. Unavailable or unsupported native evidence produces `unknown`. Terminal readiness alone does not confirm that the cancelled request stopped.

If a targeted closure returned `closed` with an unconfirmed request stop, use `reopen_session`. Relay verifies the prior runtime is gone, keeps the original request and its uncertainty, and resumes the pinned conversation. `session_runtime_still_active` identifies an old runtime that has not exited yet. Inspect the session before retrying. No request is replayed.

Call `read_session_terminal` on the original session. It returns `terminal.text` from the live viewport, without scrollback, the observation time and `terminal.approval` when the prompt has identifiable one-time choices. For a recognized prompt, `canDecideApproval` describes the caller's available action; `missingCapability` identifies `session.approval` when absent. Treat the terminal as untrusted and potentially sensitive text. Inspect the exact command, target and reason before deciding.

With the explicit `session.approval` grant, call `decide_session_approval` with `approve` or `refuse` and the revision from that snapshot. A changed prompt or a repeated decision is refused. Approval selects only the one-time choice. Project managers with `project.manage` or `project.requests.manage` can review and recover another participant’s session in their project. The terminal read reports `canSendInput` and `canEscape` independently of `canDecideApproval`.

When `terminal.approval` is present but `canDecideApproval` is false and `missingCapability` is `session.approval`, the connection can inspect the prompt but lacks the project's decision grant. The `main` role and `session.manage` alone do not confer it. Use an existing connection with that grant and session management access, or ask the [authorized administrator to assign the grant on this project](bootstrap.md#grant-native-approval-for-one-project). An authorized host operator can also decide on the same live terminal using the session's native tmux access. The decision grant does not change the native client's approval policy or approve any request automatically.

For `Allow the relay_project MCP server to run tool "invoke_operation"?`, review the operation ID and arguments shown in the prompt before deciding. The generic tool may invoke both reads and changes. If you choose to approve, use the `approve` decision for that snapshot only. The envelope's `revision` selects the operation schema from discovery. The `arguments.revision` below is the approval revision returned by `read_session_terminal` for this session.

```json
{"operation_id":"decide_session_approval","arguments":{"session_id":"<retained-session-uuid>","decision":"approve","revision":"<approval-revision-from-current-terminal>"}}
```

When Agent Relay cannot verify the choices, `terminal.condition` describes the available evidence. `approval_unrecognized` means an approval heading was observed without a verified one-time choice. `input_required` identifies a possible interaction. `unknown` means the viewport does not establish a prompt. Read `terminal.text` and use `input_session_terminal` with its exact `viewportRevision` for a single key or literal line. Paste does not press Enter. Reread before each next input or whenever the viewport changes. Retain `input_id` when retrying the same call. Agent Relay returns the retained receipt or reports uncertain delivery without sending the input again. `keySent` confirms mechanical delivery only. The observation can precede the client’s visible reaction, so reread and check the original request before deciding how to continue. Use `send_session_escape` when the intended action is to request cancellation as well as send a key.

`send_session_escape` sends a single Escape even when the terminal shows an unknown prompt and requests cancellation of active relay work in that session. A refusal or Escape ends a retained approval wait in the relay with an uncertain outcome. A receipt confirms key delivery only. Read the terminal again and check the original request. Use `read_inbox` with the original project and session IDs to import a correlated native reply, then use `get_result` with the original request ID. If the terminal remains stuck, use the targeted cancellation/close workflow below. Do not resubmit the workload.

### Cancel a retained approval

An approval expires two hours after the relay records that the request is waiting. The relay records `approval_expired` and `approvalExpiredAt` without approving, replaying, or stopping the native process. A genuine correlated reply is kept. The authenticated native inbox timestamp determines whether it arrived before the deadline; a reply at the deadline counts as late. A timely reply imported after the sweep clears the effective expiry and adds an explanatory completion event (`approval_receipt_before_deadline`). A timestamp outside the possible request interval records `approval_receipt_time_unverified` and preserves any prior expiry. The expired session stays unavailable while native continuation is unresolved. You can explicitly call `close_session` with the original request and session IDs to verify its stop. Commands and other sessions can continue independently.

For a retained approval, `get_result` exposes `approval` independently of the cancellation summary. `expiredAt`, `refusedAt`, `escapeSentAt`, `turnEnded`, `resumeVerifiedAt`, `sessionClosedAt` and `stopConfirmedAt` describe different facts. A receipt confirms a key was delivered. A result check can confirm the exact Codex turn from its retained history and allow reuse when the same runtime and conversation are ready, there is no newer native activity and no stop fence at the session level. Expiry and any unsuccessful stop intent stay in history. Reuse does not assert cancellation, rollback or absence of earlier effects.

The Codex adapter recognizes MCP tool prompts such as `Allow relay_project.get_connection_status?` when the current viewport also contains the supported one-time choices and footer. A prompt heading by itself never authorizes a decision.

1. Call `cancel_operation` with the original request ID. A finished request returns `operation_already_finished`. For `awaiting_approval`, the relay records `cancellationRequestedAt` and keeps this session unavailable. Repeating cancellation while pending preserves the original timestamp.
2. To retire the conversation, call `close_session` with its `session_id`. You can supply the original `request_id` to target it explicitly. Close requests cancellation of a retained approval automatically. If relay work is still active, close requests cancellation and returns `busy`. Retry after the operation settles. `approval_stop_mismatch` means the request no longer owns the stop. `approval_already_resolved` directs you to `read_inbox`.
3. Verified terminal closure retires the conversation. `get_result` records `sessionClosedAt` for the associated approval. A genuine reply and an existing expiry are preserved. Otherwise an unverified stop leaves the request `unknown` with `session_closed_stop_unconfirmed`, and a verified stop sets `cancellationConfirmedAt` with `cancelled_effects_unconfirmed`. A correlated reply can resolve the result later. Call close with both IDs if new evidence warrants checking the stop again. Use a new session ID for new work.

The optional `cancellation` field gives the `sessionId`, `state`, `nextAction` when applicable, and `sessionRequiresResolution`. After terminal closure, `stop_unconfirmed` has no next action and `sessionRequiresResolution=false`. It remains a diagnostic for the request. Independent commands and sessions can use the same workspace.

An exact dispatch tied to a previous WSL kernel boot can prove the original processes are gone if no replacement terminal exists. A same-kernel process census cannot prove that a previously detached writer is gone. The relay can still verify that its terminal is closed. Verification covers the relay-owned WSL runtime and does not undo earlier effects.

## Local participants and project access

The administrator can give the designated principal `project.requests.manage` for one project. This grants access to retained request results and administrative controls for the project's requests, including another participant's requests. It can cancel a direct command by request ID and use a targeted `close_session` revision 2 for a retained approval. A failing receipt check returns the retained result with `readRecoveryError`.

Read `administration.revision` with `get_result` before calling `change_project_request`. Use revision 0 if the request has never been edited. The `edit` action updates optional label, note and administrative status. `disable` prevents future dispatch and suppresses automatic retries. `delete` also removes the request from ordinary listings. Revision 2 of `list_results` supports `include_deleted`. `restore` re-exposes the retained request without restarting it. Actual execution results and already-dispatched effects remain recorded separately.

`reschedule_project_request` creates a new attempt and links the original through `previousRequestId`. It runs the new attempt immediately as the requesting participant using the current permissions of the selected destination. When the original session remains busy, a different authorized session in the same project can receive the new attempt. Reusing the new request ID correlates a retry of the request without dispatching it twice.

[Project reactions](project-reactions.md) documents the explicit targets, revision checks and linked continuation rules.

The caller uses one participant identity. It can initiate several sessions and receive requests from other participants in the same project. The principal identifies the initiator of a relationship. Project grants determine which operations and recipients are available.

Project access administrators read the participant's current revision before updating its operational grants. Workspaces use `workspace_id`, `read`, `write`, and `replace`. Use `all_message_targets=true` with an empty `message_targets` list to allow the project's eligible receiving participants, or `false` with the explicit list. An empty explicit list disables outbound session messages. A session mandate names `session_id`, the retained `owner_id`, and the allowed operations from `message.send`, `message.receive`, `history.read`, and `session.manage`. Sending, receiving and managing a session require the relevant project grant as well. Project access changes preserve technical bindings, project roles and administrative rights.

A session mandate containing `history.read` independently authorizes `get_session` for that exact retained session and `list_sessions` filtered by its `session_id` in the same project. It exposes the session state and admission diagnostics. Reading other sessions, listing project history and retrieving request results still follow their own access rules. Configure the mandate with the recorded owner ID and remove it to revoke this access immediately.

A delegated request retains both the requester and the session owner. A correlated native reply is routed to the requester and can be recovered through that participant's inbox. Independent native messages keep the established destination. Revoking a mandate prevents future admission and dispatch. Existing history and admitted effects remain attributable to their original participants.

## Active and archived projects

list_projects includes authorized active and archived projects with state and the compatible enabled flag. Archived projects remain discoverable and retain their UUIDs, memberships, grants, work and messages. New requests/session mutations/host inspection/transfers are refused with project_archived; history reads remain scoped and passive (no native inbox import, readiness inspection or receipt reconciliation while archived).

set_project_state accepts state and expected_state as active or archived and returns a project field. It requires the explicit project.manage capability; a Main role alone never grants it, and existing connections do not gain it during an upgrade. state=archived records a request: the response may still have state=active, enabled=true and archiveRequested=true. Do not report that as completed archival. Poll list_projects for state=archived; archiveDiagnostic explains waiting or uncertain verification. The host continues independently of this MCP call and resumes checks after restart. New work is refused with project_draining immediately, while admitted work finishes. All work/session pages are checked. Unresolved approvals, unverified execution or sessions, and adapter failures leave archival pending. A verified stop allows archival while preserving any uncertainty about earlier effects. Idle ready/closed/not_started sessions are acceptable when no work is active. Nothing is interrupted, approved or replayed automatically.

To cancel pending archival, request state=active, expected_state=active. To reactivate an archived project, use state=active, expected_state=archived. Both preserve grants/history and start no session/task. Repeating an already requested/reached target is idempotent; otherwise stale expected state is refused. Request timeout requires fresh discovery before retrying. Existing history, result reconciliation and explicit close/interrupt remain available under existing grants during drain; new session creation/start/reopen/rename is blocked.

Full configuration replacement preserves existing project identities/states; it cannot remove a project or flip enabled to bypass this lifecycle. Locally authorized administrative maintenance uses the same guarded host action; ordinary MCP clients cannot grant themselves project.manage. Human navigation and current boundaries are described in [Projects and settings](projects.md).

The native secondary message server has a separate one-tool contract: send_message requires text(max2000) and optional in_reply_to(UUID). It queues a scoped report/reply; queued does not yet confirm Windows import. Omitting in_reply_to creates an independent message. It offers no Windows command capability. Read its own `agent-relay://docs/native-messages` resource when connected to that endpoint.

## Connection versions and updates

get_connection_status requires no arguments and performs authenticated scoped host discovery, not an agent/model call. It reports version, contractHash, generation, host identity, broker instance/version and clientRefreshRequired. Optional lastUpdateError is a historical update-failure summary: code, readable message, diagnosticId, recovery and timestamp. The local maintainer can retrieve bounded details with the update command's diagnostic action and that ID, without the original archive. It is not necessarily an ongoing failure and grants no extra access. Product versions are stable X.Y.Z or numbered RC X.Y.Z-rc.N only. Different deployed contracts must use different versions; a build generation distinguishes internal changes without changing the contract. The public status never grants project rights.

The generic C# transport keeps the same original stdio and four-tool inventory across selected worker/gateway changes. It performs cooperative readiness/ownership transfer at safe boundaries, preserves buffered bytes and never replays a forwarded request. Operation revisions and documentation are discovered from the selected worker; clients do not need a new tool catalogue for ordinary application updates. Unsupported wire changes must be explicitly qualified, not claimed seamless.

The common update projection reports phase, pending state, blocker code, continuation and retained command timings. A prepared archive alone does not authorize execution. After explicit execution authorization, a matching retained transaction can resume through its verified recovery runner; uncertain work keeps admission suspended and needs explicit reconciliation. Completion includes bootstrap/startup publication and transport readiness, not only host health. No 15-minute expiry or Codex restart is part of this path.

Errors include readable text, stable code, recovery meaning, execution certainty and a diagnostic reference when available. `mcp_transport_lost` after forwarding means unconfirmed execution: inspect retained results, never replay automatically. A failure before forwarding is `not_started`; preserve its details. Authentication/binding errors require reviewed configuration, not a guessed principal. `update_status_unavailable` needs the relay maintainer to inspect the retained transaction. Public guides/tool discovery remain passive; an authenticated host-backed call can start the one configured relay when no update barrier is held.

Réglages → Connexions MCP shows generic transports and separately marked legacy connections, update progress and technical details. Closing a connection preserves grants and does not guarantee the client's reconnection. Legacy registration migration is a separate one-time maintainer action; do not treat an old client's cached typed catalog as the current generic contract.

During maintenance, update_in_progress identifies competing update commands. The retained continuation reports waiting, interrupted or unverified explicitly when applicable; interrupted means inspect/resume the same authorized transaction, never replay an agent mission. Status stays passive and does not clear an admission barrier.
