"""Read and control one owned terminal through a reviewed viewport."""

from datetime import datetime, timezone
from hashlib import sha256
import json
import re
import subprocess
import uuid

from codex_approval import MAX_VIEWPORT
from native_clients import owned_session_root, process_stamp, tmux
from native_errors import NativeFailure
from relay_files import commit, context, reserve
from terminal_prompts import inspect_prompt

CONTROL_KEYS = {
    'up': 'Up', 'down': 'Down', 'left': 'Left', 'right': 'Right', 'enter': 'Enter',
    'tab': 'Tab', 'shift_tab': 'BTab', 'space': 'Space', 'backspace': 'BSpace',
    'home': 'Home', 'end': 'End', 'page_up': 'PPage', 'page_down': 'NPage',
    'escape': 'Escape', 'interrupt': 'C-c'
}


def _owned(root, client, session_id):
    root, identifier = owned_session_root(root)
    binding = context(root, client)
    if identifier != session_id or not binding or binding.get('sessionId') != identifier:
        raise NativeFailure('capability_denied', 'The terminal is not bound to the selected relay session.', False)
    return root


def _target(root, client):
    result = tmux(root, 'list-panes', '-a', '-F', '#{session_name}\t#{pane_id} #{pane_pid} #{pane_dead}', check=False)
    matches = [line.partition('\t')[2] for line in result.stdout.splitlines() if line.partition('\t')[0] == client]
    if result.returncode or len(matches) != 1:
        raise NativeFailure('terminal_unavailable', 'The owned session does not have a single live terminal.', False)
    fields = matches[0].split()
    if len(fields) != 3 or not re.fullmatch(r'%\d+', fields[0]) or not fields[1].isdigit() or fields[2] != '0':
        raise NativeFailure('terminal_unavailable', 'The owned terminal is unavailable.', False)
    pane, pid, _ = fields
    stamp = process_stamp(int(pid))
    if stamp is None:
        raise NativeFailure('terminal_unavailable', 'The terminal process identity could not be verified.', False)
    return pane, pid, stamp['generation']


def _viewport(root, client):
    target = _target(root, client)
    screen = tmux(root, 'capture-pane', '-p', '-t', target[0], check=False)
    if screen.returncode or _target(root, client) != target:
        raise NativeFailure('terminal_changed', 'The terminal changed during capture. Read it again.', False)
    text = ''.join(char for char in screen.stdout if char in '\n\t' or ord(char) >= 32 and not 127 <= ord(char) <= 159).rstrip()
    text = text[-MAX_VIEWPORT:]
    return target, text, inspect_prompt(client, text)


def _revision(target, text):
    return sha256(('\0'.join(target) + '\0' + text).encode('utf-8')).hexdigest()


def read(root, client, session_id):
    root = _owned(root, client, session_id)
    target, text, prompt = _viewport(root, client)
    revision = _revision(target, text)
    return {'client': client, 'text': text,
            'viewportRevision': revision, 'condition': prompt.public(),
            'approval': {'revision': revision, 'text': prompt.text} if prompt.kind == 'approval' else None}


def signal(root, client, session_id, action, revision):
    root = _owned(root, client, session_id)
    if action == 'escape' and revision is None:
        target, keys = _target(root, client), ('Escape',)
    elif action in ('approve', 'refuse') and isinstance(revision, str) and re.fullmatch('[0-9a-f]{64}', revision):
        target, text, prompt = _viewport(root, client)
        if prompt.kind != 'approval' or revision != _revision(target, text):
            raise NativeFailure('terminal_approval_changed', 'The reviewed approval is no longer visible. Read the terminal again.', False)
        keys = prompt.approve if action == 'approve' else prompt.refuse
        # Reserve before sending so a lost acknowledgement cannot apply another key to the same frame.
        marker = root / client / 'data' / ('terminal-decision-' + revision)
        try:
            reserve(marker, {'action': action})
        except FileExistsError as error:
            raise NativeFailure('terminal_decision_recorded', 'A decision was already attempted. Inspect the terminal and request.', False) from error
    else:
        raise NativeFailure('invalid_request', 'Only Escape or a decision for a reviewed approval is accepted.', False)

    _send(root, client, target, 'send-keys -t ' + target[0] + ' ' + ' '.join(keys), revision)
    return _receipt(root, client, action)


def input_at_viewport(root, client, session_id, request_id, revision, key, text):
    root = _owned(root, client, session_id)
    identifier = str(uuid.UUID(request_id))
    if not isinstance(revision, str) or not re.fullmatch('[0-9a-f]{64}', revision):
        raise NativeFailure('invalid_request', 'A reviewed viewport revision is required.', False)
    if (key is None) == (text is None) or (key is not None and key not in CONTROL_KEYS):
        raise NativeFailure('invalid_request', 'Choose one supported key or literal text.', False)
    if text is not None and (not isinstance(text, str) or not 1 <= len(text) <= 1024 or
                             any(ord(char) < 32 or 127 <= ord(char) <= 159 for char in text)):
        raise NativeFailure('invalid_request', 'Literal input must be printable and fit on one line.', False)
    digest = sha256(json.dumps([revision, key, text], ensure_ascii=False).encode('utf-8')).hexdigest()
    marker = root / client / 'data' / ('terminal-input-' + identifier + '.json')

    def previous():
        try:
            retained = json.loads(marker.read_text(encoding='utf-8'))
        except (ValueError, OSError):
            retained = None
        if not isinstance(retained, dict) or not retained.get('intent'):
            raise NativeFailure('terminal_signal_unconfirmed', 'The original input could not be verified. Read the terminal. No repeat was attempted.', True)
        if retained['intent'] != digest:
            raise NativeFailure('id_conflict', 'This terminal input identifier is already in use.', False)
        if retained.get('receipt') is None:
            raise NativeFailure('terminal_signal_unconfirmed', 'The original input may have been sent. Read the terminal. No repeat was attempted.', True)
        return retained['receipt']

    if marker.is_file():
        return previous()
    target, screen, _ = _viewport(root, client)
    if revision != _revision(target, screen):
        raise NativeFailure('terminal_changed', 'The reviewed viewport changed. Read it again.', False)
    try:
        reserve(marker, {'intent': digest})
    except FileExistsError:
        return previous()
    buffer = 'relay-terminal-' + identifier
    if key is not None:
        _send(root, client, target, f'send-keys -t {target[0]} {CONTROL_KEYS[key]}', revision)
    else:
        tmux(root, 'load-buffer', '-b', buffer, '-', input_text=text)
        try:
            _send(root, client, target, f'paste-buffer -p -b {buffer} -t {target[0]}', revision)
        finally:
            tmux(root, 'delete-buffer', '-b', buffer, check=False)
    receipt = _receipt(root, client, key or 'text') | {'inputId': identifier}
    commit(marker, {'intent': digest, 'receipt': receipt})
    return receipt


def _send(root, client, target, command, revision):
    pane, pid, _ = target
    if _target(root, client) != target:
        raise NativeFailure('terminal_changed', 'The terminal process changed. No key was sent.', False)
    if revision is not None:
        checked, current, _ = _viewport(root, client)
        if checked != target or _revision(checked, current) != revision:
            raise NativeFailure('terminal_changed', 'The reviewed viewport changed before input. No key was sent.', False)
    condition = '#{&&:#{==:#{pane_pid},' + pid + '},#{==:#{pane_dead},0}}'
    try:
        receipt = tmux(root, 'if-shell', '-F', '-t', pane, condition,
                       command + ' ; display-message -p sent',
                       'display-message -p changed', check=False)
    except subprocess.TimeoutExpired as error:
        raise NativeFailure('terminal_signal_unconfirmed', 'Delivery could not be confirmed. Read the terminal before sending another key.') from error
    if receipt.stdout.strip() == 'changed':
        raise NativeFailure('terminal_changed', 'The terminal process changed. No key was sent.', False)
    if receipt.returncode or receipt.stdout.strip() != 'sent':
        raise NativeFailure('terminal_signal_unconfirmed', 'Delivery could not be confirmed. Read the terminal before sending another key.')


def _receipt(root, client, action):
    result = {'action': action, 'keySent': True, 'observedAt': datetime.now(timezone.utc).isoformat()}
    try:
        target, screen, prompt = _viewport(root, client)
        return result | {'viewportRevision': _revision(target, screen), 'condition': prompt.public()}
    except (NativeFailure, OSError, subprocess.SubprocessError):
        return result | {'observationError': 'terminal_unavailable'}
