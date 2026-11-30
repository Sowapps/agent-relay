"""Verify and stop an idle owned terminal while keeping its conversation.

See native_clients.start for the complementary pinned restart.
"""
import json

from native_clients import demand_pinned_conversation, generation_identity, owned_session_root, process_stamp, status, tmux
from native_errors import NativeFailure
from native_processes import inspect_pane, owned_processes, tracked
from relay_files import commit, context


def refuse(message):
    return NativeFailure('session_idle_unverified', message, False)


def receipt(root, client):
    return root / client / 'data/idle-restart.json'


def confirm_launch(root, client, conversation, generation):
    path = receipt(root, client)
    if path.is_file() and not path.is_symlink():
        proof = json.loads(path.read_text(encoding='utf-8'))
        if proof['conversation'] == conversation and generation != proof['generation']:
            path.unlink(missing_ok=True)


def note_launch(root, client):
    path = receipt(root, client)
    if path.is_file() and not path.is_symlink():
        current = inspect_pane(root, client, refuse)
        if current is None:
            return
        proof = json.loads(path.read_text(encoding='utf-8'))
        proof['replacement'] = {'leader': current[0], 'processes': tracked(owned_processes(), current[0])}
        commit(path, proof)


def verify_stopped(root, client):
    path = receipt(root, client)
    if path.is_symlink():
        raise refuse('The idle restart receipt is not an owned record.')
    if not path.exists():
        return None
    proof = json.loads(path.read_text(encoding='utf-8'))
    distribution = process_stamp(1)
    previous = generation_identity(proof['distribution'])
    current = generation_identity(distribution['generation']) if distribution else None
    if not current or not previous or (current[0] == previous[0] and current != previous):
        raise refuse('The old WSL process namespace could not be verified.')
    if inspect_pane(root, client, refuse) is not None:
        return None
    if previous[0] == current[0]:
        processes = owned_processes()
        if any(tracked(processes, item['leader'], item['processes']) for item in (proof, proof.get('replacement')) if item):
            return None
    return proof['conversation']


def stop_at_idle(root, client, expected_generation, expected_conversation):
    root, session = owned_session_root(root)
    binding = context(root, client)
    if client != 'codex' or binding.get('sessionId') != session:
        raise refuse('Idle restart requires a dedicated Codex session.')
    current = inspect_pane(root, client, refuse)
    if current is None:
        if not receipt(root, client).exists():
            raise refuse('The terminal stopped without a verified restart receipt. Inspect it and reopen the same session if appropriate.')
        conversation = verify_stopped(root, client)
        if conversation is None:
            raise NativeFailure('session_runtime_still_active', 'The previous idle runtime still has processes. Agent Relay will check again.', False)
        return {'conversation': conversation}

    def idle():
        observed = status(root, client, inspect_auth=False)
        return (observed['activity'] == 'waiting_for_input' and not observed['awaitingApproval']
                and observed['mcpInitialized'] and observed['nativeConversationId'] == expected_conversation
                and (observed['nativeRuntime'] or {}).get('generation') == expected_generation)

    leader, generation, terminal = current
    if generation != expected_generation or not expected_conversation or not idle():
        return {'conversation': None}
    demand_pinned_conversation(root / client, client, binding)
    processes = owned_processes()
    distribution = process_stamp(1)
    if distribution is None or leader not in processes or processes[leader][1] != leader:
        raise refuse('The terminal process lineage could not be verified.')
    path = receipt(root, client)
    if path.is_symlink():
        raise refuse('The idle restart receipt is not an owned record.')
    commit(path, {'leader': leader, 'generation': generation, 'distribution': distribution['generation'], 'processes': tracked(processes, leader),
                  'conversation': expected_conversation})
    if inspect_pane(root, client, refuse) != current or not idle():
        path.unlink(missing_ok=True)
        return {'conversation': None}
    tmux(root, 'if-shell', '-F', '-t', terminal, '#{==:#{pane_pid},' + str(leader) + '}', 'kill-session -t ' + terminal)
    return {'conversation': verify_stopped(root, client)}
