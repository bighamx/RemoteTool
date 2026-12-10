import copy
import asyncio
import io
import json
import sys
import types
import subprocess
from contextlib import asynccontextmanager
from types import SimpleNamespace
import importlib.util
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("actions", Path(__file__).parents[1] / "WebApplication/Tools/HermesManagement/hermes_message_actions.py")
actions = importlib.util.module_from_spec(spec)
spec.loader.exec_module(actions)


class FakeDB:
    def __init__(self):
        self.sessions = {"source": {"id": "source", "title": "Source", "model": "test", "cwd": "example", "model_config": {"custom": "keep"}}}
        self.rows = [{"id": 10, "role": "user", "content": "old"}, {"id": 11, "role": "assistant", "content": "answer"}, {"id": 12, "role": "user", "content": "later"}]
        self.rewind = None
    def get_session(self, sid): return copy.deepcopy(self.sessions.get(sid))
    def resolve_resume_session_id(self, sid): return sid
    def get_messages(self, sid): return copy.deepcopy(self.rows)
    def get_active_message_ids(self, sid): return [row["id"] for row in self.rows]
    def rewind_to_message(self, sid, mid, **kw): self.rewind = (sid, mid, kw); return {"rewound_count": 3}
    def create_session(self, sid, source, **kw): self.sessions[sid] = {"id": sid, **kw}
    def replace_messages(self, sid, rows): self.copied = rows
    def set_session_title(self, sid, title): self.sessions[sid]["title"] = title
    def delete_session(self, sid): self.sessions.pop(sid)


class ActionsTests(unittest.TestCase):
    def test_append_after_cas_snapshot_is_rejected_even_when_latest_user_is_unchanged(self):
        class RacingDB(FakeDB):
            def get_messages(self, sid):
                self.rows.append({"id": 13, "role": "assistant", "content": "new reply"})
                return super().get_messages(sid)
            def rewind_to_message(self, sid, mid, **kw):
                if kw["expected_active_ids"] != [row["id"] for row in self.rows]:
                    raise RuntimeError("active transcript changed")
                return super().rewind_to_message(sid, mid, **kw)
        db = RacingDB()
        with patch.object(actions, "_native_rewind_target", return_value=(False, "old")), self.assertRaises(RuntimeError):
            actions.message_action(db, {"session_id": "source", "operation": "rewind", "message_id": 10, "expected_latest_user_id": 12})
        self.assertIsNone(db.rewind)

    def test_rewind_uses_canonical_native_guarded_transaction(self):
        db = FakeDB()
        with patch.object(actions, "_native_rewind_target", return_value=(False, "old")):
            self.assertTrue(actions.message_action(db, {"session_id": "source", "operation": "rewind", "message_id": 10, "expected_latest_user_id": 12})["rewound"])
        self.assertEqual(db.rewind[2]["expected_active_ids"], [10, 11, 12])
        self.assertEqual(db.rewind[2]["expected_target_content"], "old")
        self.assertFalse(db.rewind[2]["preserve_compaction_handoff"])

    def test_composite_carrier_preserves_only_its_native_handoff_and_live_payload(self):
        db = FakeDB()
        with patch.object(actions, "_native_rewind_target", return_value=(True, "live prompt")):
            actions.message_action(db, {"session_id": "source", "operation": "rewind", "message_id": 10, "expected_latest_user_id": 12})
        self.assertTrue(db.rewind[2]["preserve_compaction_handoff"])
        self.assertEqual(db.rewind[2]["expected_target_content"], "live prompt")

    def test_changed_transcript_and_assistant_edit_never_rewind(self):
        for mid, expected in [(10, 10), (11, 12), (999, 12)]:
            db = FakeDB()
            with self.assertRaises(ValueError): actions.message_action(db, {"session_id": "source", "operation": "rewind", "message_id": mid, "expected_latest_user_id": expected})
            self.assertIsNone(db.rewind)

    def test_fork_keeps_only_prefix_and_does_not_modify_or_end_source(self):
        db = FakeDB(); original = copy.deepcopy(db.sessions["source"])
        body = {"session_id": "source", "operation": "fork", "message_id": 11, "fork_id": "mobile_fork_" + "a" * 32}
        result = actions.message_action(db, body)
        self.assertEqual([r["content"] for r in db.copied], ["old", "answer"])
        self.assertNotIn("id", db.copied[0])
        self.assertEqual(original, db.sessions["source"])
        self.assertEqual(db.sessions[result["session"]["id"]]["model_config"]["custom"], "keep")
        self.assertNotIn("model_config", result["session"])
        self.assertNotIn("system_prompt", result["session"])
        self.assertEqual(actions.message_action(db, body)["session"]["id"], result["session"]["id"])
        self.assertEqual(len(db.sessions), 2)

    def test_fork_accepts_the_web_prefix_as_well(self):
        db = FakeDB()
        web = {"session_id": "source", "operation": "fork", "message_id": 11, "fork_id": "web_fork_" + "b" * 32}
        self.assertEqual(actions.message_action(db, web)["session"]["id"], web["fork_id"])
        for bad in ("web_fork_" + "B" * 32, "fork_" + "b" * 32, "web_fork_" + "b" * 31):
            with self.assertRaises(ValueError):
                actions.message_action(db, {**web, "fork_id": bad})


class NativeActionsTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="remotetool-rewind-")
        self.addCleanup(self.temp.cleanup)
        environment = patch.dict(os.environ, {"HERMES_HOME": self.temp.name, "HERMES_DISABLE_LAZY_INSTALLS": "1"})
        environment.start()
        self.addCleanup(environment.stop)
        try:
            from hermes_state import SessionDB
        except ImportError as error:
            self.skipTest("Hermes runtime required: " + str(error))
        if not hasattr(SessionDB, "resolve_resume_session_id"):
            self.skipTest("Legacy writer removed; exercised by NativeGatewayActionsTests instead")
        self.db = SessionDB(db_path=Path(self.temp.name) / "state.db")
        self.addCleanup(self.db.close)
        self.db.create_session("source", "api_server")

    def request(self, mid):
        return {"session_id": "source", "operation": "rewind", "message_id": mid, "expected_latest_user_id": mid}

    def test_gateway_user_rewinds_through_both_native_guards_without_rewriting_tags(self):
        metadata = {"gateway_input_owner": "fixture-input-owner"}
        mid = self.db.append_message("source", "user", "real user request", display_kind="internal_notification", display_metadata=metadata)
        self.db.append_message("source", "assistant", "answer")
        self.assertTrue(actions.message_action(self.db, self.request(mid))["rewound"])
        self.assertEqual(self.db.get_active_message_ids("source"), [])
        archived = next(row for row in self.db.get_messages("source", include_inactive=True) if row["id"] == mid)
        self.assertEqual(archived["display_kind"], "internal_notification")
        self.assertEqual(archived["display_metadata"], metadata)
        self.assertNotIn("_split_rewind_target", self.db.__dict__)

    def test_synthetic_notifications_without_a_real_owner_never_rewind(self):
        for metadata in ({}, {"gateway_input_owner": ""}, {"gateway_input_owner": 123}, {"gateway_input_owner": "   "}):
            with self.subTest(metadata=metadata):
                mid = self.db.append_message("source", "user", "synthetic status", display_kind="internal_notification", display_metadata=metadata)
                before = self.db.get_active_message_ids("source")
                with self.assertRaises(ValueError):
                    actions.message_action(self.db, self.request(mid))
                self.assertEqual(self.db.get_active_message_ids("source"), before)

    def test_native_transaction_still_rejects_changed_active_set_and_restores_adapter(self):
        mid = self.db.append_message("source", "user", "real request", display_kind="internal_notification", display_metadata={"gateway_input_owner": "owner"})
        native_rewind = self.db.rewind_to_message
        def race(*args, **kwargs):
            self.db.append_message("source", "assistant", "concurrent answer")
            return native_rewind(*args, **kwargs)
        with patch.object(self.db, "rewind_to_message", side_effect=race), self.assertRaises(RuntimeError):
            actions.message_action(self.db, self.request(mid))
        self.assertEqual(len(self.db.get_active_message_ids("source")), 2)
        self.assertNotIn("_split_rewind_target", self.db.__dict__)

    def test_native_transaction_rechecks_owner_provenance_before_any_rewind(self):
        mid = self.db.append_message("source", "user", "real request", display_kind="internal_notification", display_metadata={"gateway_input_owner": "owner"})
        native_rewind = self.db.rewind_to_message
        def revoke_owner(*args, **kwargs):
            self.db._execute_write(lambda connection: connection.execute("UPDATE messages SET display_metadata='{}' WHERE id=?", (mid,)))
            return native_rewind(*args, **kwargs)
        with patch.object(self.db, "rewind_to_message", side_effect=revoke_owner), self.assertRaises(ValueError):
            actions.message_action(self.db, self.request(mid))
        self.assertEqual(self.db.get_active_message_ids("source"), [mid])
        self.assertNotIn("_split_rewind_target", self.db.__dict__)


class NativeGatewayActionsTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="remotetool-native-rewind-")
        self.addCleanup(self.temp.cleanup)
        environment = patch.dict(os.environ, {"HERMES_HOME": self.temp.name, "HERMES_DISABLE_LAZY_INSTALLS": "1"})
        environment.start(); self.addCleanup(environment.stop)
        try:
            from persistence_assembly import open_persistence, profile_scope
            from persistence.conversation.sessions import NewSession
            from persistence.conversation.messages import NewMessage
            from persistence.authority import runtime
        except ImportError as error:
            self.skipTest("Current Hermes runtime required: " + str(error))
        self.store = open_persistence(profile_scope(home=Path(self.temp.name)))
        self.addCleanup(self.store.close)
        self.runtime = runtime
        self.epoch = self.store.runtime.begin_epoch(instance_id="isolated-remotetool-test")
        self.store.sessions.create(NewSession(session_id="source", source="api_server"))
        self.first = int(self.store.messages.append("source", NewMessage(role="user", content="keep")))
        self.store.messages.append("source", NewMessage(role="assistant", content="keep reply"))
        self.target = int(self.store.messages.append("source", NewMessage(role="user", content="edit this")))
        self.store.messages.append("source", NewMessage(role="assistant", content="take back reply"))
        self.calls = []
        self.before_mutation = None
        owner = self

        class NativeClient:
            async def rpc(self, method, **params):
                owner.calls.append((method, params))
                if method == "session.resume":
                    row = owner.store.sessions.get("source")
                    rows = []
                    for message in owner.store.messages.read_transcript("source"):
                        item = message.as_wire_row(); item["row_id"] = item.pop("id")
                        rows.append(item)
                    return {"session_id": "source", "stored_session_id": "source", "messages": rows,
                            "revision": row.runtime_revision, "execution_generation": row.runtime_generation}
                if method != "session.mutate":
                    raise AssertionError("Unexpected RPC or input replay")
                if owner.before_mutation: owner.before_mutation()
                result = owner.store.runtime.mutate(owner.epoch, principal_id="fixture", session_id=params["session_id"],
                    request_id=params["request_id"], expected_revision=params["expected_revision"],
                    expected_generation=params["expected_generation"],
                    command=owner.runtime.parse_mutation(params["operation"], params["payload"]), owner=None)
                return result.result
        self.client = NativeClient()

    def request(self, **changes):
        return {"session_id": "source", "operation": "rewind", "message_id": self.target,
                "expected_latest_user_id": self.target, **changes}

    async def test_rewind_runs_current_native_transaction_with_revision_and_generation(self):
        result = await actions._gateway_rewind(self.client, self.request())
        self.assertTrue(result["rewound"])
        self.assertEqual(result["rewound_count"], 2)
        self.assertEqual([m.content for m in self.store.messages.read_transcript("source")], ["keep", "keep reply"])
        sent = self.calls[-1][1]
        self.assertEqual(sent["expected_revision"], 0)
        self.assertEqual(sent["expected_generation"], 0)
        self.assertEqual(sent["payload"]["target_message_id"], self.target)

    async def test_stale_latest_user_never_sends_mutation(self):
        with self.assertRaises(actions.RewindRejected):
            await actions._gateway_rewind(self.client, self.request(expected_latest_user_id=self.first))
        self.assertEqual(len(self.calls), 1)

    async def test_inactive_or_missing_row_never_mutates(self):
        with self.assertRaises(actions.RewindRejected):
            await actions._gateway_rewind(self.client, self.request(message_id=999999))
        self.assertEqual(len(self.calls), 1)

    async def test_native_revision_cas_refuses_concurrent_change(self):
        from persistence.core.errors import AuthorityRefusal
        def change():
            row = self.store.sessions.get("source")
            self.store.runtime.mutate(self.epoch, principal_id="other", session_id="source", request_id="rename",
                expected_revision=row.runtime_revision, command=self.runtime.Rename("changed"), owner=None)
        self.before_mutation = change
        with self.assertRaises(AuthorityRefusal):
            await actions._gateway_rewind(self.client, self.request())
        self.assertEqual(len(list(self.store.messages.read_transcript("source"))), 4)
        self.assertEqual(len([c for c in self.calls if c[0] == "session.mutate"]), 1)

    async def test_lost_receipt_does_not_retry_native_mutation(self):
        self.before_mutation = lambda: (_ for _ in ()).throw(TimeoutError("lost answer"))
        with self.assertRaises(TimeoutError):
            await actions._gateway_rewind(self.client, self.request())
        self.assertEqual(len([c for c in self.calls if c[0] == "session.mutate"]), 1)


class GatewayDeliveryTests(unittest.TestCase):
    def check(self, failure):
        try:
            import hermes_cli.gateway_runtime
            from hermes_cli.gateway_client import GatewayRPCError
        except ImportError as error:
            self.skipTest("Current gateway client required: " + str(error))
        calls = []
        class Client:
            async def rpc(self, method, **params):
                calls.append(method)
                if method == "session.resume":
                    return {"session_id": "source", "stored_session_id": "source", "revision": 8,
                            "execution_generation": 3, "messages": [{"role": "user", "row_id": 12, "content": "request"}]}
                if failure == "timeout": raise TimeoutError("answer lost")
                if failure == "conflict": raise GatewayRPCError("revision_conflict")
                if failure == "internal": raise GatewayRPCError("internal_error")
                return {"session_id": "source", "operation": "rewind", "rewound_count": 1}
        @asynccontextmanager
        async def connect(endpoint):
            yield Client()
        with patch.object(hermes_cli.gateway_runtime, "discover_gateway_endpoint",
                          return_value=SimpleNamespace(state="ready", endpoint=object())), \
             patch.object(actions, "_existing_gateway", connect), \
             patch.object(actions, "_native_rewind_target", return_value=(False, "request")):
            result = actions.gateway_rewind({"session_id": "source", "message_id": 12, "expected_latest_user_id": 12})
        self.assertEqual(calls, ["session.resume", "session.mutate"])
        return result

    def test_committed_receipt_confirms_rewind(self):
        self.assertTrue(self.check(None)["rewound"])

    def test_timeout_never_becomes_rejection_or_retry(self):
        self.assertEqual(self.check("timeout")["delivery"], "unknown")

    def test_native_conflict_is_definite_rejection(self):
        self.assertEqual(self.check("conflict")["delivery"], "rejected")

    def test_unknown_native_error_stays_uncertain(self):
        self.assertEqual(self.check("internal")["delivery"], "unknown")


class ManagementDispatchTests(unittest.TestCase):
    def test_private_file_handoff_works_without_stdin_or_inherited_home(self):
        try:
            import hermes_constants
        except ImportError as error:
            self.skipTest("Hermes runtime required: " + str(error))
        script = Path(__file__).parents[1] / "WebApplication/Tools/HermesManagement/hermes_management.py"
        with tempfile.TemporaryDirectory(prefix="remotetool-handoff-") as temp:
            folder = Path(temp)
            request = folder / "request.json"
            request.write_text(json.dumps({"source": str(Path(hermes_constants.__file__).parent),
                "home": str(folder / "isolated-profile"), "request": {"action": "message_action", "body": {
                    "operation": "rewind", "session_id": "fixture", "message_id": -1, "expected_latest_user_id": -1}}}), encoding="utf-8")
            child = subprocess.run([sys.executable, str(script), "--request-file", str(request)],
                stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=20)
            self.assertEqual(child.returncode, 0)
            result = json.loads((folder / "result.json").read_text(encoding="utf-8"))
            self.assertEqual(result["delivery"], "rejected")
            self.assertFalse((folder / "isolated-profile/state.db").exists())

    def test_current_runtime_never_opens_old_writer_and_preserves_delivery(self):
        bootstrap = types.ModuleType("hermes_bootstrap")
        bootstrap.__spec__ = importlib.util.spec_from_loader("hermes_bootstrap", loader=None)
        state = types.ModuleType("hermes_state")
        class RemovedWriter:
            def __init__(self): raise AssertionError("Modern rewind must never open SessionDB")
        state.SessionDB = RemovedWriter
        path = Path(__file__).parents[1] / "WebApplication/Tools/HermesManagement/hermes_management.py"
        spec = importlib.util.spec_from_file_location("management_fixture", path)
        management = importlib.util.module_from_spec(spec)
        with patch.dict(sys.modules, {"hermes_bootstrap": bootstrap, "hermes_state": state, "hermes_message_actions": actions}):
            spec.loader.exec_module(management)
            for result in ({"rewound": True, "rewound_count": 2},
                           {"error": "conflict", "delivery": "rejected"},
                           {"error": "lost receipt", "delivery": "unknown"}):
                output = io.StringIO()
                body = {"operation": "rewind", "session_id": "source", "message_id": 12, "expected_latest_user_id": 12}
                with patch.object(actions, "gateway_rewind", return_value=result) as invoke, \
                     patch.object(sys, "stdin", io.StringIO(json.dumps({"action": "message_action", "body": body}))), \
                     patch.object(sys, "stdout", output):
                    management.main()
                self.assertEqual(json.loads(output.getvalue()), result)
                invoke.assert_called_once_with(body)


if __name__ == "__main__": unittest.main()
