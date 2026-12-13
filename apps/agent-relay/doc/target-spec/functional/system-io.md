# System I/O — Functional Target

**Utility:** states the Windows application lifecycle and durable-data requirements.  
**Usage:** read before defining application shutdown or interruption acceptance criteria.

The relay retains its application data independently of the WSL worker's availability.

**Technical counterpart:** [System I/O technical target](../technical/system-io.md).

## Direct command execution

The relay executes authorized commands in WSL without involving a WSL AI agent. A direct directory listing is a simple qualification case. Its command result is distinct from an
[agent-produced message](agent-session.md#agent-message-replies) (evidence `2026-10-28-mvp-separates-wsl-commands-and-agent-replies`).

The scope of allowed local work belongs to the [configuration target](configuration.md#authorized-local-work). Direct execution does not bypass those permissions or authorize an external effect.

## Windows application lifecycle

Agent Relay is a Windows application with a notification-area icon. It is opened manually by default. Its settings let the operator choose launch at Windows sign-in. The application closes cleanly
at Windows sign-out (evidence `2026-10-16-relay-runtime-is-manual-and-durable`).

## Durable storage

Tasks, messages, states, results and errors survive WSL shutdown and relay application restart. These data remain independent of a live terminal session
(evidence `2026-10-16-relay-runtime-is-manual-and-durable`).

### Consistent project result inventories

Through MCP, an authorized agent can page a captured inventory of a project's result previews while work continues. Each page requires current authorization. Updates to a result, including changes within the same execution state, can make the captured inventory older than the current journal. An alert that changes no result leaves the result revision unchanged. An expired or invalidated read has an explicit restart path (evidence `2026-12-13-consistent-result-pagination`). See [consistent result pagination](../../using/mcp-tools.md#read-a-consistent-inventory-of-results).

## Failure isolation and recovery

Relay handles and retains errors with an identifiable cause and a recovery path. A failure affects the operation that depends on the failed condition, while unrelated sessions and operations remain available. A verified terminal closure must allow the original conversation to reopen when its prior runtime no longer owns it. The previous request keeps its outcome and any uncertainty about effects, and reopening never replays it (evidence `2026-11-26-relay-failure-isolation-and-recovery`).

## Worker availability

The product accommodates a stopped worker and a stopped or unstable WSL environment. Worker restart is available on demand or according to an explicit policy. A restart does not implicitly grant
permission for an external effect (evidence `2026-10-16-relay-runtime-is-manual-and-durable`).
