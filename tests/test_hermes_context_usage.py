"""Model replay, complete fallback accounting, and native anchor validation."""
import json
import sys
import types
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path('WebApplication/Tools/HermesManagement').resolve()))
from hermes_context import session_context_usage


class ContextUsageTests(unittest.TestCase):
    def setUp(self):
        self.model = [{'role': 'user', 'content': 'model input'}]
        self.seen = []
        self.tokens = None
        self.anchor = types.ModuleType('agent.usage_anchor')
        self.anchor.persisted_anchor_tokens = self.measure
        self.breakdown = types.ModuleType('agent.context_breakdown')
        self.breakdown.stored_context_breakdown = self.estimate
        self.tools = types.ModuleType('agent.tool_snapshot')
        self.tools.pinned_tool_defs = lambda pin: [{'schema': pin}]
        self.conversation = types.ModuleType('persistence.conversation.messages')
        self.conversation.ConversationRequest = lambda **kw: types.SimpleNamespace(**kw)
        self.modules = patch.dict(sys.modules, {'agent.usage_anchor': self.anchor,
            'agent.context_breakdown': self.breakdown, 'agent.tool_snapshot': self.tools,
            'persistence.conversation.messages': self.conversation})
        self.modules.start(); self.addCleanup(self.modules.stop)

    def measure(self, db, sid, messages):
        self.assertEqual(self.model, messages)
        self.seen.append(('anchor', sid))
        return self.tokens

    def estimate(self, prompt, tools, messages):
        self.seen.append(('estimate', prompt, tools, messages))
        return {'estimated_total': 19000 + len(messages) * 1000}

    def reader(self):
        def read(sid, request):
            self.assertTrue(request.repair_alternation)
            self.assertTrue(request.include_row_ids)
            return [types.SimpleNamespace(role='session_meta', as_openai_message=lambda: {'role': 'session_meta'}),
                    types.SimpleNamespace(role='user', as_openai_message=lambda: self.model[0])]
        return types.SimpleNamespace(persistence=types.SimpleNamespace(messages=types.SimpleNamespace(read_conversation=read)))

    def test_stale_anchor_includes_frozen_prompt_skills_and_pinned_tools(self):
        result = session_context_usage(self.reader(), 'session', {'system_prompt': 'frozen prompt with skills', 'tool_names': json.dumps({'pin': 'saved'})})
        self.assertEqual({'available': True, 'tokens': 20000, 'estimated': True}, result)
        self.assertEqual(('estimate', 'frozen prompt with skills', [{'schema': {'pin': 'saved'}}], self.model), self.seen[-1])

    def test_valid_anchor_is_not_double_charged_for_prompt_and_tools(self):
        self.tokens = 40708
        result = session_context_usage(self.reader(), 'session', {'system_prompt': 'prompt', 'tool_names': 'unread because anchor is valid'})
        self.assertEqual({'available': True, 'tokens': 40708, 'estimated': False}, result)
        self.assertEqual([('anchor', 'session')], self.seen)

    def test_resume_model_projection_precedes_display_history(self):
        db = types.SimpleNamespace(get_resume_conversations=lambda sid: (self.model, [{'role': 'user', 'content': 'display only'}]))
        self.tokens = 12345
        self.assertEqual(12345, session_context_usage(db, 'session', {})['tokens'])

    def test_empty_transcript_still_reports_preloaded_prompt(self):
        self.model = []
        db = types.SimpleNamespace(get_messages_as_conversation=lambda sid: [])
        self.assertTrue(session_context_usage(db, 'session', {'system_prompt': 'preset'})['available'])


if __name__ == '__main__': unittest.main()
