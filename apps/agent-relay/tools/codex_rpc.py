"""Native Codex diagnostics; never starts a model turn or approves a request."""
from stdio_rpc import StdioRpc


def control_arguments(executable, socket):
    return [str(executable), 'app-server', 'proxy', '--sock', str(socket)]


def websocket_control_arguments(relay_executable, socket):
    return [str(relay_executable), 'codex-control-proxy', '--socket', str(socket)]


def initialize_codex(rpc, name, version, *, experimental=False):
    arguments = dict(clientInfo=dict(name=name, version=version))
    if experimental:
        arguments['capabilities'] = dict(experimentalApi=True)
    result = rpc.call('initialize', arguments, timeout=10)
    rpc._write({'method': 'initialized'})
    return result


class CodexRpc(StdioRpc):
    def __init__(self, executable, root, stderr, overrides=(), environment=None):
        super().__init__([str(executable), *overrides, 'app-server', '--stdio'], root, stderr, environment)
        try:
            self.initialization = initialize_codex(self, 'agent_relay_diagnostics', '1.0', experimental=True)
        except BaseException:
            self.close()
            raise
