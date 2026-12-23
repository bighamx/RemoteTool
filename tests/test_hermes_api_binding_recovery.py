"""Run with Hermes' managed interpreter; all stores and routes are isolated fixtures."""
import json
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

try:
    from gateway.config import GatewayConfig, Platform
    from gateway.session import SessionSource, SessionStore
    from gateway.session_authority import SessionAuthority
    from gateway.session_api import bind_api_session, restore_api_session
    from gateway.platform_registry import PlatformEntry, platform_registry
    from persistence_assembly import open_persistence, profile_scope
    from persistence.core.errors import AuthorityRefusal
    from tests.fixtures.storage_seed import seed_session, seed_messages
except ModuleNotFoundError:
    if __name__ == '__main__':
        print('SKIP: requires an installed Hermes source and managed interpreter')
        raise SystemExit(0)
    raise unittest.SkipTest('Requires an installed Hermes source and managed interpreter')


class ApiBindingRecovery(unittest.TestCase):
    def setUp(self):
        platform_registry.register(PlatformEntry('qqbot', 'Isolated QQ fixture', lambda config: None, lambda: True))
        self.tmp = tempfile.TemporaryDirectory(); self.addCleanup(self.tmp.cleanup)
        self.home = Path(self.tmp.name)
        self.db = open_persistence(profile_scope(home=self.home)); self.addCleanup(self.db.close)
        self.store = SessionStore(config=GatewayConfig(), sessions_dir=self.home/'sessions')
        self.store._db, self.store._persistence_beside = self.db, lambda pinned: pinned
        runner = SimpleNamespace(_draining=False, session_store=self.store)
        self.owner = SessionAuthority(runner, profile_id='default', instance_id='first',
            epoch=self.db.runtime.begin_epoch(instance_id='first'), persistence=self.db)
        runner.session_authority = self.owner
        self.sid = 'isolated-qq-conversation'
        seed_session(self.db, self.sid, 'qqbot')
        seed_messages(self.db, self.sid, {'role': 'user', 'content': 'preserved history'})

    def qq(self):
        source = SessionSource(platform=Platform('qqbot'), chat_id='isolated-chat', user_id='isolated-user', chat_type='dm')
        route = self.store._generate_session_key(source)
        self.db.routing.record_session_peer(self.sid, source='qqbot', session_key=route,
            chat_id=source.chat_id, user_id=source.user_id, chat_type='dm', origin_json=json.dumps(source.to_dict()))
        self.owner.name_lane(route, self.sid, source)
        return route

    def test_qq_web_qq_web_retains_identity_history_and_viewers(self):
        self.qq(); bind_api_session(self.owner, self.sid)
        receipt = self.db.bindings.api_binding(self.sid)
        live = self.owner.sessions[self.sid]; stream = live.event_stream
        qq_route = self.qq()
        bind_api_session(self.owner, self.sid)
        self.assertEqual(self.sid, restore_api_session(self.owner, self.sid).session_id)
        self.assertIs(live, self.owner.sessions[self.sid]); self.assertIs(stream, live.event_stream)
        row = self.db.sessions.get(self.sid)
        self.assertEqual('qqbot', row.source); self.assertEqual(receipt.route, row.session_key)
        self.assertEqual(receipt, self.db.bindings.api_binding(self.sid))
        self.assertEqual(1, len(self.db.messages.read_conversation(self.sid)))
        self.assertEqual(qq_route, self.qq())
        self.assertEqual('qqbot', self.owner.sessions[self.sid].source.platform.value)

    def test_running_and_queued_turns_are_not_rebound(self):
        for status in ['queued', 'started']:
            with self.subTest(status=status):
                bind_api_session(self.owner, self.sid); route = self.qq()
                record, _ = self.db.admissions.admit(epoch=self.owner.epoch, principal_id='isolated-owner',
                    session_id=self.sid, request_id=status, payload={'text': 'fixture'})
                claimed = self.db.admissions.claim(epoch=self.owner.epoch, session_id=self.sid) if status == 'started' else None
                with self.assertRaises(AuthorityRefusal) as error: bind_api_session(self.owner, self.sid)
                self.assertEqual('session_busy', error.exception.reason)
                self.assertEqual(route, self.db.sessions.get(self.sid).session_key)
                if claimed:
                    self.db.admissions.settle(epoch=self.owner.epoch, admission_id=claimed.admission_id,
                        generation=claimed.generation, outcome='completed')
                else:
                    self.db.admissions.cancel(epoch=self.owner.epoch, admission_id=record.admission_id)

    def test_declared_conversation_conflict_stays_rejected(self):
        bind_api_session(self.owner, self.sid, declared_key='declared-fixture')
        route = self.qq()
        with self.assertRaises(AuthorityRefusal): bind_api_session(self.owner, self.sid, declared_key='different-key')
        self.assertEqual(route, self.db.sessions.get(self.sid).session_key)

    def test_unknown_execution_is_not_rebound(self):
        bind_api_session(self.owner, self.sid); route = self.qq()
        self.db.admissions.admit(epoch=self.owner.epoch, principal_id='fixture', session_id=self.sid,
            request_id='unknown-fixture', payload={'text': 'fixture'})
        self.db.admissions.claim(epoch=self.owner.epoch, session_id=self.sid)
        self.owner.epoch = self.db.runtime.begin_epoch(instance_id='after-crash')
        self.db.admissions.recover(epoch=self.owner.epoch)
        with self.assertRaises(AuthorityRefusal) as error: bind_api_session(self.owner, self.sid)
        self.assertEqual('unknown_execution', error.exception.reason)
        self.assertEqual(route, self.db.sessions.get(self.sid).session_key)

    def test_mismatched_receipt_identity_is_not_repaired(self):
        bind_api_session(self.owner, self.sid); route = self.qq()
        key = 'gateway.api.binding.v1.' + self.sid
        original = json.loads(self.db.state_meta.get(key))
        for field, value in [('session_id', 'different-session'), ('profile_id', 'different-profile'), ('route', 'other-route')]:
            bad = {**original, field: value}; self.db.state_meta.set(key, json.dumps(bad))
            with self.assertRaises(AuthorityRefusal): bind_api_session(self.owner, self.sid)
            self.assertEqual(route, self.db.sessions.get(self.sid).session_key)
        self.db.state_meta.set(key, json.dumps(original))

    def test_already_bound_api_fifo_is_not_disturbed(self):
        bind_api_session(self.owner, self.sid)
        receipt = self.db.bindings.api_binding(self.sid)
        self.db.admissions.admit(epoch=self.owner.epoch, principal_id='api', session_id=self.sid,
            request_id='api-queued', payload={'text': 'fixture'})
        bind_api_session(self.owner, self.sid)
        self.assertEqual(receipt, self.db.bindings.api_binding(self.sid))

    def test_live_turn_lease_is_not_rebound(self):
        bind_api_session(self.owner, self.sid); route = self.qq()
        self.assertTrue(self.db.coordination.try_acquire_turn_lease(session_id=self.sid, holder='isolated-active-turn'))
        with self.assertRaises(AuthorityRefusal) as error: bind_api_session(self.owner, self.sid)
        self.assertEqual('session_busy', error.exception.reason)
        self.assertEqual(route, self.db.sessions.get(self.sid).session_key)


if __name__ == '__main__': unittest.main()
