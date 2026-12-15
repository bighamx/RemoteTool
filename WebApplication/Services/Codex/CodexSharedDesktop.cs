using System.Text.Json.Nodes;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

namespace RemoteTool.WebApi.Services.Codex;

internal static class CodexSharedDesktop
{
    internal static async Task<JsonObject> Request(CodexSharedEndpoint endpoint, string method, JsonObject parameters) {
        var id = parameters.S("conversationId");
        if (method.EndsWith("approval-decision") || method is "thread-follower-submit-user-input" or "thread-follower-permissions-request-approval-response") {
            var answer = parameters["response"] as JsonObject ?? Obj(("decision", parameters["decision"]));
            return await endpoint.Control("reply", Obj(("session_id", id), ("request_id", parameters.S("requestId")), ("answer", answer)));
        }
        await using var client = new CodexRpc(endpoint, _ => Task.CompletedTask);
        await client.Initialize();
        var info = await client.Call("thread/read", Obj(("threadId", id), ("includeTurns", false)));
        var resume = Obj(("threadId", id));
        if (info["thread"].S("modelProvider").Length > 0) resume["modelProvider"] = info["thread"].S("modelProvider");
        await client.Call("thread/resume", resume);
        JsonObject result;
        switch (method) {
            case "thread-follower-start-turn": {
                var request = parameters["turnStart"]?["request"]?.DeepClone().AsObject() ?? new(); request["threadId"] = id;
                result = await client.Call("turn/start", request); break;
            }
            case "thread-follower-steer-turn": {
                var page = await client.Call("thread/turns/list", Obj(("threadId", id), ("limit", 2), ("sortDirection", "desc"), ("itemsView", "omit")));
                var active = page.A("data").FirstOrDefault(turn => turn.S("status") == "inProgress");
                if (active == null) throw new CodexError("当前任务已结束，消息未投递，请刷新会话", 409, "run_stale", "rejected");
                result = await client.Call("turn/steer", Obj(("threadId", id), ("expectedTurnId", active.S("id")), ("input", parameters["input"]), ("clientUserMessageId", parameters["clientUserMessageId"]))); break;
            }
            case "thread-follower-compact-thread": result = await client.Call("thread/compact/start", Obj(("threadId", id))); break;
            case "thread-follower-interrupt-turn": result = await client.Call("turn/interrupt", Obj(("threadId", id), ("turnId", parameters["expectedTurnId"]))); break;
            default: throw new CodexError("共享 Codex 不支持此操作", 400, "shared_native_method", "rejected");
        }
        return Obj(("result", result));
    }
    internal static async IAsyncEnumerable<JsonObject> Follow(CodexSharedEndpoint endpoint, string id,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) {
        await using var client = new CodexRpc(endpoint, _ => Task.CompletedTask);
        await client.Initialize(ct);
        while (!ct.IsCancellationRequested) {
            var page = await client.Call("thread/turns/list", Obj(("threadId", id), ("limit", 2), ("itemsView", "full"), ("sortDirection", "desc")), ct);
            var turns = new JsonArray();
            foreach (var value in page.A("data").Reverse()) {
                var turn = value.DeepClone().AsObject(); turn["turnId"] = turn["id"]?.DeepClone();
                if (turn["startedAt"] != null) turn["turnStartedAtMs"] = turn.L("startedAt") * 1000;
                foreach (var item in turn.A("items")) item!["completed"] = item!["completedAtMs"] != null || item.S("status") is "completed" or "failed" or "interrupted";
                turns.Add(turn);
            }
            var pending = await endpoint.Control("pending?session=" + Uri.EscapeDataString(id), ct: ct);
            yield return Obj(("turns", turns), ("requests", pending.A("data")), ("latestTokenUsageInfo", pending["usage"]));
            await Task.Delay(500, ct);
        }
    }
}
