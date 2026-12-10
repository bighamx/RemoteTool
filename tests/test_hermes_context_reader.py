"""Read real native context anchors through the current read-only Hermes interface."""
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1] / 'WebApplication/Tools/HermesManagement'))
from hermes_context import open_context_reader


class NativeContextReaderTests(unittest.TestCase):
    def setUp(self):
        try:
            import hermes_constants
            from persistence_assembly import open_persistence, profile_scope
            from persistence.conversation.sessions import NewSession
            from persistence.conversation.messages import NewMessage
            from agent.usage_anchor import capture_usage_anchor
        except ImportError as error:
            self.skipTest('Installed Hermes runtime required: ' + str(error))
        self.temp = tempfile.TemporaryDirectory(prefix='remotetool-context-reader-')
        self.addCleanup(self.temp.cleanup)
        self.home = Path(self.temp.name)
        self.source = Path(hermes_constants.__file__).parent
        env = patch.dict(os.environ, {'HERMES_HOME': str(self.home), 'HERMES_DISABLE_LAZY_INSTALLS': '1'})
        env.start(); self.addCleanup(env.stop)
        store = open_persistence(profile_scope(home=self.home))
        try:
            store.sessions.create(NewSession(session_id='fixture', source='api_server', model='fixture-model',
                model_config={'context_length': 1000000}))
            store.messages.append('fixture', NewMessage(role='user', content='original question'))
            anchor = capture_usage_anchor(120, 12, [{'role': 'user', 'content': 'original question'}])
            store.sessions.patch_model_config('fixture', {'_usage_anchor': anchor})
            store.messages.append('fixture', NewMessage(role='assistant', content='reply'))
        finally:
            store.close()

    def test_current_reader_resolves_history_and_native_anchor_without_writer(self):
        from agent.usage_anchor import persisted_anchor_tokens
        with open_context_reader() as reader:
            self.assertTrue(reader.persistence.read_only)
            sid = reader.resolve_resume_session_id('fixture')
            self.assertEqual(sid, 'fixture')
            messages = reader.get_messages_as_conversation(sid)
            self.assertEqual(persisted_anchor_tokens(reader, sid, messages), 132)
            with self.assertRaises(Exception):
                reader.persistence.sessions.set_title(sid, 'must not write')
            self.assertNotEqual(reader.get_session(sid).get('title'), 'must not write')

    def test_actual_management_subprocess_returns_context_and_preserves_database(self):
        script = Path(__file__).parents[1] / 'WebApplication/Tools/HermesManagement/hermes_management.py'
        child = subprocess.run([sys.executable, str(script)], cwd=self.source,
            input=json.dumps({'action': 'session_context', 'body': {'session_id': 'fixture'}}),
            capture_output=True, text=True, timeout=15, env={**os.environ, 'PYTHONPATH': str(self.source)})
        self.assertEqual(child.returncode, 0, child.stdout)
        result = json.loads(child.stdout.strip().splitlines()[-1])
        self.assertTrue(result['available'])
        self.assertEqual((result['tokens'], result['limit'], result['estimated']), (132, 1000000, False))
        with closing(sqlite3.connect('file:' + str(self.home / 'state.db') + '?mode=ro', uri=True)) as db:
            self.assertEqual(db.execute('select count(*) from messages').fetchone()[0], 2)
            self.assertEqual(db.execute('pragma integrity_check').fetchone()[0], 'ok')


if __name__ == '__main__':
    unittest.main()
