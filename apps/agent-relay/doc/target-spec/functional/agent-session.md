# Agent Session — Functional Target

**Utility:** states the endpoint, delegation and human-control behavior the relay must provide.  
**Usage:** read before framing or reviewing agent interaction.

Agent Relay connects authorized agent endpoints without assigning their roles from their product or operating system.

**Technical counterpart:** [Agent session technical target](../technical/agent-session.md).

## Endpoint roles

The two ends of an exchange are neutral. Main / Principal, Secondary / Secondaire, reviewer and observer roles are assigned within a relay project. Codex and Claude Code are compatibility objectives for either end; a role
is not bound to Windows or WSL (evidence `2026-10-16-relay-core-and-endpoints-are-neutral`).

Project membership and workspace authorization are owned by the [configuration target](configuration.md#project-membership).

## MVP client profiles

The local operating profile supports a Windows Codex principal communicating with either a Codex or a Claude Code agent in WSL. Both WSL client profiles are required. Product-wide role neutrality is preserved (evidence `2026-10-28-mvp-supports-local-work-and-both-agent-clients`).

## Additional workspaces

The designated project manager can set additional project workspaces at creation and change them on any retained session in that project. Session owners and holders of an explicit session management mandate can manage their session. This keeps the primary workspace, session ID and native conversation unchanged. A role label alone carries no grant. See evidence `2026-11-30-session-additional-workspaces`.

Acceptance requires the desired and last confirmed assignments to be independently visible, a stale revision or reused change identity to have an explicit outcome, and an interrupted change to retain its intent without replaying a prompt or starting a second conversation. Applying a change on an existing native session requires the adapter to confirm its effective configuration. An explicitly closed session stays closed until reopened. Removing an assignment withdraws the access granted by it. An independently available access route, including a readable directory or a containing workspace, can remain. Path exclusion is a separate capability.

An open session applies pending folder changes automatically at verified idle. Its project operations must be settled, its native client must be waiting for input, and the original process must release the terminal before Agent Relay can restart the pinned conversation. A retained request or an unavailable proof defers the change and leaves manual recovery accessible. The session gate and the native idle-restart proof are reusable for other explicitly requested maintenance. See evidence `2026-11-30-reusable-idle-restart`.

## Agent message replies

A message addressed to an authorized WSL agent reaches that agent, and the message it produces in reply returns through the relay to the Windows pilot. Direct command output is not substituted for
an agent-produced reply (evidence `2026-10-28-mvp-separates-wsl-commands-and-agent-replies`).

Command execution independent of an agent is a separate capability owned by the [system I/O target](system-io.md#direct-command-execution).

## Agent-initiated messages

A WSL agent can originate a message addressed to the Windows agent without attaching it as a reply to a Windows request. The relay records its origin and destination and makes it retrievable by
the destination. Message content does not automatically execute a command (evidence `2026-10-28-wsl-can-initiate-messages-but-not-relay-commands`).

The [configuration target](configuration.md#mvp-directional-capabilities) owns the directional command restriction. Message transport does not imply automatic activation of an inactive client chat.

## Durable exchanges

An authorized pilot can delegate a task to an authorized worker. Tasks, messages, states, results and errors remain available across WSL interruption and application restart. Persistence guarantees
are owned by the [system I/O target](system-io.md#durable-storage) (evidence `2026-10-16-relay-runtime-is-manual-and-durable`).

## Project principal control of requests

The designated principal agent can recover any request in its own project, including requests submitted by another participant. It can inspect the result and failure details, correct request information and administrative status, reschedule it, cancel it, disable it or delete it. A Relay failure must leave the applicable control available. Administrative changes are distinguishable from observed native outcomes. A reschedule is an explicit new attempt with its own identity and a link to the prior request (evidence `2026-11-26-project-principal-request-recovery`).

## Cancellation follow-up and observed activity

Session admission reports the retained blockers independently of native activity and request status. The caller can identify the evidence, its source and the next authorized action. Recovery preserves the original session and history when the adapter can verify its identity. An explicit replacement remains possible when original context cannot be verified.

Registration, mechanical terminal delivery and the correlated agent reply are separate observations. A delivery receipt belongs to a request, session, attempt and native generation. An optional bounded wait can end while the original request remains observable. An uncertain transfer of terminal input cannot authorize a replay. See evidence `2026-12-04-session-recovery-and-delivery`.

Cancellation of a session message can retain an optional instruction. Relay delivers it once, in the same session, after verifying the original request stopped and the session is available. The follow-up remains traceable through its own result. Repeating the cancellation must not resend it. Relay exposes the request state separately from time-stamped observed session activity, associating the two when queried for a specific request. Unverified activity remains unknown (evidence `2026-11-27-cancellation-follow-up-and-activity`).

## Human control

The operator can take over the WSL worker manually. Human tmux access is preserved. tmux is an acceptable first communication adapter; it is not a requirement for all endpoint technologies
(evidence `2026-10-16-human-tmux-access-is-preserved`).

The project manager can inspect an owned project session’s current terminal and identify the observed prompt or the limits of recognition. For verified Codex and Claude choices, the approval operation selects a one-time decision. Other interactions remain controllable through one reviewed terminal input at a time or the explicit Escape cancellation path. Each reviewed input targets the observed runtime and viewport, has a persistent identity, and exposes mechanical delivery separately from the terminal’s subsequent state. A changed viewport requires a fresh observation. An uncertain transfer leaves the original request consultable and cannot cause an automatic replay. Review and cancellation follow project or session management grants. Input that can authorize a native action requires the explicit approval grant (evidence `2026-12-05-terminal-recovery`).

## Execution capacity

An authorized principal can name a session, continue it, open another and choose independent parallel work. Configured admission limits and workspace permissions remain authoritative; one conversation cannot silently accept overlapping tasks (evidence `2026-10-29-go-authorizes-v1-correction-plan`).

## External effects

Delegation alone grants no permission to send mail, deploy, push, delete or publish. An action with such effects requires explicit authorization corresponding to that action
(evidence `2026-10-16-external-effects-require-specific-authorization`).


## Retained monitoring and session discussion

The project principal can inspect retained failures, native alerts and current session blockers for the project through MCP. A project-scoped refusal before admission has its own searchable incident reference even when no work record exists. The incident identifies the observation, source, operation, correlation, execution certainty and next action without retaining secrets. When an admission lease causes refusal, the holder and minimum retry delay are visible. Session inspection and inbox import do not exclude submission. Genuine project changes retain their admission boundary, and uncertain work cannot be replayed automatically (evidence `2026-12-05-project-incident-visibility`).

A human can navigate from a relayed project to its tasks, activity, messages and sessions, then follow a session’s retained requests, results, replies, independent reports and errors in chronological order. The relay must not invent a complete native transcript or a correlation between unrelated projects/sessions. Unknown context and partial history remain explicit.

History state filters are distinct from period/participant/text filters. Default all-history navigation and clear visible/matching/loaded counts make retained work discoverable. Empty filtered views explain the active restrictions and offer reset. Clickable controls provide perceptible hover and keyboard focus feedback.

### Availability and feedback for actions

Agent Relay enables actions only when their prerequisites are met. When an action is in progress, every equivalent control for the same target indicates progress and prevents repeated activation, including by keyboard. Independent actions remain available. Background refresh and navigation preserve the pending state. The final response identifies the affected action and any failure or uncertainty so the user can recover. This applies to the main interface and its native windows, including the technical console (evidence `2026-11-27-ui-action-availability-and-progress`).

Marking an alert as examined changes monitoring attention only: its actual outcome remains retrievable in project activity. The action explains where to find it and offers a direct history path. A later operation revision becomes attention-worthy again. Review never grants native approval or implies resolution, rollback or replay.
