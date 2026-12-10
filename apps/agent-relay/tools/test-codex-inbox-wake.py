"""Verify exact chat binding, batching and safe recovery of the Codex wake adapter."""

from copy import deepcopy
import json
import unittest
import uuid

from codex_inbox_wake import NOTICE_NAME, WakeRefusal, wake_once


class Control:
    def __init__(self):
        self.active = 'idle'
        self.connection = str(uuid.uuid4())
        self.projects = [str(uuid.uuid4()), str(uuid.uuid4())]
        self.binding = dict(thread='test-chat', server='relay_fixture', connection=self.connection, projects=self.projects)
        self.message = str(uuid.uuid4())
        self.turns = []
        self.lose_response = False

    def call(self, operation, arguments):
        if operation == 'thread/read':
            return dict(thread=dict(id='test-chat', status=dict(type=self.active)))
        if operation == 'mcpServer/tool/call':
            if arguments['tool'] == 'get_connection_status':
                result = dict(host=dict(connectionId=self.connection))
            else:
                options = arguments['arguments']['arguments']
                items = [] if options.get('cursor') else [dict(id=self.message, text='Never forward this text.')]
                result = dict(messages=dict(items=items, nextCursor=1))
            return dict(structuredContent=result)
        if operation == 'thread/turns/list':
            return dict(data=self.turns)
        if operation == 'turn/start':
            assert arguments['threadId'] == 'test-chat' and not arguments['input']
            output = arguments['toolOutput']
            turn = dict(id='test-turn', items=[dict(type='functionCallOutput', **output)])
            self.turns.append(turn)
            if self.lose_response:
                raise TimeoutError
            return dict(turn=turn)
        raise AssertionError(operation)


class CodexInboxWakeTests(unittest.TestCase):
    def setUp(self):
        self.control = Control()
        self.retained = {}

    def step(self):
        def save(state):
            self.retained = deepcopy(state)
        return wake_once(self.control, self.control.binding, deepcopy(self.retained), save)

    def test_batch_and_no_duplicate(self):
        self.assertEqual(self.step()['state'], 'submitted')
        output = self.control.turns[0]['items'][0]
        self.assertEqual(output['name'], NOTICE_NAME)
        self.assertNotIn('Never forward', output['output'])
        self.assertEqual(len(json.loads(output['output'])['messages']), 2)
        self.assertEqual(self.step()['state'], 'empty')
        self.assertEqual(len(self.control.turns), 1)

    def test_unknown_submission_recovers_without_second_turn(self):
        self.control.lose_response = True
        with self.assertRaises(TimeoutError):
            self.step()
        self.assertTrue(self.retained['pending'])
        self.assertFalse(self.retained.get('cursors'))
        self.assertEqual(self.step()['state'], 'submitted')
        self.assertEqual(len(self.control.turns), 1)

    def test_unknown_without_proof_is_never_replayed(self):
        self.control.lose_response = True
        with self.assertRaises(TimeoutError):
            self.step()
        self.control.turns.clear()
        self.assertEqual(self.step()['state'], 'unconfirmed')
        self.assertEqual(self.control.turns, [])

    def test_busy_or_unbound_chat_is_not_woken(self):
        self.control.active = 'active'
        self.assertEqual(self.step()['state'], 'chat_unavailable')
        self.control.connection = str(uuid.uuid4())
        with self.assertRaisesRegex(WakeRefusal, 'relay_connection_mismatch'):
            self.step()
        self.assertEqual(self.control.turns, [])


if __name__ == '__main__':
    unittest.main()
