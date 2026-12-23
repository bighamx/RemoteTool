"""Message actions through Hermes SessionDB primitives; never edit its SQLite tables directly."""
import copy
import json
import re
import uuid
from contextlib import asynccontextmanager


class RewindRejected(ValueError):
    """Validation finished before sending a mutation."""


@asynccontextmanager
async def _existing_gateway(endpoint):
    # Use Hermes' ticket and RPC client, with websockets 14/15 compatibility.
    # Unlike the CLI's default connector this never starts a missing owner.
    import asyncio
    import inspect
    from websockets.asyncio.client import connect
    from hermes_cli.gateway_client import GatewayClient, gateway_ws_target, _session_ticket, GATEWAY_WS_PROTOCOL
    from hermes_cli.gateway_runtime import gateway_profile_home
    from hermes_constants import get_hermes_home
    ticket = await asyncio.to_thread(_session_ticket, gateway_profile_home(get_hermes_home()), endpoint)
    url, protocols = gateway_ws_target(endpoint, ticket)
    options = {"subprotocols": protocols, "open_timeout": 10, "max_size": 8 * 1024 * 1024}
    if "proxy" in inspect.signature(connect).parameters:
        options["proxy"] = None
    async with connect(url, **options) as socket:
        if socket.subprotocol != GATEWAY_WS_PROTOCOL:
            raise RuntimeError("Gateway protocol mismatch")
        async with GatewayClient(socket) as client:
            yield client


async def _gateway_rewind(client, body):
    """Use the owner's revision/generation-fenced mutation; never open a local writer."""
    session_id = str(body.get("session_id") or "")
    message_id = body.get("message_id")
    if not re.fullmatch(r"[a-zA-Z0-9_-]{1,160}", session_id):
        raise RewindRejected("Invalid session id")
    if isinstance(message_id, bool) or not isinstance(message_id, int) or message_id <= 0:
        raise RewindRejected("Invalid message id")
    snapshot = await client.rpc("session.resume", session_id=session_id, _timeout=15)
    if session_id not in (snapshot.get("session_id"), snapshot.get("stored_session_id")):
        raise RewindRejected("Session not found")
    rows = [row for row in snapshot.get("messages", []) if not row.get("archived")]
    target = next((row for row in rows if row.get("row_id") == message_id), None)
    if target is None:
        raise RewindRejected("Message is no longer active")
    latest = next((row for row in reversed(rows) if row.get("role") == "user"), {})
    if latest.get("row_id") != body.get("expected_latest_user_id"):
        raise RewindRejected("Conversation changed")
    try:
        preserve, _ = _native_rewind_target(target)
    except ValueError as error:
        raise RewindRejected("Message is not a user-originated turn") from error
    revision, generation = snapshot.get("revision"), snapshot.get("execution_generation")
    if any(isinstance(v, bool) or not isinstance(v, int) or v < 0 for v in (revision, generation)):
        raise RewindRejected("Missing native revision or generation")
    # One request, no retry after a timeout or connection loss. The native owner
    # checks this snapshot again inside the same transaction as the rewind.
    result = await client.rpc("session.mutate", session_id=snapshot["session_id"],
        request_id=uuid.uuid4().hex, expected_revision=revision, expected_generation=generation,
        operation="rewind", payload={"target_message_id": message_id,
                                    "preserve_compaction_handoff": preserve}, _timeout=15)
    if (result.get("session_id") != snapshot["session_id"] or result.get("operation") != "rewind"
            or isinstance(result.get("rewound_count"), bool)
            or not isinstance(result.get("rewound_count"), int)):
        raise RuntimeError("Native rewind receipt was not confirmed")
    return {"rewound": True, "rewound_count": result["rewound_count"]}



def _resolve_session_id(db, session_id):
    # Hermes 1.0.4 起 SessionDB 只保留插件指南列出的方法, resolve_resume_session_id 更名为 resolve_session_id。
    fn = getattr(db, "resolve_resume_session_id", None) or getattr(db, "resolve_session_id", None)
    return fn(session_id) if fn is not None else session_id

def gateway_rewind(body):
    import asyncio
    from hermes_cli.gateway_client import GatewayRPCError
    from hermes_cli.gateway_runtime import discover_gateway_endpoint
    from hermes_constants import get_hermes_home

    async def execute():
        discovery = await asyncio.to_thread(discover_gateway_endpoint, get_hermes_home())
        if discovery.state != "ready" or discovery.endpoint is None:
            return {"error": "Hermes 网关暂不可连接，请恢复网关后重试。", "delivery": "rejected"}
        # An explicit discovered endpoint never starts or restarts the gateway.
        async with _existing_gateway(discovery.endpoint) as client:
            try:
                return await _gateway_rewind(client, body)
            except GatewayRPCError as error:
                if str(error) in {"revision_conflict", "generation_conflict", "stale_revision", "stale_generation", "session_busy", "invalid_params", "not_found", "permission_denied", "profile_mismatch", "admission_conflict", "unknown_execution"}:
                    return {"error": "撤回未执行：会话状态已变化、仍在运行或消息已失效，请刷新后核对。", "delivery": "rejected"}
                raise
    try:
        return asyncio.run(execute())
    except RewindRejected:
        return {"error": "消息已变化、被压缩或不支持撤回，请刷新后选择当前用户消息。", "delivery": "rejected"}
    except Exception:
        # A transport failure can follow a committed mutation. Keep the draft and
        # report uncertainty; never classify this as rejection or repeat the write.
        return {"error": "撤回结果尚未确认，请核对会话历史后再发送；草稿已保留。", "delivery": "unknown"}

def _gateway_input_projection(message):
    """Normalize only the presentation tag on gateway-authored human input."""
    if message.get("role") != "user" or message.get("display_kind") != "internal_notification":
        return message
    metadata = message.get("display_metadata")
    if isinstance(metadata, str):
        try:
            metadata = json.loads(metadata)
        except (ValueError, TypeError):
            return message
    owner = metadata.get("gateway_input_owner") if isinstance(metadata, dict) else None
    if not isinstance(owner, str) or not owner.strip():
        return message
    projected = dict(message)
    projected.pop("display_kind", None)
    return projected

def _public_session(row):
    # Match the native API's client-safe session summary. Never return system prompts,
    # provider configuration or arbitrary stored fields to the mobile UI.
    keys = ("id", "title", "source", "model", "cwd", "started_at", "last_active", "message_count", "parent_session_id")
    result = {key: row.get(key) for key in keys if row.get(key) is not None}
    result["pinned"] = bool(row.get("pinned"))
    return result

def _native_rewind_target(target):
    try:
        from session_rules.turns import split_user_originated_turn, sanitize_context
    except ImportError:
        from agent.context_compressor import split_user_originated_turn
        from agent.memory_manager import sanitize_context
    handoff, live = split_user_originated_turn(_gateway_input_projection(target))
    if live is None:
        raise ValueError("Message is not a user-originated turn")
    content = live.get("content")
    if isinstance(content, str):
        content = sanitize_context(content).strip()
    return handoff is not None, content


def message_action(db, body):
    session_id = str(body.get("session_id") or "")
    session_id = _resolve_session_id(db, session_id)
    source = db.get_session(session_id)
    if not source:
        raise ValueError("Session not found")
    message_id = body.get("message_id")
    if isinstance(message_id, bool) or not isinstance(message_id, int) or message_id <= 0:
        raise ValueError("Invalid message id")
    # Capture the CAS boundary before reading the projected messages. A later append
    # must fail the native transaction, rather than joining a freshly captured boundary.
    active_ids = db.get_active_message_ids(session_id) if body.get("operation") == "rewind" else None
    messages = db.get_messages(session_id)
    index = next((i for i, row in enumerate(messages) if row.get("id") == message_id), None)
    if index is None:
        raise ValueError("Message is no longer active; refresh the conversation. Compacted history cannot be rewound by this API.")
    target = messages[index]
    if body.get("operation") == "rewind":
        if target.get("role") != "user":
            raise ValueError("Only user messages can be edited")
        latest_user = next((row for row in reversed(messages) if row.get("role") == "user"), {})
        if latest_user.get("id") != body.get("expected_latest_user_id"):
            raise ValueError("Conversation changed; refresh before editing")
        # Native transaction refuses live writers/compression, and rechecks the complete active
        # set and canonical target so concurrent appends cannot be silently discarded.
        preserve, content = _native_rewind_target(target)
        # Native rewind revalidates the original database row inside its guarded
        # transaction. Apply the identical projection there, on this DB instance
        # and for this call only; never change the stored presentation metadata.
        normalize_native = _gateway_input_projection(target) is not target
        sentinel = object()
        previous = getattr(db, "__dict__", {}).get("_split_rewind_target", sentinel)
        native_split = getattr(db, "_split_rewind_target", None)
        if normalize_native:
            if not callable(native_split):
                raise RuntimeError("Hermes rewind validation is unavailable")
            def split_target(row, expected, preserve_handoff):
                return native_split(_gateway_input_projection(row), expected, preserve_handoff)
            db._split_rewind_target = split_target
        try:
            result = db.rewind_to_message(session_id, message_id, preserve_compaction_handoff=preserve,
                expected_active_ids=active_ids, expected_target_content=content)
        finally:
            if normalize_native:
                if previous is sentinel:
                    del db._split_rewind_target
                else:
                    db._split_rewind_target = previous
        return {"rewound": True, "rewound_count": result["rewound_count"]}
    if body.get("operation") != "fork":
        raise ValueError("Unsupported message action")
    fork_id = str(body.get("fork_id") or "")
    # Web and mobile both fork with their own prefix; the id itself is a plain session id.
    if not re.fullmatch(r"(?:mobile|web)_fork_[a-f0-9]{32}", fork_id):
        raise ValueError("Invalid fork id")
    existing = db.get_session(fork_id)
    config = source.get("model_config") or {}
    if isinstance(config, str):
        config = json.loads(config)
    config = copy.deepcopy(config)
    config.update(_branched_from=session_id, _remotetool_branch_message=message_id)
    if existing:
        saved = existing.get("model_config") or {}
        if isinstance(saved, str):
            saved = json.loads(saved)
        if saved.get("_branched_from") != session_id or saved.get("_remotetool_branch_message") != message_id:
            raise ValueError("Fork id already belongs to another operation")
        child_rows = db.get_messages(fork_id)
        return {"session": _public_session(existing), "message_id_map": {str(old["id"]): str(new["id"]) for old, new in zip(messages[:index + 1], child_rows)}}
    history = copy.deepcopy(messages[:index + 1])
    # A branch ending at a narrated tool call must not leave unresolved tool calls.
    if history and history[-1].get("role") == "assistant":
        history[-1].pop("tool_calls", None)
    for row in history:
        for key in ("id", "_row_id", "message_uid", "session_id", "compacted", "active"):
            row.pop(key, None)
    db.create_session(fork_id, "api_server", model=source.get("model"),
        system_prompt=source.get("system_prompt"), parent_session_id=session_id,
        model_config=config, cwd=source.get("cwd"))
    try:
        db.replace_messages(fork_id, history)
        db.set_session_title(fork_id, (source.get("title") or "Hermes")[:130] + " · 分叉 " + fork_id[-6:])
    except Exception:
        db.delete_session(fork_id)
        raise
    child_rows = db.get_messages(fork_id)
    return {"session": _public_session(db.get_session(fork_id)), "message_id_map": {str(old["id"]): str(new["id"]) for old, new in zip(messages[:index + 1], child_rows)}}
