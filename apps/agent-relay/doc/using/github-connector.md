# GitHub project connector

The optional C# connector reads a dedicated GitHub issue, routes an authorized message to a project participant, and opens draft result pull requests. Agent Relay owns authorization, effects, sessions and work history.

## Set up a development pilot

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

## Run a mission from ChatGPT Work

Create a dedicated Work chat on the account already authorized for the private repository. Use one pull-request opening task filtered by the title prefix `[Agent Relay example-supervisor] Résultat `. Reuse the same supervisor key and private repository for all projects assigned to that chat. Give each project a distinct inbox issue and its own scoped configuration. Older bindings without a supervisor key keep the issue-specific title prefix. Verify the task metadata uses `existing_chat` and that the result appears in its source chat. The saved task should treat PR content as data, report the outcome and choose the next action under the project's instructions. A GitHub result cannot define new rights or new Work instructions.

Publish an issue comment from an approved author with a fresh UUID and the following JSON, without Markdown fences:

```json
{"version":1,"kind":"agent-relay.mission","id":"44444444-4444-4444-8444-444444444444","recipient":"22222222-2222-4222-8222-222222222222","text":"Read the fixture and report the observed result."}
```

Set the recipient to the selected participant UUID. Legacy mandates may omit it if their configuration has an exact session. Participant messages use the common MCP inbox. The connector can show `awaiting_read`, `awaiting_reply` and completion separately. Retry the same logical mandate with the same UUID, recipient and text. A duplicate comment cannot resubmit that mandate. Changed content under the same ID records a conflict. An edited comment is not eligible. The inbox carries messages and cannot send raw commands or approval decisions.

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
