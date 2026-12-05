"""Exercise exact terminal targeting and fixed keys with private tmux fixtures."""

import json
import os
from pathlib import Path
import pwd
import shutil
import subprocess
import sys
import tempfile
import time
import uuid


def wait_for(read):
    deadline = time.monotonic() + 3
    while not (value := read()):
        if time.monotonic() >= deadline:
            raise AssertionError('Timed out waiting for fixture')
        time.sleep(.05)
    return value


def exercise(base):
    source = Path(__file__).resolve().parents[1] / 'wsl'
    install = shutil.copytree(source, base / 'install')
    layout = install / 'native-layout.json'
    layout.write_text(json.dumps(json.loads(layout.read_text()) | {'base': str(base)}))
    sys.path.insert(0, str(install))
    from native_clients import process_stamp, tmux
    from approval_stop import pane, verify_dormant
    from native_errors import NativeFailure
    from terminal_control import input_at_viewport, read, signal

    session = str(uuid.uuid4())
    root = base / 'sessions' / session.replace('-', '')
    folder = root / 'codex'
    (folder / 'data').mkdir(parents=True)
    scope = {key: str(uuid.uuid4()) for key in ('projectId', 'senderId', 'recipientId', 'workspaceId')}
    (folder / 'context.json').write_text(json.dumps({'sessionId': session, **scope}))
    (root / 'provision-owner.json').write_text(json.dumps({
        'sessionId': session, 'user': pwd.getpwuid(os.getuid()).pw_name}))
    (root / 'tmux.conf').touch()
    agent = base / 'fake-client.py'
    agent.write_text(
        'import os,sys,tty\n'
        'from pathlib import Path\n'
        'tty.setraw(0)\n'
        'screen,seen=map(Path,sys.argv[1:3])\n'
        'def draw(): print("\\033[2J\\033[H"+screen.read_text().replace("\\n","\\r\\n"),end="",flush=True)\n'
        'draw()\n'
        'while key:=os.read(0,1):\n'
        ' if key==b"r": draw()\n'
        ' else:\n'
        '  with seen.open("ab") as stream: stream.write(key)\n'
    )
    screen, seen, other_keys = (base / name for name in ('screen.txt', 'seen', 'other'))

    def approve_screen(command):
        return ('Would you like to run the following command?\n\n'
                f'Reason: isolated fixture\n$ {command}\n\n'
                '› 1. Yes, proceed (y)\n'
                '  2. Yes, and do not ask again (p)\n'
                '  3. No, and tell Codex what to do differently (esc)\n\n'
                'Press enter to confirm or esc to cancel\n')

    def rejects(code, action):
        try:
            action()
        except NativeFailure as error:
            assert error.code == code, error
        else:
            raise AssertionError('Expected ' + code)

    def bridge(operation, **arguments):
        result = subprocess.run(
            [sys.executable, str(install / 'relay_bridge.py'), operation, str(root), 'codex'],
            input=json.dumps({'sessionId': session, **arguments}),
            capture_output=True, text=True, timeout=4, check=True)
        return json.loads(result.stdout)

    screen.write_text(approve_screen('fixture original'))
    try:
        tmux(root, 'new-session', '-d', '-s', 'codex', 'python3', str(agent), str(screen), str(seen))
        tmux(root, 'new-session', '-d', '-s', 'independent', 'python3', str(agent), str(screen), str(other_keys))
        revision = wait_for(lambda: read(root, 'codex', session)['approval'])['revision']
        rejects('capability_denied', lambda: read(root, 'codex', str(uuid.uuid4())))
        screen.write_text(approve_screen('fixture replacement'))
        tmux(root, 'send-keys', '-t', 'codex', 'r')
        wait_for(lambda: 'fixture replacement' in read(root, 'codex', session)['text'])
        rejects('terminal_approval_changed', lambda: signal(root, 'codex', session, 'approve', revision))
        assert not seen.exists()
        revision = bridge('read_terminal')['approval']['revision']
        assert bridge('signal_terminal', action='approve', approvalRevision=revision)['keySent']
        rejects('terminal_decision_recorded', lambda: signal(root, 'codex', session, 'approve', revision))
        assert wait_for(lambda: seen.exists() and seen.read_bytes()) == b'y'
        screen.write_text(approve_screen('fixture refuse'))
        tmux(root, 'send-keys', '-t', 'codex', 'r')
        wait_for(lambda: 'fixture refuse' in read(root, 'codex', session)['text'])
        revision = read(root, 'codex', session)['approval']['revision']
        assert bridge('signal_terminal', action='refuse', approvalRevision=revision)['keySent']
        wait_for(lambda: seen.read_bytes() == b'y\x1b')
        screen.write_text(approve_screen('fixture MCP').replace('Would you like to run the following command?',
            'Allow relay_project.get_connection_status?'))
        tmux(root, 'send-keys', '-t', 'codex', 'r')
        wait_for(lambda: 'fixture MCP' in read(root, 'codex', session)['text'])
        mcp = bridge('read_terminal')['approval']
        assert 'Allow relay_project.get_connection_status?' in mcp['text']
        assert bridge('signal_terminal', action='refuse', approvalRevision=mcp['revision'])['keySent']
        wait_for(lambda: seen.read_bytes() == b'y\x1b\x1b')
        def discovery_screen(detail):
            return ('relay_project needs your approval.\n'
                    f'Confirm relay_project.discover_operations ({detail})\n'
                    '› 1. Yes, provide the requested info (y)\n'
                    '  2. No, but continue without it (n)\n'
                    '  3. Cancel this request (esc)\n'
                    'Press enter to confirm or esc to cancel\n')
        for decision, expected in (('approve', b'y\x1b\x1by'), ('refuse', b'y\x1b\x1byn')):
            screen.write_text(discovery_screen(decision))
            tmux(root, 'send-keys', '-t', 'codex', 'r')
            wait_for(lambda: f'({decision})' in read(root, 'codex', session)['text'])
            snapshot = bridge('read_terminal')['approval']
            assert 'relay_project.discover_operations' in snapshot['text']
            assert bridge('signal_terminal', action=decision, approvalRevision=snapshot['revision'])['keySent']
            wait_for(lambda: seen.read_bytes() == expected)
        screen.write_text('Unknown modal.\nWould you like to run the following command?\nHistorical heading only.\n')
        tmux(root, 'send-keys', '-t', 'codex', 'r')
        wait_for(lambda: 'Unknown modal.' in read(root, 'codex', session)['text'])
        assert read(root, 'codex', session)['approval'] is None
        assert bridge('signal_terminal', action='escape')['keySent']
        wait_for(lambda: seen.read_bytes() == b'y\x1b\x1byn\x1b')
        before = seen.read_bytes()
        screen.write_text('Field 1/1\nAllow the relay_project MCP server to run tool "invoke_operation"?\n'
                          'operation_id: list_results\n'
                          '› 1. Allow                   Run the tool and continue.\n'
                          '  2. Allow for this session  Run the tool and remember this choice for this session.\n'
                          '  3. Always allow            Run the tool and remember this choice for future tool calls.\n'
                          '  4. Cancel                  Cancel this tool call\n'
                          '  enter to submit | esc to cancel\n')
        tmux(root, 'send-keys', '-t', 'codex', 'r')
        wait_for(lambda: 'Field 1/1' in read(root, 'codex', session)['text'])
        modern = bridge('read_terminal')['approval']
        assert modern is not None
        assert bridge('signal_terminal', action='approve', approvalRevision=modern['revision'])['keySent']
        wait_for(lambda: seen.read_bytes() == before + b'\r')

        screen.write_text('Unknown terminal interaction\nReturn to select | Esc to cancel\n')
        tmux(root, 'send-keys', '-t', 'codex', 'r')
        wait_for(lambda: 'Unknown terminal interaction' in read(root, 'codex', session)['text'])
        unknown = bridge('read_terminal')
        assert unknown['approval'] is None and unknown['condition']['kind'] == 'input_required'
        input_id = str(uuid.uuid4())
        rejects('terminal_changed', lambda: input_at_viewport(root, 'codex', session, input_id, modern['revision'], 'down', None))
        receipt = bridge('terminal_input', inputId=input_id, viewportRevision=unknown['viewportRevision'], key='enter')
        wait_for(lambda: seen.read_bytes() == before + b'\r\r')
        assert bridge('terminal_input', inputId=input_id, viewportRevision=unknown['viewportRevision'], key='enter') == receipt
        rejects('id_conflict', lambda: input_at_viewport(root, 'codex', session, input_id, unknown['viewportRevision'], 'escape', None))
        rejects('invalid_request', lambda: input_at_viewport(root, 'codex', session, str(uuid.uuid4()),
                unknown['viewportRevision'], None, 'fixture\n'))
        assert seen.read_bytes() == before + b'\r\r'
        claude_folder = root / 'claude'
        (claude_folder / 'data').mkdir(parents=True)
        (claude_folder / 'context.json').write_text(json.dumps({'sessionId': session, **scope}))
        claude_screen, claude_keys = base / 'claude-screen.txt', base / 'claude-keys'
        claude_screen.write_text('Do you want to proceed?\n'
                                 '❯ 1. Yes\n'
                                 '  2. Yes, and don’t ask again\n'
                                 '  3. No\n'
                                 ' Esc to cancel · Tab to amend\n')
        tmux(root, 'new-session', '-d', '-s', 'claude', 'python3', str(agent), str(claude_screen), str(claude_keys))
        claude = wait_for(lambda: read(root, 'claude', session)['approval'])
        assert signal(root, 'claude', session, 'approve', claude['revision'])['keySent']
        wait_for(lambda: claude_keys.exists() and claude_keys.read_bytes() == b'\r')
        claude_screen.write_text('Unfamiliar Claude setup\nSelect a profile\nEsc to cancel\n')
        tmux(root, 'send-keys', '-t', 'claude', 'r')
        wait_for(lambda: 'Unfamiliar' in read(root, 'claude', session)['text'])
        choice = read(root, 'claude', session)
        assert choice['approval'] is None and choice['condition']['kind'] == 'input_required'
        assert input_at_viewport(root, 'claude', session, str(uuid.uuid4()), choice['viewportRevision'], 'escape', None)['keySent']
        wait_for(lambda: claude_keys.read_bytes() == b'\r\x1b')
        claude_screen.write_text('Unstructured screen without known instructions\n')
        tmux(root, 'send-keys', '-t', 'claude', 'r')
        wait_for(lambda: 'Unstructured screen' in read(root, 'claude', session)['text'])
        opaque = read(root, 'claude', session)
        assert opaque['condition']['kind'] == 'unknown'
        interrupted_id = str(uuid.uuid4())
        (claude_folder / 'data' / f'terminal-input-{interrupted_id}.json').write_text('{')
        rejects('terminal_signal_unconfirmed', lambda: input_at_viewport(root, 'claude', session, interrupted_id,
                opaque['viewportRevision'], 'enter', None))
        assert claude_keys.read_bytes() == b'\r\x1b'
        literal = 'mode 1'
        assert input_at_viewport(root, 'claude', session, str(uuid.uuid4()), opaque['viewportRevision'], None, literal)['keySent']
        wait_for(lambda: claude_keys.read_bytes() == b'\r\x1b' + literal.encode())
        assert not other_keys.exists()
        original = str(uuid.uuid4())
        history = folder / 'config' / 'sessions'
        history.mkdir(parents=True)
        (history / (original + '.jsonl')).touch()
        (folder / 'native-conversation.json').write_text(json.dumps({'id': original}))
        expired = str(uuid.uuid4())
        (folder / 'data' / f'dispatch-{expired}.json').write_text(json.dumps({'request': {
            'id': expired, 'scope': scope, 'expectedNativeGeneration': pane(root, 'codex')[1],
            'expectedDistributionGeneration': process_stamp(1)['generation']}}))
        proof_request = {'requestId': expired, 'scope': scope}
        assert verify_dormant(root, 'codex', proof_request)['reason'] == 'terminal_live'
        tmux(root, 'kill-session', '-t', 'codex')
        proof = verify_dormant(root, 'codex', proof_request)
        assert proof['dormant'], proof
        assert tmux(root, 'has-session', '-t', 'independent', check=False).returncode == 0
        print('NATIVE_TERMINAL_CONTROL=PASS (fresh one-time decision, stale/replay refusal, unknown prompt Escape, other pane untouched)')
        print('NATIVE_TERMINAL_RECOVERY=PASS (Codex MCP choice, Claude approval and unknown viewport control, duplicate refused or retained)')
        print('NATIVE_DORMANT_APPROVAL=PASS (original terminal absent, pinned conversation retained)')
    finally:
        tmux(root, 'kill-server', check=False)


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='ar-terminal-control-') as directory:
        exercise(Path(directory))
