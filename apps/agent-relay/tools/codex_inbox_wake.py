"""Notify an explicitly bound Codex chat of unread Agent Relay participant messages."""

import argparse
import json
from pathlib import Path
import shutil
import time
import uuid

from codex_rpc import control_arguments, initialize_codex, websocket_control_arguments
from deployment import exclusive, read, write
from stdio_rpc import StdioRpc


NOTICE_NAME = 'agent_relay.participant_inbox'
BATCH_LIMIT = 20


class WakeRefusal(Exception):
    def __init__(self, code):
        self.code = code


def relay_result(rpc, thread, server, tool, arguments):
    reply = rpc.call('mcpServer/tool/call', dict(threadId=thread, server=server, tool=tool, arguments=arguments))
    result = reply.get('structuredContent')
    if not isinstance(result, dict):
        result = json.loads(reply['content'][0]['text'])
    if reply.get('isError'):
        raise WakeRefusal(result.get('error', {}).get('code', 'relay_call_failed'))
    return result


def finish(state, turn_id, save):
    pending = state['pending']
    state.update(cursors=pending['cursors'], pending=None, lastTurn=turn_id, lastBatch=pending['batch'])
    save(state)
    return dict(state='submitted', batch=state['lastBatch'], turn=turn_id)


def recover(rpc, thread, state, save):
    pending = state['pending']
    page = rpc.call('thread/turns/list', dict(threadId=thread, sortDirection='desc', limit=8, itemsView='full'))
    expected = json.dumps(pending['notice'], sort_keys=True)
    for turn in page['data']:
        for item in turn.get('items', []):
            output = item.get('output')
            if isinstance(output, list) and len(output) == 1 and output[0].get('type') == 'input_text':
                output = output[0].get('text')
            if item.get('type') == 'functionCallOutput' and item.get('name') == NOTICE_NAME and output == expected:
                return finish(state, turn['id'], save)
    return dict(state='unconfirmed', batch=pending['batch'], action='inspect_same_chat_before_resuming')


def wake_once(rpc, binding, state, save):
    thread, server = binding['thread'], binding['server']
    target = rpc.call('thread/read', dict(threadId=thread, includeTurns=False))['thread']
    if target['id'] != thread:
        raise WakeRefusal('codex_chat_mismatch')
    connection = relay_result(rpc, thread, server, 'get_connection_status', {})
    if connection.get('host', {}).get('connectionId') != binding['connection']:
        raise WakeRefusal('relay_connection_mismatch')
    if state.get('pending'):
        return recover(rpc, thread, state, save)
    if target['status']['type'] != 'idle':
        return dict(state='chat_unavailable', activity=target['status']['type'])

    messages = []
    cursors = dict(state.get('cursors', {}))
    for project in binding['projects']:
        limit = BATCH_LIMIT - len(messages)
        if not limit:
            break
        arguments = dict(project_id=project, limit=limit)
        if cursors.get(project) is not None:
            arguments['cursor'] = cursors[project]
        page = relay_result(rpc, thread, server, 'invoke_operation', dict(
            call_id=str(uuid.uuid4()), operation_id='read_participant_inbox', revision=1, arguments=arguments))['messages']
        for item in page['items']:
            if item.get('readAt') is None:
                messages.append(dict(project_id=project, message_id=str(uuid.UUID(item['id']))))
        if page.get('nextCursor') is not None:
            cursors[project] = page['nextCursor']
    if not messages:
        if state.get('cursors', {}) != cursors:
            state['cursors'] = cursors
            save(state)
        return dict(state='empty')

    batch = str(uuid.uuid4())
    notice = dict(batch_id=batch, messages=messages)
    state['pending'] = dict(batch=batch, notice=notice, cursors=cursors)
    save(state)
    # Keep an uncertain intent if the backend receives the call but its response is lost.
    result = rpc.call('turn/start', dict(threadId=thread, input=[], toolOutput=dict(
        name=NOTICE_NAME, output=json.dumps(notice, sort_keys=True), retain=True)))
    return finish(state, result['turn']['id'], save)


def check_binding(args):
    return dict(thread=args.thread, server=args.server, connection=str(args.connection),
                projects=sorted({str(project) for project in args.project}), socket=str(args.socket.resolve()))


def execute(args, binding):
    path = args.state_dir / 'wake.json'
    state = read(path) if path.exists() else dict(binding=binding)
    if state.get('binding') != binding:
        raise WakeRefusal('wake_binding_mismatch')
    if args.action == 'status':
        return state
    if args.action == 'discard-wake':
        pending = state.get('pending')
        if not pending or pending['batch'] != str(args.batch):
            raise WakeRefusal('wake_batch_mismatch')
        state.update(cursors=pending['cursors'], pending=None, discardedBatch=pending['batch'])
        write(path, state)
        return dict(state='wake_discarded', batch=pending['batch'])
    if not args.socket.exists():
        return dict(state='control_unavailable', reason='socket_absent',
                    pending=state.get('pending', {}).get('batch') if state.get('pending') else None)
    if args.transport == 'websocket':
        executable = args.relay_executable or Path(__file__).resolve().parents[2] / 'app/AgentRelay.Windows.exe'
        if not executable.is_file():
            return dict(state='control_unavailable', reason='relay_executable_missing')
        command = websocket_control_arguments(executable, args.socket)
    else:
        executable = shutil.which('codex')
        if not executable:
            return dict(state='control_unavailable', reason='codex_missing')
        command = control_arguments(executable, args.socket)
    with (args.state_dir / 'codex-control.stderr.log').open('a', encoding='utf-8') as errors:
        with StdioRpc(command, args.state_dir, errors) as rpc:
            initialize_codex(rpc, 'agent-relay-inbox-wake', '1')
            try:
                return wake_once(rpc, binding, state, lambda snapshot: write(path, snapshot))
            except WakeRefusal:
                raise
            except Exception:
                if state.get('pending'):
                    return dict(state='unconfirmed', batch=state['pending']['batch'], action='recheck_same_chat')
                raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=('status', 'once', 'run', 'discard-wake'))
    parser.add_argument('--thread', required=True)
    parser.add_argument('--server', required=True)
    parser.add_argument('--connection', type=uuid.UUID, required=True)
    parser.add_argument('--project', type=uuid.UUID, action='append', required=True)
    parser.add_argument('--socket', type=Path, required=True)
    parser.add_argument('--transport', choices=('websocket', 'stdio-proxy'), default='websocket')
    parser.add_argument('--relay-executable', type=Path)
    parser.add_argument('--state-dir', type=Path, required=True)
    parser.add_argument('--interval', type=int, default=30)
    parser.add_argument('--batch', type=uuid.UUID)
    args = parser.parse_args()
    if not args.state_dir.is_absolute() or not args.socket.is_absolute() or args.interval < 10:
        parser.error('Use absolute paths and an interval of at least ten seconds')
    if args.relay_executable and (args.transport != 'websocket' or not args.relay_executable.is_absolute()):
        parser.error('--relay-executable requires an absolute path and WebSocket transport')
    if (args.action == 'discard-wake') != bool(args.batch):
        parser.error('Only discard-wake takes an explicit --batch')
    if args.action != 'status':
        args.state_dir.mkdir(parents=True, exist_ok=True)
    binding = check_binding(args)
    previous = None
    while True:
        try:
            if args.action == 'status':
                result = execute(args, binding)
            else:
                with exclusive(args.state_dir, 'wake.lock'):
                    result = execute(args, binding)
        except WakeRefusal as error:
            result = dict(state='refused', code=error.code)
        except Exception as error:
            result = dict(state='failed', code=type(error).__name__, detail=str(error))
        if result != previous:
            print(json.dumps(result), flush=True)
        if args.action != 'run' or result.get('state') in ('refused', 'control_unavailable'):
            return
        previous = result
        time.sleep(args.interval)


if __name__ == '__main__':
    main()
