# Configuration — Functional Target

**Utility:** states how relay projects associate workspaces, endpoints and permissions.  
**Usage:** read before changing project membership or configuration authority.

Configuration identifies which participants may exchange work and which workspaces they may use.

**Technical counterpart:** [Configuration technical target](../technical/configuration.md).

## Project membership

A relay project associates workspaces, endpoints and access rules. Its model accommodates multiple workspaces and agents; the restricted execution capacity is owned by the
[agent-session target](agent-session.md#execution-capacity) (evidence `2026-10-28-central-configuration-and-extensible-model-are-accepted`).

## Workspace boundaries

A workspace is an authorized working directory, separate from Agent Relay application files and application data. A Windows workspace and a Linux workspace are distinct resources. Their association
grants no file synchronization or implied identity of their contents (evidence `2026-10-28-project-vocabulary-keeps-french-and-english`).

## Configuration authority

The MVP configuration is centralized in Agent Relay. Workspaces contain working files, not the authority that grants relay permissions. A possible workspace declaration can propose settings, but
cannot grant rights or trigger a worker by itself (evidence `2026-10-28-central-configuration-and-extensible-model-are-accepted`).

### Project autonomy

The responsible project agent can perform and verify the full Agent Relay workflow for its own project through MCP, including onboarding, participants, workspaces, project permissions, connectors, and recovery. Routine project work requires no intervention by the Agent Relay maintainer (evidence `2026-12-11-agent-relay-maintainer-project-autonomy`).

Maintain the [first-use guide](../../using/agent-quickstart.md#first-use-as-a-project-agent), served as `agent-relay://docs/quickstart`. Keep the steps in the order a new project agent must perform them. Name who acts on each prerequisite, how to verify each step and what to do when blocked. Update the guide alongside changes to the MCP project workflow. Agent Relay's project workflow requires neither its application window nor a local administrative command.

Use a registered, eligible Codex or Claude profile directly from MCP. When the host has registered a non-root profile without specifying a workspace root, Agent Relay allocates a private managed workspace inside the profile account's home directory. Choosing another host location still follows the existing authorized decision path. Do not require a separate WSL approval to use the managed allocation or to open a session in an assigned workspace (evidence `2026-12-12-project-agent-works-and-starts-sessions`).

A project agent can resolve its earlier WSL environment request through the managed path using the original request ID and current revision. Agent Relay retains the request history, confirms availability separately from workspace allocation, and lets the project agent complete setup and start the session through MCP. No intermediate reviewer participates in the managed path (evidence `2026-12-13-wsl-managed-access-is-direct`).

When a prerequisite requires a privileged decision, the responsible project agent submits the request through MCP, sees who is authorized to decide, tracks the outcome, and resumes and verifies the operation through MCP. Agent Relay correlates the authorized decision with the original project request. The project agent does not need a separate channel to submit or follow up on the request. An external provider may require its authorized account holder to consent on that provider's own surface. Agent Relay reflects that decision in MCP without exposing credentials (evidence `2026-12-11-project-authorization-requests-use-mcp`).

Acceptance starts with an isolated project, registered WSL profiles without a custom workspace root, and no GitHub access. Through MCP, its responsible agent can allocate WSL workspaces and verify a Codex and Claude session directly. It can separately request a custom WSL location or GitHub access, follow approval or refusal, and verify activation of the authorized connector. Approval is limited to the requested resources. A repeated request does not create a second approval or duplicate resources.

## Settings and project state

General settings are independent of the last selected project. Their project directory lists active and archived projects with their status, opening and lifecycle actions, without project configuration forms. Configuration context belongs to a dedicated settings view inside each explicitly selected project (evidence `2026-11-01-project-settings-separation`).

Projects have only Active/Actif and Archived/Archivé states. Archival hides a project from normal navigation and blocks new relay operations while preserving identity, configuration, permissions and history. Archived projects remain openable from the general directory. An archival request immediately suspends new actions and persists across restarts. Existing work is allowed to finish before automatic finalization. Uncertain work or incomplete verification retains the request with a diagnostic; cancellation restores admission without replay. General project lists provide titled icon access directly to the project and its dedicated settings (evidence `2026-11-01-deferred-project-archive`). Reactivation changes eligibility/visibility without resuming old work (evidence `2026-11-01-guarded-project-archive`).

## Authorized local work

Project permissions can authorize file changes and local command execution in the assigned workspace. The MVP is not restricted to read-only analysis. Agent tool permissions and direct relay
commands respect the project's declared scope (evidence `2026-10-28-mvp-supports-local-work-and-both-agent-clients`).

This local-work capability does not replace the [specific authorization required for external effects](agent-session.md#external-effects).

## MVP directional capabilities

In the MVP project profile, the Windows endpoint can send messages and request authorized commands on WSL. The WSL endpoint can send messages to Windows but cannot request command execution through
the relay. This restriction does not remove the WSL agent's separately authorized local tools (evidence `2026-10-28-wsl-can-initiate-messages-but-not-relay-commands`).

Capabilities belong to configured endpoints. They do not hard-code operating-system identities into the neutral business core.
