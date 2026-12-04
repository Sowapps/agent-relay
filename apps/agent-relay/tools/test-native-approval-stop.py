"""Exercise guarded approval recovery with isolated Linux tmux, without a model."""

import json
import os
from pathlib import Path
import pwd
import shutil
import signal
import socket
import sys
import tempfile
import time
import uuid


def wait_for(get, seconds=5):
    deadline = time.monotonic() + seconds
    while not (value := get()):
        if time.monotonic() >= deadline:
            raise AssertionError('Timed out waiting for fixture state')
        time.sleep(.05)
    return value


def refuses(recover, root, request, stop, effects_possible=False):
    from native_errors import NativeFailure
    try:
        recover(root, 'codex', request, stop)
    except NativeFailure as error:
        assert error.code == 'cancellation_unconfirmed' and error.effects_possible is effects_possible
    else:
        raise AssertionError('Expected unconfirmed stop')


def dispatch_for(data, scope, native, distribution, allow_work=True):
    from relay_files import commit
    identifier = str(uuid.uuid4())
    request = {'requestId': identifier, 'scope': scope}
    commit(data / f'dispatch-{identifier}.json', {'request': {
        'id': identifier, 'scope': scope, 'expectedNativeGeneration': native,
        'expectedDistributionGeneration': distribution, 'allowLocalWork': allow_work}})
    return request


def idle_restart_scenario(root):
    from approval_stop import pane
    from idle_restart import receipt, stop_at_idle
    from native_clients import start, submit, tmux
    from native_dispatch import NativeDispatch
    from native_errors import NativeFailure
    from relay_files import commit, context
    profile = root / 'codex'
    config = profile / 'config'
    logs = config / 'sessions'
    logs.mkdir(parents=True)
    workspace = root.parent.parent / 'workspace'
    workspace.mkdir()
    conversation = str(uuid.uuid4())
    log = logs / f'fixture-{conversation}.jsonl'

    def event(value):
        log.write_text(json.dumps({'type': 'event_msg', 'payload': {'type': value}}) + '\n')

    entry = root / 'codex-fixture'
    entry.write_text('#!/usr/bin/env python3\nimport os, sys, time\nfrom pathlib import Path\n'
                     f'sys.path.insert(0, {str(root.parent.parent / "install")!r})\n'
                     'from native_clients import process_stamp\nfrom relay_files import commit\n'
                     f'data=Path({str(profile / "data")!r})\n'
                     'commit(data/"mcp-initialized.json", {"initialized":True,"nativeAncestors":[process_stamp(os.getpid())["generation"]]})\n'
                     'commit(data/"argv.json", sys.argv[1:])\ntime.sleep(30)\n')
    entry.chmod(0o700)
    (root / 'install').symlink_to(root.parent.parent / 'install', target_is_directory=True)
    (config / 'config.toml').write_text('sandbox_mode="workspace-write"\napproval_policy="never"\n')
    commit(profile / 'context.json', context(root, 'codex') | {'workspace': str(workspace), 'nativeExecutable': str(entry)})
    commit(profile / 'native-conversation.json', {'id': conversation})
    event('task_started')
    start(root, 'codex', allow_work=True, resume=True, require_pinned=True)
    argv = profile / 'data/argv.json'
    wait_for(argv.exists)
    _, generation, _ = pane(root, 'codex')
    assert stop_at_idle(root, 'codex', generation, conversation) == {'conversation': None}
    assert pane(root, 'codex')[1] == generation
    event('task_complete')
    assert stop_at_idle(root, 'codex', 'unexpected', conversation) == {'conversation': None}
    stop_at_idle(root, 'codex', generation, conversation)

    def observe_stop():
        try:
            return stop_at_idle(root, 'codex', None, conversation)['conversation']
        except NativeFailure as error:
            if error.code != 'session_runtime_still_active':
                raise
            return None

    assert wait_for(observe_stop) == conversation
    assert receipt(root, 'codex').exists()
    argv.unlink()
    start(root, 'codex', allow_work=True, resume=True, require_pinned=True,
          additional_workspaces={'revision': 1, 'roots': []})
    wait_for(argv.exists)
    assert json.loads(argv.read_text())[-2:] == ['resume', conversation]
    assert pane(root, 'codex')[1] != generation
    assert pane(root, 'independent') is not None
    print('NATIVE_IDLE_RESTART=PASS (work and generation guards, retained stop, pinned reopen, independent terminal)')
    data = profile / 'data'
    commit(data / 'auth-state.json', {'authenticated': True, 'checkedAt': time.time(), 'credentialStamp': 0})
    identifier = str(uuid.uuid4())
    current_generation = pane(root, 'codex')[1]
    request = {'id': identifier, 'text': 'Isolated terminal input fixture', 'allowLocalWork': True,
               'scope': context(root, 'codex'), 'expectedNativeGeneration': current_generation,
               'expectedWorkspaces': {'revision': 1, 'roots': []}}
    result, _ = submit(root, 'codex', request)
    receipt = NativeDispatch(data, identifier).delivery()
    assert result['submitted'] and result['delivery'] == receipt
    assert receipt['requestId'] == identifier and receipt['nativeGeneration'] == current_generation
    assert receipt['nativeConversationId'] == conversation and receipt['attempt'] == 1
    try:
        submit(root, 'codex', request)
    except NativeFailure as error:
        assert error.code == 'reply_unconfirmed'
    else:
        raise AssertionError('The retained delivery was submitted twice')
    print('NATIVE_DELIVERY_RECEIPT=PASS (retained terminal receipt, original request and generation, no replay)')


def exercise(base, adapter):
    session = uuid.uuid4()
    root = base / 'sessions' / session.hex
    data = root / 'codex' / 'data'
    data.mkdir(parents=True)
    tools = base / 'install'
    shutil.copytree(adapter, tools)
    layout = tools / 'native-layout.json'
    layout.write_text(json.dumps(json.loads(layout.read_text()) | {'base': str(base)}))
    sys.path.insert(0, str(tools))
    from approval_stop import pane, recover
    from native_layout import owned_socket_absent
    endpoint = base / 'socket-probe'
    assert owned_socket_absent(endpoint)
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as listener:
        listener.bind(str(endpoint))
        listener.listen(1)
        assert not owned_socket_absent(endpoint)
    assert owned_socket_absent(endpoint)
    from native_clients import process_stamp, tmux
    from relay_files import commit
    from session_adapter_files import parked_approval_stop

    (root / 'tmux.conf').touch()
    commit(root / 'provision-owner.json', {'sessionId': str(session), 'user': pwd.getpwuid(os.getuid()).pw_name})
    scope = {key: str(uuid.uuid4()) for key in ('projectId', 'senderId', 'recipientId', 'workspaceId')}
    commit(root / 'codex' / 'context.json', scope | {'sessionId': str(session)})

    pid_file = root / 'child.pid'
    launcher = root / 'fixture.py'
    launcher.write_text('import subprocess, time\nfrom pathlib import Path\n'
                        'child = subprocess.Popen(["sleep", "30"], start_new_session=True)\n'
                        f'Path({str(pid_file)!r}).write_text(str(child.pid))\n'
                        'time.sleep(30)\n')
    child = None
    child_stamp = None
    try:
        tmux(root, 'new-session', '-d', '-s', 'independent', 'sleep', '30')
        tmux(root, 'new-session', '-d', '-s', 'codex', sys.executable, str(launcher))
        child = int(wait_for(lambda: pid_file.exists() and pid_file.read_text()))
        child_stamp = process_stamp(child)
        assert child_stamp is not None

        identifier = str(uuid.uuid4())
        request = {'requestId': identifier, 'scope': scope}
        dispatch = {'id': identifier, 'scope': scope, 'expectedNativeGeneration': 'wrong-generation',
                    'expectedDistributionGeneration': process_stamp(1)['generation'], 'allowLocalWork': False}
        path = data / f'dispatch-{identifier}.json'
        commit(path, {'request': dispatch})
        refuses(recover, root, request, False)
        generation = pane(root, 'codex')[1]
        dispatch['expectedNativeGeneration'] = generation
        commit(path, {'request': dispatch})
        assert recover(root, 'codex', request, False) == {'requestId': identifier, 'prepared': True}
        assert pane(root, 'codex')[1] == generation

        assert recover(root, 'codex', request, True) == {'requestId': identifier, 'terminalClosed': True, 'stopped': False}
        assert pane(root, 'codex') is None
        assert process_stamp(child) == child_stamp
        marker = data / f'dispatch-{identifier}.json'
        raw = marker.read_bytes()
        boot = dispatch['expectedDistributionGeneration'].split(':', 1)[0]
        assert not parked_approval_stop(data, marker, identifier, raw, dispatch, boot)
        from native_errors import NativeFailure
        try:
            recover(root, 'codex', request, False, verify_closed=True)
        except NativeFailure as error:
            assert error.code == 'session_runtime_still_active' and not error.effects_possible
        else:
            raise AssertionError('A tracked old runtime did not block reuse')
        os.kill(child, signal.SIGTERM)
        assert recover(root, 'codex', request, True) == {'requestId': identifier, 'stopped': True}
        assert recover(root, 'codex', request, True) == {'requestId': identifier, 'stopped': True}
        assert parked_approval_stop(data, marker, identifier, raw, dispatch, boot)
        assert not parked_approval_stop(data, marker, identifier, raw + b' ', dispatch, boot)
        assert pane(root, 'independent') is not None

        pid_file.unlink()
        tmux(root, 'new-session', '-d', '-s', 'codex', sys.executable, str(launcher))
        child = int(wait_for(lambda: pid_file.exists() and pid_file.read_text()))
        child_stamp = process_stamp(child)
        assert child_stamp is not None
        original = pane(root, 'codex')[1]
        distribution = process_stamp(1)['generation']
        missing = dispatch_for(data, scope, original, distribution)
        assert not parked_approval_stop(data, marker, identifier, raw, dispatch, boot)
        tmux(root, 'kill-session', '-t', 'codex')
        assert pane(root, 'codex') is None and process_stamp(child) == child_stamp
        assert recover(root, 'codex', missing, False)['prepared']
        assert recover(root, 'codex', missing, True)['terminalClosed']
        assert not recover(root, 'codex', missing, True)['stopped']
        os.kill(child, signal.SIGTERM)

        # An already detached child is invisible to a later ancestry/SID census.
        orphan = root / 'orphan.py'
        orphan.write_text('import os, time\nfrom pathlib import Path\n'
                          'if os.fork(): os._exit(0)\n'
                          'os.setsid()\n'
                          f'Path({str(pid_file)!r}).write_text(str(os.getpid()))\n'
                          'time.sleep(30)\n')
        pid_file.unlink()
        tmux(root, 'new-session', '-d', '-s', 'codex', 'sh', '-c', f'{sys.executable} {orphan}; exec sleep 30')
        child = int(wait_for(lambda: pid_file.exists() and pid_file.read_text()))
        child_stamp = process_stamp(child)
        assert child_stamp is not None
        from approval_stop import owned_processes, tracked
        leader, original, _ = pane(root, 'codex')
        assert str(child) not in tracked(owned_processes(), leader)
        writable = dispatch_for(data, scope, original, distribution)
        assert recover(root, 'codex', writable, False)['prepared']
        assert recover(root, 'codex', writable, True) == {
            'requestId': writable['requestId'], 'terminalClosed': True, 'stopped': False}
        assert pane(root, 'codex') is None and process_stamp(child) == child_stamp
        os.kill(child, signal.SIGTERM)
        proof_path = data / f"approval-stop-{writable['requestId']}.json"
        saved_proof = proof_path.read_bytes()
        assert recover(root, 'codex', writable, False, verify_closed=True) == {
            'requestId': writable['requestId'], 'released': True}
        assert proof_path.read_bytes() == saved_proof
        assert pane(root, 'independent') is not None

        # Encode a prior boot in an isolated copy. The local WSL kernel never restarts.
        previous_boot = str(uuid.uuid4())
        previous_native = previous_boot + ':' + original.split(':', 1)[1]
        previous_distro = previous_boot + ':' + distribution.split(':', 1)[1]
        inconsistent = dispatch_for(data, scope, previous_native, distribution)
        refuses(recover, root, inconsistent, False)
        previous = dispatch_for(data, scope, previous_native, previous_distro)
        tmux(root, 'new-session', '-d', '-s', 'codex', 'sleep', '30')
        refuses(recover, root, previous, False)
        assert pane(root, 'codex') is not None
        tmux(root, 'kill-session', '-t', 'codex')
        assert recover(root, 'codex', previous, False)['prepared']
        assert recover(root, 'codex', previous, True)['stopped']
        assert recover(root, 'codex', previous, True)['stopped']
        assert pane(root, 'independent') is not None
        print('NATIVE_APPROVAL_STOP=PASS (same-kernel maintenance proof, detached writer uncertainty, prior boot recovery)')
        idle_restart_scenario(root)
    finally:
        if child_stamp is not None and process_stamp(child) == child_stamp:
            os.kill(child, signal.SIGTERM)
        tmux(root, 'kill-server', check=False)


if __name__ == '__main__':
    source = Path(__file__).resolve().parents[1] / 'wsl'
    with tempfile.TemporaryDirectory(prefix='ar-approval-stop-') as directory:
        exercise(Path(directory), source)
