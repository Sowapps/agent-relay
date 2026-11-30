"""Read the owned tmux pane and process lineage for native lifecycle operations."""
import os
from pathlib import Path

from native_clients import _process_fields, process_stamp, tmux
from native_layout import owned_socket_absent


def owned_processes():
    found = {}
    for entry in Path('/proc').iterdir():
        if not entry.name.isdecimal():
            continue
        try:
            if entry.stat().st_uid != os.getuid():
                continue
            fields = _process_fields(entry.name)
        except (FileNotFoundError, ProcessLookupError):
            continue
        if fields[0] not in ('Z', 'X', 'x'):
            found[int(entry.name)] = (int(fields[1]), int(fields[3]), int(fields[19]))
    return found


def tracked(processes, leader, prior=None):
    live = {pid for pid, (_, sid, _) in processes.items() if sid == leader}
    for pid, ticks in (prior or {}).items():
        if int(pid) in processes and processes[int(pid)][2] == ticks:
            live.add(int(pid))
    while True:
        descendants = {pid for pid, (parent, _, _) in processes.items() if parent in live}
        if descendants <= live:
            return {str(pid): processes[pid][2] for pid in sorted(live)}
        live |= descendants


def inspect_pane(root, client, refuse):
    result = tmux(root, 'list-panes', '-a', '-F', '#{session_name}\t#{pane_pid} #{pane_dead} #{session_id}', check=False)
    if result.returncode:
        try:
            if owned_socket_absent(root / 'tmux.sock'):
                return None
        except OSError as error:
            raise refuse('The owned terminal socket could not be verified.') from error
        raise refuse('The owned terminal could not be inspected.')
    matches = [line.partition('\t')[2] for line in result.stdout.splitlines() if line.partition('\t')[0] == client]
    if not matches:
        return None
    if len(matches) != 1:
        raise refuse('The native session does not have a single owned terminal.')
    fields = matches[0].split()
    if len(fields) != 3 or not fields[0].isdecimal() or fields[1] not in ('0', '1') or not fields[2].startswith('$') or not fields[2][1:].isdecimal():
        raise refuse('The owned terminal identity could not be read.')
    leader = int(fields[0])
    if fields[1] == '1':
        return None
    stamp = process_stamp(leader)
    if stamp is None:
        raise refuse('The owned terminal process generation could not be verified.')
    return leader, stamp['generation'], fields[2]
