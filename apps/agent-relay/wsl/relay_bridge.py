"""JSON process bridge for the configured dedicated WSL relay root."""
import json
from pathlib import Path
import subprocess
import sys
import uuid
from relay_files import commit, messages, root_path, context, message_page, workspace, find_reply
import native_clients
import approval_stop
import idle_restart
from native_dispatch import NativeDispatch
import terminal_control
from transfer_files import transfer
from native_errors import envelope


def main():
    action, value, profile = sys.argv[1:4]
    root = root_path(value)
    if profile not in ['command', 'codex', 'claude']:
        raise ValueError('Unknown dedicated profile')
    request = json.load(sys.stdin)
    if action in ['transfer_inspect', 'transfer_commit', 'transfer_partial']:
        return transfer(root, profile, action, request)
    if action == 'status':
        return {'available': True} if profile == 'command' else native_clients.status(root, profile)
    if action == 'start' and profile != 'command':
        return native_clients.start(root, profile, request.get('allowLocalWork', False), request.get('resume', False),
                                    request.get('requirePinnedConversation', False), request.get('participantMcp'),
                                    request.get('additionalWorkspaces'))
    if action in ['stop', 'interrupt'] and profile != 'command':
        return native_clients.control(root, profile, action == 'stop')
    if action == 'stop_at_idle':
        return idle_restart.stop_at_idle(root, profile, request.get('generation'), request.get('conversation'))
    if profile != 'command' and action == 'read_terminal':
        return terminal_control.read(root, profile, request['sessionId'])
    if profile != 'command' and action == 'inspect_turn':
        return native_clients.inspect_turn(root, profile, request['requestId'], request.get('releaseOnly', False))
    if profile != 'command' and action == 'signal_terminal':
        return terminal_control.signal(root, profile, request['sessionId'], request['action'], request.get('approvalRevision'))
    if profile != 'command' and action == 'terminal_input':
        return terminal_control.input_at_viewport(root, profile, request['sessionId'], request['inputId'],
                                                  request['viewportRevision'], request.get('key'), request.get('text'))
    if action in ['prepare_approval_stop', 'confirm_approval_stop'] and profile != 'command':
        return approval_stop.recover(root, profile, request, action == 'confirm_approval_stop')
    if action == 'verify_closed_approval' and profile != 'command':
        return approval_stop.recover(root, profile, request, False, verify_closed=True)
    if action == 'verify_dormant_approval' and profile != 'command':
        return approval_stop.verify_dormant(root, profile, request)
    if action == 'inbox':
        if profile=='command':return {'messages':[]}
        return message_page(root,profile,request.get('after',0),request.get('limit',50)) if context(root,profile) else {'messages':messages(root,profile)}
    if action == 'recover':
        identifier = str(uuid.UUID(request['id']))
        if profile == 'command':
            result = root / 'command/data' / (identifier + '.json')
            return {'receipt': json.loads(result.read_text()) if result.exists() else None, 'recoveryNonce': request['nonce']}
        reply = find_reply(root, profile, identifier)
        return {'messages': [reply] if reply else [], 'reply': reply}
    if action == 'message' and profile != 'command':
        request['id'] = str(uuid.UUID(request['id']))
        return native_clients.send(root, profile, request)
    if action == 'submit_message' and profile != 'command':
        request['id'] = str(uuid.UUID(request['id']))
        return native_clients.submit(root, profile, request)[0]
    if action == 'observe_message' and profile != 'command':
        return native_clients.observe(root, profile, str(uuid.UUID(request['id'])), request['nativeAttempt'])
    if action == 'read_delivery' and profile != 'command':
        attempt = request['nativeAttempt']
        if type(attempt) is not int or not 1 <= attempt <= 3:
            raise ValueError('Invalid native attempt')
        identifier = str(uuid.UUID(request['id']))
        return {'delivery': NativeDispatch(root / profile / 'data', identifier, attempt).delivery()}
    if action == 'command':
        if profile != 'command':
            raise PermissionError('Command execution is not available on agent-message profiles')
        identifier = str(uuid.UUID(request['id']))
        rule = request['command']
        if not isinstance(rule.get('program'), str) or not rule['program'].startswith('/') or not isinstance(rule.get('arguments'), list):
            raise PermissionError('command_denied: expected configured executable and argument array')
        result = root / 'command/data' / (identifier + '.json')
        marker = result.with_suffix('.started')
        if result.exists():
            return json.loads(result.read_text())
        with marker.open('x') as stream:
            stream.write(identifier)
            stream.flush()
        working = Path(request['workspace']) if request.get('workspace') else workspace(root, 'command')
        if not working.is_absolute() or working.resolve()!=working or not working.is_dir():raise PermissionError('Configured command workspace is invalid')
        process = subprocess.run([rule['program'], *rule['arguments']], cwd=working, capture_output=True, timeout=10)
        response = {'requestId': identifier, 'nonce': request['nonce'], 'workspace': str(working), 'user': subprocess.check_output(['id', '-un'], text=True).strip(),
                    'stdout': process.stdout[:65536].decode('utf-8', 'replace'), 'stderr': process.stderr[:16384].decode('utf-8', 'replace'), 'exitCode': process.returncode,
                    'commandId': request['commandId'], 'program': rule['program'], 'arguments': rule['arguments']}
        commit(result, response)
        return response
    raise PermissionError('Unsupported bridge operation')


if __name__ == '__main__':
    try:
        print(json.dumps(main(), ensure_ascii=False))
    except Exception as error:
        print(json.dumps(envelope(error), ensure_ascii=True))
        raise SystemExit(1)
