import ast
import contextlib
import importlib.util
import io
import json
from pathlib import Path
import sys
import types
import unittest
from unittest.mock import patch

BASE = Path(__file__).parents[1] / 'WebApplication/Tools/HermesManagement'

class ArchiveListTests(unittest.TestCase):
    def call(self, offset=0):
        calls = []
        class Database:
            def list_sessions_rich(self, **kwargs):
                calls.append(kwargs)
                return [dict(id=str(index), title='History', source='cli', system_prompt='private', model_config={'token':'private'})
                        for index in range(kwargs['offset'], min(102, kwargs['offset'] + kwargs['limit']))]
            def close(self):
                calls.append('closed')
        state = types.ModuleType('hermes_state')
        state.SessionDB = Database
        spec = importlib.util.spec_from_file_location('hermes_message_actions', BASE / 'hermes_message_actions.py')
        actions = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(actions)
        tree = ast.parse((BASE / 'hermes_management.py').read_text(encoding='utf-8-sig'))
        node = next(item for item in tree.body if isinstance(item, ast.FunctionDef) and item.name == 'main')
        scope = dict(json=json, sys=sys, contextlib=contextlib, io=io)
        exec(compile(ast.Module(body=[node], type_ignores=[]), 'archive-handler', 'exec'), scope)
        output = io.StringIO()
        with patch.dict(sys.modules, {'hermes_state':state, 'hermes_message_actions':actions}), patch.object(sys, 'stdin', io.StringIO(json.dumps({'action':'session_archive_list','body':{'offset':offset}}))), contextlib.redirect_stdout(output):
            scope['main']()
        return json.loads(output.getvalue()), calls

    def test_native_archive_pages_have_safe_fields_and_no_mutation(self):
        first, calls = self.call()
        second, _ = self.call(50)
        last, _ = self.call(100)
        self.assertEqual([len(first['data']), len(second['data']), len(last['data'])], [50,50,2])
        self.assertTrue(first['has_more'])
        self.assertFalse(last['has_more'])
        self.assertNotEqual(first['data'][0]['id'], second['data'][0]['id'])
        self.assertTrue(calls[0]['archived_only'])
        self.assertTrue(first['data'][0]['archived'])
        self.assertNotIn('system_prompt', first['data'][0])
        self.assertNotIn('model_config', first['data'][0])
        self.assertEqual(calls[-1], 'closed')

    def test_invalid_offset_is_rejected(self):
        with self.assertRaises(ValueError):
            self.call(-1)

if __name__ == '__main__':
    unittest.main()
