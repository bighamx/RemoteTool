using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SQLite;
using System.Text.RegularExpressions;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

namespace RemoteTool.WebApi.Services.Codex;

internal sealed partial class CodexAgent : IAsyncDisposable
{
    private readonly JsonObject settings;
    private readonly string configPath;
    private readonly string folder, home, journal;
    private readonly CodexAccountStore accounts;
    private readonly CodexDesktopSync desktopSync;
    private readonly CodexHandoff handoff;
    private readonly CodexTitleGenerator titles;
    private readonly CodexSessionPermissions sessionPermissions;
    private readonly AgentProviderPolicy providerAvailability = new("codex","default");
    private readonly object gate = new();
    private readonly CodexMaintenance maintenance = new();
    private readonly SemaphoreSlim settingsLock = new(1, 1);
    private JsonObject providers, runs;
    private CodexRpc rpc;
    private readonly Dictionary<string, CodexRpc> sessionRpcs = new();
    private readonly Dictionary<string, JsonObject> loaded = new();
    private readonly Dictionary<string, string> active = new();
    private readonly Dictionary<string, List<JsonObject>> events = new();
    private readonly Dictionary<string, string> itemTurns = new();
    // 卡死看门狗: 上游彻底不返回时, run 会永远停在 started, 界面一直“运行中”。
    private readonly Dictionary<string, string> upstreamErrors = new();   // 会话 -> 最近一次上游错误原文
    private readonly Dictionary<string, long> lastEvents = new();         // run -> 最近一次事件(ms)
    private Timer stallWatchdog;

    /// <summary>从 tokenUsage 里取上下文快照; 数值小到不可能是真实上下文(系统提示就有几 K)时返回 null。</summary>
    private static JsonObject? ContextFromUsage(JsonNode? usage) {
        var tokens = usage?["last"].L("totalTokens");
        return tokens >= 1000 ? Obj(("available", true), ("tokens", tokens), ("limit", usage?["modelContextWindow"]), ("estimated", false)) : null;
    }
    private sealed record ApprovalRequest(string Run, string Session, string NativeId, CodexRpc Origin, JsonObject Message);
    private readonly Dictionary<string, ApprovalRequest> approvals = new();
    private readonly HashSet<string> replyingApprovals = new();
    private CodexRpc loginRpc;
    private string loginFolder, loginName;
    private JsonObject login;
    private readonly Dictionary<string, JsonObject> workspaceUsage = new();
    private string runtimeWorkspace = "";
    private string sharedTransition = "";
    private string CurrentWorkspace() { try { return CodexAccountStore.Identity(accounts.CurrentAuth()).S("workspace_id"); } catch (CodexError) { return ""; } }
    private readonly HashSet<string> desktopAnnounced = new();
    private readonly Dictionary<string, JsonObject> sessionOverrides = new();
    private readonly HashSet<string> staleModelRuntimes = new();

    private async Task<JsonObject> SessionSelection(string id, bool prepare = false) {
        JsonObject saved;
        lock (gate) {
            saved = sessionOverrides.GetValueOrDefault(id)?.DeepClone().AsObject();
            // Do not change the advertised settings of an already accepted turn.
            if (active.TryGetValue(id, out var run) && runs[run].S("status") is "started" or "queued") return saved;
        }
        if (saved != null) {
            var config = await Config();
            var path = CodexPreviewRollout.LatestPath(home, id, "");
            var observed = CodexSessionModelSelection.Observe(saved, CodexRollout.LastSettings(home, path), ThreadProvider(id));
            var resolved = CodexSessionModelSelection.Reconcile(observed, config);
            if (saved.S("modelProvider") != resolved.S("modelProvider") && resolved.B("officialProvider"))
                resolved = CodexSessionModelSelection.Reconcile(observed, config, await rpc.Call("model/list", new()));
            lock (gate) {
                if (active.TryGetValue(id, out var running) && runs[running].S("status") is "started" or "queued")
                    return sessionOverrides.GetValueOrDefault(id)?.DeepClone().AsObject();
                // A concurrent settings save takes precedence over this read.
                if (sessionOverrides.GetValueOrDefault(id)?.ToJsonString() == saved.ToJsonString() && resolved.ToJsonString() != saved.ToJsonString()) {
                    if (CodexSessionModelSelection.RoutingChanged(saved, resolved)) staleModelRuntimes.Add(id);
                    sessionOverrides[id] = resolved; PersistModels();
                }
                saved = sessionOverrides.GetValueOrDefault(id)?.DeepClone().AsObject();
            }
        }
        bool stale; lock (gate) stale = prepare && staleModelRuntimes.Contains(id);
        if (stale) {
            if (await NativeQueueStillOwns(id)) throw new CodexError("此会话仍有原生队列任务，请等待队列结束后更新模型配置。", 409, "session_writer_busy", "rejected");
            await ReleaseSessionCore(id);
            lock (gate) staleModelRuntimes.Remove(id);
        }
        return saved;
    }

    private async Task ApplyRequestedSelection(string id, JsonObject body, CancellationToken ct) {
        if (!body.ContainsKey("model_settings")) { await SessionSelection(id, prepare: true); return; }
        if (body["model_settings"] is not JsonObject requested) throw new CodexError("模型配置格式无效");
        CodexSessionModelSelection.RequireCurrentRequest(requested, await Config());
        var sessionRuntimeModels = (await rpc.Call("model/list", new(), ct)).A("data");
        var currentConfig = await Config();
        var selection = CodexModelSettings.Validate(requested, await ProviderCatalog(requested.S("provider"), ct, id),
            requested.S("provider") == currentConfig.S("model_provider", "openai") ? sessionRuntimeModels : null);
        if (await NativeQueueStillOwns(id))
            throw new CodexError("此会话仍有原生队列任务，请等待队列结束后按当前模型配置发送；本次消息未写入。", 409, "session_writer_busy", "rejected");
        JsonObject current; lock (gate) loaded.TryGetValue(id, out current);
        var unpersisted = current != null && !File.Exists(current["thread"].S("path"));
        if (unpersisted && current.S("modelProvider") != selection.S("modelProvider"))
            throw new CodexError("新会话尚未落盘，请先在模型设置中确认 Provider 后发送；本次消息未写入。", 409, "model_settings_changed", "rejected");
        // The submitted UI snapshot is authoritative. Drop only our idle owner,
        // but retain a new thread's only in-memory copy until its first message.
        if (!unpersisted) await ReleaseSessionCore(id);
        selection["selectedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate) { sessionOverrides[id] = selection; staleModelRuntimes.Remove(id); PersistModels(); }
    }
    private readonly Dictionary<string, JsonObject> contexts = new();
    private sealed record HistorySnapshot(CodexHistoryFileStamp Stamp, JsonObject Payload, string Window);
    private readonly Dictionary<string, HistorySnapshot> messageSnapshots = new();
    private JsonObject CachedMessages(string session, string window) {
        HistorySnapshot cached;
        lock (gate) {
            if (active.ContainsKey(session) || !messageSnapshots.TryGetValue(session, out cached) || cached.Window != window) return null;
        }
        try {
            var path = CodexPreviewRollout.LatestPath(home, session, cached.Stamp.Path);
            if (cached.Stamp.SameVersion(CodexHistoryFileStamp.Capture(path)))
                return cached.Payload.DeepClone().AsObject();
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        lock (gate) if (messageSnapshots.GetValueOrDefault(session) == cached) messageSnapshots.Remove(session);
        return null;
    }
    private void CacheMessages(string session, JsonNode thread, JsonObject payload, CodexHistoryFileStamp? before, string window) {
        if (thread?["status"].S("type") == "active" || payload.ToJsonString().Length > 2_000_000) return;
        try {
            var path = RolloutPath(thread);
            var after = CodexHistoryFileStamp.Capture(path);
            if (before is not { } original || !original.SameVersion(after)) return;
            var snapshot = new HistorySnapshot(original, payload.DeepClone().AsObject(), window);
            lock (gate) {
                if (active.ContainsKey(session)) return;
                if (messageSnapshots.Count >= 16 && !messageSnapshots.ContainsKey(session)) messageSnapshots.Remove(messageSnapshots.Keys.First());
                messageSnapshots[session] = snapshot;
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
    private async Task ReleaseSession(string id) {
        await settingsLock.WaitAsync();
        try {
            lock (gate) if (active.ContainsKey(id)) return;
            if (await NativeQueueStillOwns(id)) return;
            lock (gate) if (active.ContainsKey(id)) return;
            await ReleaseSessionCore(id);
        } catch (Exception error) when (error is CodexError or IOException or InvalidOperationException or OperationCanceledException) { }
        finally { settingsLock.Release(); }
    }
    private async Task ReleaseAndNotify(string id) {
        await ReleaseSession(id);
        await NotifyDesktop(new[] { id }, true);
    }
    private async Task ReleaseSessionCore(string id) {
        CodexRpc owner;
        lock (gate) {
            sessionRpcs.Remove(id, out owner); loaded.Remove(id);
            foreach (var key in itemTurns.Keys.Where(key => key.StartsWith(id + "\n", StringComparison.Ordinal)).ToArray()) itemTurns.Remove(key);
        }
        // Unsubscribe keeps a runtime alive for 30 minutes. An owned, per-session
        // connection can be closed without interrupting any other conversation.
        if (owner != null) await owner.DisposeAsync();
    }
    private CodexRpc Runtime(string id) {
        lock (gate) return sessionRpcs.GetValueOrDefault(id) ?? throw new CodexError("原任务连接已释放，本次消息未写入，请刷新后重新发送。", 409, "run_stale");
    }
    /** 列表专用连接：thread/metadata|archive 的暂存机制会让写实例自己的列表查询短暂滞后，
        独立连接只读共享 state db，永远拿到已落库的最新值。 */
    private CodexRpc listRpc;
    private async Task<CodexRpc> EnsureListRpc() {
        if (listRpc?.Running == true) return listRpc;
        listRpc?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        var client = NewRuntime();
        await client.Initialize();
        listRpc = client;
        return client;
    }

    private sealed class ArchivedThreadRow {
        [SQLite.Column("id")] public string Id { get; set; }
        [SQLite.Column("title")] public string Title { get; set; }
        [SQLite.Column("cwd")] public string Cwd { get; set; }
        [SQLite.Column("project_id")] public string ProjectId { get; set; }
        [SQLite.Column("model")] public string Model { get; set; }
        [SQLite.Column("updated_at_ms")] public long UpdatedAtMs { get; set; }
    }

    private sealed class ArchivedFlagRow
    {
        [SQLite.Column("archived")] public int Archived { get; set; }
    }

    private sealed class ThreadProviderRow { [SQLite.Column("model_provider")] public string ModelProvider { get; set; } }

    /** 会话记录里的 provider。Codex 的 thread/resume 比对的是「运行时自身 model_provider」与这条记录，
        不一致就拒绝装载（This chat uses X, but your current provider is Y），且不看请求参数。
        读不到或库不可用时返回空，调用方回退到当前默认 provider。 */
    private string ThreadProvider(string session) {
        try {
            var dbPath = Path.Combine(home, "state_5.sqlite");
            if (!File.Exists(dbPath)) return "";
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(dbPath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            return db.Query<ThreadProviderRow>("SELECT model_provider FROM threads WHERE id=?", session).FirstOrDefault()?.ModelProvider ?? "";
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) {
            return "";
        }
    }

    /** 定时消息投递前的归档检查：直读 state db，失败时按未归档处理（避免误取消）。 */
    private JsonObject ArchivedState(string session) {
        if (!System.Text.RegularExpressions.Regex.IsMatch(session, "^[a-zA-Z0-9_-]{1,160}$")) throw new CodexError("无效会话标识");
        try {
            var dbPath = Path.Combine(home, "state_5.sqlite");
            if (!File.Exists(dbPath)) return Obj(("archived", false), ("known", false));
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(dbPath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            var row = db.Query<ArchivedFlagRow>("SELECT archived FROM threads WHERE id=?", session).FirstOrDefault();
            return Obj(("archived", row?.Archived == 1), ("known", row != null));
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) {
            return Obj(("archived", false), ("known", false));
        }
    }

    /** 已存档会话：官方 {"archived": true} 列表查询对刚存档的会话有物化滞后，
        直读同一 state db（只读）即时且与桌面端同源。 */
    private JsonArray ArchivedSessionRows(JsonArray projects) {
        var rows = new JsonArray();
        try {
            var dbPath = Path.Combine(home, "state_5.sqlite");
            if (!File.Exists(dbPath)) return rows;
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(dbPath, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            var projectNameById = projects.ToDictionary(project => project.S("id"), project => project.S("name"));
            foreach (var row in db.Query<ArchivedThreadRow>(
                "SELECT id, COALESCE(NULLIF(name,''), title) AS title, cwd, project_id, model, updated_at_ms FROM threads WHERE archived=1 ORDER BY updated_at_ms DESC LIMIT 100")) {
                var cwd = row.Cwd ?? "";
                var groupName = null as string;
                if (!string.IsNullOrEmpty(row.ProjectId) && projectNameById.TryGetValue(row.ProjectId, out var byProject)) groupName = byProject;
                else {
                    var (fromCwd, _) = CodexProjects.GroupName(cwd, projects);
                    groupName = fromCwd;
                }
                var node = Obj(("id", row.Id), ("title", string.IsNullOrEmpty(row.Title) ? "未命名会话" : row.Title),
                    ("cwd", cwd), ("model", row.Model ?? ""), ("archived", true),
                    ("last_active", row.UpdatedAtMs), ("source", "codex"));
                if (!string.IsNullOrEmpty(row.ProjectId)) node["project_id"] = row.ProjectId;
                if (!string.IsNullOrEmpty(groupName)) node["group_name"] = groupName;
                rows.Add(node);
            }
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) { }
        return rows;
    }

    private CodexRpc NewRuntime(string catalog = null, JsonObject metadata = null, string provider = null) {
        var environment = new Dictionary<string, string>();
        foreach (var entry in providers) if (entry.Value.S("api_key").Length > 0) environment["CHUCKIE_CODEX_" + entry.Key.ToUpperInvariant() + "_KEY"] = entry.Value.S("api_key");
        CodexRpc client = null;
        var overrides = new List<string> { "cli_auth_credentials_store=\"file\"" };
        // codex 用运行时自身的 model_provider 与会话归属比对; 每个会话的运行时按目标 Provider 启动,
        // 否则切到非全局默认 Provider 的会话会被 “This chat uses X, but your current provider is Y” 挡下。
        if (provider is { Length: > 0 }) overrides.Add("model_provider=" + JsonValue.Create(provider)!.ToJsonString());
        if (catalog != null) {
            overrides.Add("model_catalog_json=" + JsonValue.Create(catalog.Replace('\\', '/'))!.ToJsonString());
            var context = new JsonObject(); CodexRuntimeCatalog.ApplyContext(context, metadata);
            foreach (var field in context) overrides.Add(field.Key + "=" + field.Value!.ToJsonString());
        }
        var shared = CodexSharedEndpoint.Find(home);
        client = shared != null
            ? new CodexRpc(shared, message => Notification(message, client), overrides.ToArray())
            : new CodexRpc(settings.S("executable"), home, environment, message => Notification(message, client), overrides.ToArray());
        return client;
    }
    private async Task<CodexRpc> CreateRuntime(JsonObject selection = null) {
        var config = await Config();
        selection ??= Obj(("model", config.S("model")), ("modelProvider", config.S("model_provider", "openai")));
        var provider = selection.S("modelProvider"); var model = selection.S("model");
        if (CodexProviderModels.IsOfficial(provider, config["model_providers"]?[provider]) || model.Length == 0) return NewRuntime(provider: provider);
        var metadata = selection["modelMetadata"] as JsonObject;
        if (CodexRuntimeCatalog.Window(metadata) == 0) {
            var catalog = await ProviderCatalog(provider);
            metadata = catalog.A("data").FirstOrDefault(m => m.S("model", m.S("id")) == model) as JsonObject;
            if (CodexRuntimeCatalog.Window(metadata) > 0) selection["modelMetadata"] = metadata.DeepClone();
        }
        var path = CodexRuntimeCatalog.Write(folder, provider, model, metadata);
        return NewRuntime(path, metadata, provider);
    }
    private async Task<CodexRpc> EnsureRuntime(string id, JsonObject selection = null) {
        var inherited = selection == null;
        if (inherited) selection = await SessionSelection(id, prepare: true);
        if (selection == null) {
            // 旧会话可能由别的 provider 创建（例如官方 openai），而全局默认已换成 custom；
            // 运行时若仍按全局默认启动，thread/resume 会被 provider 归属校验直接拒绝。
            var recorded = ThreadProvider(id);
            var config = recorded.Length == 0 ? null : await Config();
            if (recorded.Length > 0 && (recorded == "openai" || config?["model_providers"]?[recorded] != null))
                selection = Obj(("modelProvider", recorded));
        }
        CodexRpc client; lock (gate) sessionRpcs.TryGetValue(id, out client);
        if (client?.Running == true) return client;
        if (client != null) await ReleaseSessionCore(id);
        client = await CreateRuntime(selection);
        try {
            await client.Initialize();
            lock (gate) {
                sessionRpcs[id] = client;
                if (inherited && selection?["modelMetadata"] is JsonObject metadata &&
                    sessionOverrides.TryGetValue(id, out var saved) && saved.S("model") == selection.S("model") && saved.S("modelProvider") == selection.S("modelProvider")) {
                    saved["modelMetadata"] = metadata.DeepClone(); PersistModels();
                }
            }
            return client;
        }
        catch { await client.DisposeAsync(); throw; }
    }
    private async Task<JsonObject> ReadThread(string id, bool turns, CancellationToken ct = default) {
        CodexRpc reader; lock (gate) sessionRpcs.TryGetValue(id, out reader);
        // Metadata is persisted and can be read through the independent connection.
        // Polling the inference owner's RPC can wait behind the active turn.
        var client = turns && reader?.Running == true ? reader : rpc;
        // 读路径加硬上限：正常 thread/read 亚秒级；该会话的专用连接可能卡死（进程活着但不响应），
        // 没有上限时每个请求都干等 60s 全局超时，且卡死的连接永远不被丢弃、后续请求继续排队。
        // includeTurns:true 另有官方坑：会话被其他客户端装载（桌面端正开着，写锁被持）时它会等 ~25s
        // 再返回 0 条 turns（实测）——所以 turns 读取 5s 快速失败，走 thread/turns/list 分页回退。
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(turns ? 5 : 20));
        // app-server 按连接串行处理且不支持取消：includeTurns:true 遇写锁要等 ~25s，被放弃的操作
        // 仍占着队列、把共享主连接上其他会话的请求全部堵死。锁被持有时直接走分页回退，绝不碰主连接。
        if (turns && WriterLockHeld(id)) return await ReadThreadTurnsPaged(id, ct);
        try {
            return await client.Call("thread/read", Obj(("threadId", id), ("includeTurns", turns)), readTimeout.Token);
        } catch (CodexError error) when (error.Status == 504 && turns) {
            return await ReadThreadTurnsPaged(id, ct);
        } catch (OperationCanceledException) when (turns && !ct.IsCancellationRequested) {
            // WaitAsync 在令牌取消时抛 TaskCanceledException（不是 TimeoutException），同样走分页回退。
            return await ReadThreadTurnsPaged(id, ct);
        } catch (CodexError error) when (error.Status == 504 && !ReferenceEquals(client, rpc)) {
            // 会话专用连接超时：丢弃重建（下个请求走主连接），而不是让该会话永久排队。
            lock (gate) if (sessionRpcs.TryGetValue(id, out var stuck) && ReferenceEquals(stuck, reader)) sessionRpcs.Remove(id);
            _ = Task.Run(async () => { try { await reader!.DisposeAsync(); } catch { /* 已死连接，尽力释放 */ } });
            return await rpc.Call("thread/read", Obj(("threadId", id), ("includeTurns", turns)), ct);
        }
        catch (CodexError error) when (error.Message.Contains("thread not loaded", StringComparison.OrdinalIgnoreCase)) {
            // app-server 重启或更换 CODEX_HOME 后线程不在内存：thread/resume 会从 rollout 重新装载。
            try {
                // 用该会话自己的运行时装载：它按会话记录的 provider 启动，避免归属校验拒绝。
                var owner = await EnsureRuntime(id);
                await owner.Call("thread/resume", Obj(("threadId", id)), readTimeout.Token);
                return await owner.Call("thread/read", Obj(("threadId", id), ("includeTurns", turns)), readTimeout.Token);
            } catch (CodexError resumeError) when (resumeError.Message.Contains("but your current provider is", StringComparison.OrdinalIgnoreCase)) {
                // 运行时 provider 与会话记录不一致时 Codex 直接拒绝装载，读路径借此给出可判别错误。
                throw new CodexError("该会话记录的服务商与当前 Codex 配置不一致，无法装载；请在 Codex 里把默认服务商切回该会话记录的那个，或新建会话。原始信息：" + resumeError.Message, 409, "provider_mismatch");
            } catch (CodexError resumeError) when (resumeError.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)) {
                // 线程被别的客户端装载中（典型：桌面端正开着该会话，实测跨进程独占锁）：
                // 官方行为是立即报错不是阻塞，映射成可判别的 409，读数据走 thread/read 的回退即可。
                throw new CodexError("该会话正被其他客户端占用（如桌面端已打开），暂无法装载；稍后重试", 409, "session_busy");
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                throw new CodexError("读取会话超时，请稍后重试", 504);
            } catch (CodexError resumeError) when (
                resumeError.Message.Contains("thread not loaded", StringComparison.OrdinalIgnoreCase) ||
                resumeError.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                resumeError.Message.Contains("no rollout", StringComparison.OrdinalIgnoreCase) ||
                resumeError.Message.Contains("No such thread", StringComparison.OrdinalIgnoreCase)) {
                // rollout 也不存在（其他设备创建/已被清理）：给可判别的错误码，客户端据此退出失效会话
                throw new CodexError("该会话在本机已无记录（可能来自其他设备或已被清理），无法打开；请选择其他会话", 404, "thread_missing");
            }
        }
    }
    private bool WriterLockHeld(string id) => File.Exists(Path.Combine(home, "thread-writer-locks", id + ".lock"));

    /// 被其他客户端持锁（桌面端开着）时的 turns 读取：thread/turns/list 读分页历史存储，
    /// 不受写锁影响（实测 0.2s/页）。默认新→旧返回，翻完 nextCursor 后倒序成 thread.read 的时间序。
    private async Task<JsonObject> ReadThreadTurnsPaged(string id, CancellationToken ct, CodexHistoryWindow window = null, string targetTurn = null) {
        var thread = (await rpc.Call("thread/read", Obj(("threadId", id), ("includeTurns", false)), ct))["thread"]!;
        var turns = new JsonArray();
        var cursor = "";
        for (var page = 0; page < 500; page++) {
            var request = CodexHistoryWindow.Request(id, cursor);
            var result = await rpc.Call("thread/turns/list", request, ct);
            cursor = result.S("nextCursor");
            var pageTurns = result.A("data"); var included = 0;
            foreach (var turn in pageTurns) {
                turns.Add(turn.DeepClone()); included++; window?.Add(turn);
                if (window?.Done == true) break;
            }
            if (window?.Done == true) {
                thread["history_partial"] = cursor.Length > 0 || included < pageTurns.Count;
                break;
            }
            if (!string.IsNullOrEmpty(targetTurn) && pageTurns.Any(turn => turn.S("id") == targetTurn)) break;
            if (cursor.Length == 0) break;
        }
        var ordered = new JsonArray();
        for (var i = turns.Count - 1; i >= 0; i--) ordered.Add(turns[i]?.DeepClone());
        thread["turns"] = ordered;
        return Obj(("thread", thread));
    }

    private async Task<JsonObject> ResumeSessionRequest(string id, bool applySelection = true) {
        var request = Obj(("threadId", id));
        var thread = (await ReadThread(id, false))["thread"]!;
        if (thread.S("projectId").Length > 0) {
            var project = (await rpc.Call("project/read", Obj(("projectId", thread.S("projectId")))))["project"]!;
            request["runtimeWorkspaceRoots"] = new JsonArray(project.A("roots").Select(root => (JsonNode)JsonValue.Create(root.S("path"))).ToArray());
        }
        if (applySelection && await SessionSelection(id) is { } selected) CodexModelSettings.ApplyResume(request, selected);
        sessionPermissions.ApplyResume(id, request);
        // This CLI restores dynamic tools from rollout metadata; resume has no dynamicTools field.
        return request;
    }
    private async Task NotifyDesktop(IEnumerable<string> ids, bool force = false) {
        string[] pending;
        lock (gate) pending = ids.Where(id => force || !desktopAnnounced.Contains(id)).Distinct().ToArray();
        if (pending.Length > 0 && await desktopSync.NotifyAvailable(pending)) lock (gate) foreach (var id in pending) desktopAnnounced.Add(id);
    }

    private async Task<JsonObject> WorkspaceUsage(string id, bool refresh, CancellationToken ct) {
        JsonObject auth; string fingerprint;
        await settingsLock.WaitAsync(ct);
        try {
            auth = accounts.WorkspaceAuth(id).DeepClone().AsObject();
            fingerprint = Hash(auth.ToJsonString());
            if (!refresh && workspaceUsage.TryGetValue(id, out var cached) && cached.S("auth_fingerprint") == fingerprint && cached.L("checked_at") > DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30) { var copy = cached.DeepClone().AsObject(); copy.Remove("auth_fingerprint"); return copy; }
        } finally { settingsLock.Release(); }
        // The network probe does not hold the global mutation lock. Sending a chat
        // cannot wait behind a slow, read-only usage request.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try {
            var probe = await CodexWorkspaceUsage.Read(settings.S("executable"), folder, auth, timeout.Token);
            await settingsLock.WaitAsync(ct);
            try {
                if (Hash(accounts.WorkspaceAuth(id).ToJsonString()) != fingerprint)
                    return Obj(("workspace_id", id), ("available", false), ("error", "账号已变化，请刷新用量"));
                accounts.RecoverWorkspaceAuth(id, auth, probe.Auth);
                var result = Obj(("workspace_id", id), ("chatgpt_account_id", CodexAccountStore.Identity(probe.Auth).S("workspace_id")),
                    ("available", true), ("usage", probe.Usage), ("checked_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                var cachedResult = result.DeepClone().AsObject(); cachedResult["auth_fingerprint"] = Hash(accounts.WorkspaceAuth(id).ToJsonString());
                workspaceUsage[id] = cachedResult;
                return result;
            } finally { settingsLock.Release(); }
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            return Obj(("workspace_id", id), ("available", false), ("error", "查询超时，请重试"));
        } catch (Exception error) when (error is CodexError or IOException or HttpRequestException) {
            return Obj(("workspace_id", id), ("available", false), ("error", error is CodexError known ? known.Message : "暂时无法读取用量，请刷新重试"));
        }
    }
    private async Task<JsonObject> WorkspaceResetCredits(string id, CancellationToken ct) {
        JsonObject auth; string fingerprint;
        await settingsLock.WaitAsync(ct);
        try {
            auth = accounts.WorkspaceAuth(id).DeepClone().AsObject(); fingerprint = Hash(auth.ToJsonString());
        } finally { settingsLock.Release(); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try {
            var probe = await CodexWorkspaceUsage.ReadResetCredits(settings.S("executable"), folder, auth, timeout.Token);
            await settingsLock.WaitAsync(ct);
            try {
                if (Hash(accounts.WorkspaceAuth(id).ToJsonString()) != fingerprint) throw new CodexError("账号已变化，请重新查询", 409);
                accounts.RecoverWorkspaceAuth(id, auth, probe.Auth);
                return Obj(("workspace_id", id), ("chatgpt_account_id", CodexAccountStore.Identity(probe.Auth).S("workspace_id")),
                    ("available", true), ("usage", probe.Usage), ("checked_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            } finally { settingsLock.Release(); }
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw new CodexError("额度重置查询超时，请重试", 504);
        }
    }
    private async Task<JsonObject> ConsumeWorkspaceResetCredit(string id, string creditId, bool useNextAvailable, string idempotencyKey, CancellationToken ct) {
        if (!Regex.IsMatch(idempotencyKey ?? "", "^[a-zA-Z0-9_-]{16,120}$"))
            throw new CodexError("额度重置需要唯一请求标识", 400);
        await settingsLock.WaitAsync(ct);
        try {
            var auth = accounts.WorkspaceAuth(id);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(35));
            try {
                var probe = await CodexWorkspaceUsage.ConsumeResetCredit(settings.S("executable"), folder, auth, creditId, useNextAvailable, idempotencyKey, timeout.Token);
                accounts.RecoverWorkspaceAuth(id, auth, probe.Auth);
                var usage = probe.Result["usage"]?.DeepClone() as JsonObject ?? new JsonObject();
                var cached = Obj(("workspace_id", id), ("chatgpt_account_id", CodexAccountStore.Identity(probe.Auth).S("workspace_id")),
                    ("available", true), ("usage", usage.DeepClone()), ("checked_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                    ("auth_fingerprint", Hash(accounts.WorkspaceAuth(id).ToJsonString())));
                workspaceUsage[id] = cached;
                return Obj(("workspace_id", id), ("chatgpt_account_id", CodexAccountStore.Identity(probe.Auth).S("workspace_id")),
                    ("available", true), ("outcome", probe.Result["outcome"]), ("usage", usage), ("checked_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                throw new CodexError("额度重置操作超时；请先刷新状态，系统不会自动重试", 504);
            }
        } finally { settingsLock.Release(); }
    }

    private readonly CodexSessionPins sessionPins;
    private readonly CodexSessionMoves sessionMoves;
    private DateTime lastDesktopSyncAttempt = DateTime.MinValue;
    private CodexAgent(string config) {
        configPath = config;
        settings = Read(config); folder = settings.S("state_folder", Path.GetDirectoryName(config)!); home = settings.S("home");
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home))
            throw new InvalidOperationException("Codex bridge home must be a non-empty absolute path; regenerate connection.json through the web service.");
        CodexCatalogMaintenance.Cleanup(folder, DateTime.UtcNow);
        desktopSync = new CodexDesktopSync(home);
        sessionPins = new CodexSessionPins(Path.Combine(home, "remotetool-session-pins.json"));
        sessionMoves = new CodexSessionMoves(Path.Combine(home, "remotetool-session-moved.json"));
        titles = new CodexTitleGenerator(Path.GetDirectoryName(config)!);
        journal = Path.Combine(folder, "runs.json");
        sessionPermissions = new CodexSessionPermissions(Path.Combine(folder, "session-permissions.json"));
        providers = Read(Path.Combine(folder, "providers.json")); runs = Read(journal);
        handoff = new CodexHandoff(settings["handoff"], settings.S("token"), (id, state) => {
            lock (gate) {
                var merged = runs[id]?.DeepClone() as JsonObject ?? new JsonObject();
                foreach (var field in state) merged[field.Key] = field.Value?.DeepClone();
                runs[id] = merged; Persist();
            }
        });
        // An IIS recycle loses the RPC subscription and desktop follow task. A persisted
        // "started" run cannot still be observed by this process; do not advertise it forever.
        var recovered = false;
        foreach (var entry in runs) if (entry.Value is JsonObject state)
            recovered |= CodexRunRecovery.Recover(state, tracked: false);
        if (recovered) Persist();
        foreach (var entry in Read(Path.Combine(folder, "model-selections.json")))
            if (entry.Value is JsonObject selection) sessionOverrides[entry.Key] = selection.DeepClone().AsObject();
        var accountStore = settings.S("account_store");
        if (string.IsNullOrWhiteSpace(accountStore)) accountStore = Path.Combine(Path.GetDirectoryName(home) ?? home, ".codex-switch");
        accounts = new CodexAccountStore(home, accountStore);
        warmup = new CodexWarmup(folder, new CodexWarmupRuntime(accounts, settings.S("executable"), folder));
        stallWatchdog = new Timer(_ => ReapStalledRuns(), null, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(45));
    }

    /// <summary>上游事件里的错误原文：params.message / params.error.message 都试，取到最后一行。</summary>
    private static string UpstreamErrorText(JsonObject p) {
        var text = p.S("message");
        if (text.Length == 0) text = p["error"] is JsonObject detail ? detail.S("message") : p.S("error");
        if (text.Length == 0) return "";
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
        return line.Length > 1200 ? line[..1200] : line;
    }

    /// <summary>结束长时间没有任何上游事件的 run：有错误原文就原样展示，没有就给一条可复核的说明。</summary>
    private void ReapStalledRuns() {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ended = new List<(string Session, string Run, string Message, bool Recorded)>();
        lock (gate) {
            foreach (var entry in active.ToArray()) {
                if (runs[entry.Value] is not JsonObject run) continue;
                if (run.S("status") != "started") continue;
                var last = lastEvents.GetValueOrDefault(entry.Value, run.L("started_at_ms"));
                if (last <= 0) last = now;
                var recorded = upstreamErrors.GetValueOrDefault(entry.Key) ?? "";
                var limit = recorded.Length > 0 ? 5 * 60_000L : 15 * 60_000L;
                if (now - last < limit) continue;
                var minutes = (now - last) / 60_000;
                run["status"] = "failed";
                run["error"] = recorded.Length > 0 ? recorded
                    : $"上游 {minutes} 分钟没有任何响应，已标记失败；可在会话里重新发起（本轮没有收到任何模型输出）。";
                run.Remove("approval");
                active.Remove(entry.Key); lastEvents.Remove(entry.Value); upstreamErrors.Remove(entry.Key);
                ended.Add((entry.Key, entry.Value, run.S("error"), recorded.Length > 0));
            }
            if (ended.Count > 0) Persist();
        }
        foreach (var item in ended) {
            try { Emit(item.Run, "run.failed"); } catch (Exception) { }
            _ = InterruptStalled(item.Session, item.Run);
        }
    }

    /// <summary>看门狗收尾后尽力中断上游那一轮，避免它自己再恢复写历史。</summary>
    private async Task InterruptStalled(string session, string run) {
        string turn; lock (gate) turn = runs[run]?.S("turn_id") ?? "";
        if (turn.Length == 0) return;
        try { await Runtime(session).Call("turn/interrupt", Obj(("threadId", session), ("turnId", turn))); }
        catch (Exception error) when (error is CodexError or IOException or InvalidOperationException) { }
    }
    private async Task Launch() {
        var executable = CodexExecutable.Resolve(settings.S("executable"), home);
        if (executable != settings.S("executable")) {
            settings["executable"] = executable;
            Atomic(configPath, settings);
        }
        var environment = new Dictionary<string, string>();
        foreach (var entry in providers) if (entry.Value.S("api_key").Length > 0) environment["CHUCKIE_CODEX_" + entry.Key.ToUpperInvariant() + "_KEY"] = entry.Value.S("api_key");
        runtimeWorkspace = CurrentWorkspace();
        var shared = CodexSharedEndpoint.Find(home);
        if (shared != null && sharedTransition.Length > 0) shared = shared with { Transition = sharedTransition };
        if (shared != null) shared = await shared.Refresh();
        rpc = shared != null ? new CodexRpc(shared, message => Notification(message))
            : new CodexRpc(settings.S("executable"), home, environment, message => Notification(message), "cli_auth_credentials_store=\"file\"");
        try { await rpc.Initialize(); } catch { await rpc.DisposeAsync(); rpc = null; throw; }
        loaded.Clear(); workspaceUsage.Clear();
        lock (gate) { officialCatalogCache = null; officialCatalogFailure = null; officialCatalogCacheAt = 0; }
        launchedConfigStamp = ConfigStamp();
    }
    /** config.toml 的指纹：cc-switch 等外部工具切换 provider 后，桥接必须重读配置。 */
    private string ConfigStamp() {
        var path = Path.Combine(home, "config.toml");
        if (!File.Exists(path)) return "";
        var info = new FileInfo(path);
        return info.LastWriteTimeUtc.Ticks + ":" + info.Length;
    }

    private async Task ReloadAfterExternalConfigChange() {
        var stamp = ConfigStamp();
        if (launchedConfigStamp == null || stamp == launchedConfigStamp) return;
        lock (gate) if (active.Count > 0) return; // 有任务在跑：本轮不动，结束后生效。
        await settingsLock.WaitAsync();
        try {
            if (ConfigStamp() == launchedConfigStamp) return;
            lock (gate) if (active.Count > 0) return;
            if (await QueuedWorkBlocksToolRefresh()) return;
            if (rpc != null) await rpc.DisposeAsync();
            foreach (var session in sessionRpcs.Keys.ToArray()) await ReleaseSessionCore(session);
            await Launch();
        } finally { settingsLock.Release(); }
    }

    private async Task EnsureConnection() {
        await ReloadAfterExternalConfigChange();
        if (rpc?.Ready == true && runtimeWorkspace == CurrentWorkspace() && rpc.ToolsAvailable) return;
        await settingsLock.WaitAsync();
        try {
            if (rpc?.Ready == true && runtimeWorkspace == CurrentWorkspace()) {
                if (rpc.ToolsAvailable) return;
                // Keep progress, interrupts and approvals usable during an update. Never
                // terminate an accepted turn or native queued submission to refresh tools.
                lock (gate) if (active.Count > 0) return;
                if (await QueuedWorkBlocksToolRefresh()) return;
                // Resolve before closing readers, so a partial update can be retried safely.
                CodexExecutable.Resolve(settings.S("executable"), home);
            }
            lock (gate) if (rpc?.Running == true && active.Count > 0) throw new CodexError("电脑登录身份已切换，请先停止原工作空间的手机任务，再恢复连接", 409);
            lock (gate) {
                foreach (var run in active.Values) {
                    runs[run]!["status"] = "acceptance_unknown";
                    runs[run]!["error"] = "连接中断，请查看会话历史核对原任务；不会自动重发";
                }
                active.Clear(); approvals.Clear(); Persist();
            }
            if (rpc != null) await rpc.DisposeAsync();
            foreach (var id in sessionRpcs.Keys.ToArray()) await ReleaseSessionCore(id);
            await Launch();
        } finally { settingsLock.Release(); }
    }
    private void Persist() { lock (gate) Atomic(journal, runs); }
    private async Task<bool> QueuedWorkBlocksToolRefresh() {
        string[] sessions;
        lock (gate) {
            if (active.Count > 0) return true;
            sessions = runs.Select(entry => entry.Value).Where(row => row.B("native_queue") && row.S("status") == "queued")
                .Select(row => row.S("session_id")).Distinct().ToArray();
        }
        foreach (var session in sessions) if (await NativeQueueStillOwns(session)) return true;
        return false;
    }
    private string RolloutPath(JsonNode thread) => CodexPreviewRollout.LatestPath(home, thread.S("id"), thread.S("path"));
    private CodexError TranslateBusyThread(string session, CodexError error) {
        if (error.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase))
            return new CodexError("其他客户端持有此会话的写入权限，本次消息未写入。可尝试中断并接管，或退出原客户端后重试。", 409, "session_writer_busy");
        if (error.Message.Contains("thread not found", StringComparison.OrdinalIgnoreCase)) {
            lock (gate) loaded.Remove(session);
            return new CodexError("当前连接未加载此会话，本次消息未写入；请刷新会话后重新发送。", 409, "thread_not_loaded");
        }
        if (error.Message.Contains("no rollout found", StringComparison.OrdinalIgnoreCase))
            return new CodexError("未找到此会话的可恢复记录，本次消息未写入。请刷新会话列表；尚未发送过消息的新会话可重新新建。", 404, "session_history_missing");
        if (error.Message.Contains("failed to load", StringComparison.OrdinalIgnoreCase))
            return new CodexError("无法恢复此会话，本次消息未写入。请退出持有它的客户端并刷新后重试。", 409, "session_load_failed");
        return error;
    }
    private async Task<JsonObject> FindActiveRun(string session, CancellationToken ct = default) {
        string owned; JsonObject[] candidates;
        lock (gate) {
            owned = active.GetValueOrDefault(session);
            candidates = runs.Select(entry => entry.Value as JsonObject).Where(row => row != null &&
                row.S("session_id") == session && row.S("owner") == "desktop" && row.S("status") == "acceptance_unknown" &&
                row.S("turn_id").Length > 0).ToArray();
        }
        if (owned != null) { lock (gate) return runs[owned]?.DeepClone().AsObject() ?? Obj(("run_id", null)); }
        if (candidates.Length == 0) return Obj(("run_id", null));
        var observed = await CodexDesktopActivity.Read(home, session, ct);
        string restored = null, key = null;
        lock (gate) {
            if (active.TryGetValue(session, out owned)) restored = owned;
            else {
                var matches = candidates.Where(row => CodexDesktopRunResume.CanResume(row, session, observed)).ToArray();
                // Ambiguous journals must not grant control to an unrelated task.
                if (matches.Length == 1) {
                    restored = matches[0].S("run_id"); key = matches[0].S("key");
                    CodexDesktopRunResume.Restore(runs[restored]!.AsObject());
                    active[session] = restored; Persist();
                }
            }
        }
        if (key != null) _ = ObserveDesktopRun(session, restored, key);
        lock (gate) return restored != null ? runs[restored]!.DeepClone().AsObject() : Obj(("run_id", null));
    }
    private async Task<JsonObject> ReconcileRun(string id, CancellationToken ct = default) {
        JsonObject state; bool tracked;
        lock (gate) {
            state = runs[id]?.DeepClone() as JsonObject ?? throw new CodexError("任务记录不存在，请刷新会话", 404, "run_not_found");
            tracked = active.GetValueOrDefault(state.S("session_id")) == id;
        }
        if (state.S("owner") == "desktop" && state.S("status") == "acceptance_unknown" &&
            state.S("turn_id").Length > 0) {
            // A bridge restart loses its subscription, not the desktop's accepted turn.
            await FindActiveRun(state.S("session_id"), ct);
            var observed = await CodexDesktopActivity.Read(home, state.S("session_id"), ct);
            lock (gate) {
                if (CodexDesktopRunResume.Complete(runs[id]!.AsObject(), state.S("session_id"), observed)) Persist();
                state = runs[id]!.DeepClone().AsObject();
                tracked = active.GetValueOrDefault(state.S("session_id")) == id;
            }
        }
        if (state.S("status") is not ("started" or "submitting" or "acceptance_unknown")) return state;
        if (state.S("status") == "acceptance_unknown" && state.S("turn_id").Length == 0) return state;
        if (tracked && state.S("owner") != "desktop" && state.S("phase") != "preparing") {
            CodexRpc owner; lock (gate) sessionRpcs.TryGetValue(state.S("session_id"), out owner);
            if (owner?.Running != true) tracked = false;
            // This owner already delivers ordered lifecycle notifications. Querying it
            // again on every status poll can stall status and all client recovery reads.
        }
        if (!tracked || state.S("status") == "acceptance_unknown") {
            var status = "";
            try {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var thread = (await ReadThreadTurnsPaged(state.S("session_id"), timeout.Token, targetTurn: state.S("turn_id")))["thread"];
                status = thread.A("turns").FirstOrDefault(turn => turn.S("id") == state.S("turn_id")).S("status");
            } catch (CodexError) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            lock (gate) {
                if (CodexRunRecovery.Recover(runs[id]!.AsObject(), tracked, status)) {
                    if (active.GetValueOrDefault(state.S("session_id")) == id) active.Remove(state.S("session_id"));
                    if (!active.ContainsKey(state.S("session_id"))) loaded.Remove(state.S("session_id"));
                    Persist();
                }
                state = runs[id]!.DeepClone().AsObject();
            }
        }
        return state;
    }
    private JsonObject SessionControl(JsonNode thread) {
        var id = thread.S("id"); var path = RolloutPath(thread);
        var snapshot = CodexRolloutSnapshot.Read(home, path);
        var locked = CodexRollout.WriterLocked(home, path);
        var running = CodexRollout.IsRunning(home, path);
        bool mobile;
        lock (gate) {
            var run = active.GetValueOrDefault(id);
            mobile = sessionRpcs.ContainsKey(id) || handoff.OwnsSession(id) ||
                (run != null && runs[run]?.S("owner") != "desktop");
        }
        return Obj(("state", mobile ? "mobile" : running ? "busy" : locked ? "writer_held" : "available"),
            ("activity_id", snapshot["activity"].S("activity_id")), ("can_takeover", !mobile),
            ("message", mobile ? "手机任务正在执行" : running ? "其他客户端正在执行此会话，可等待结束或中断并接管。" : locked ? "其他端持有写入权限，手机将尝试桌面协作；无法访问时会保留草稿并提示原因。" : "可继续发送消息"));
    }
    private async Task<JsonObject> TakeoverSession(string id, JsonObject body, CancellationToken ct) {
        await settingsLock.WaitAsync(ct);
        try {
            var thread = (await ReadThread(id, false, ct))["thread"];
            var expected = body.S("expected_activity_id");
            string ownRun; lock (gate) active.TryGetValue(id, out ownRun);
            if (ownRun != null) {
                var state = await ReconcileRun(ownRun);
                if (state.S("status") is "started" or "submitting") {
                    if (expected.Length == 0 || state.S("turn_id") != expected)
                        throw new CodexError("任务已变化，请刷新后再次选择中断并接管", 409, "takeover_target_changed");
                    if (state.S("owner") == "desktop") await desktopSync.StopCompact(id, expected);
                    else await Runtime(id).Call("turn/interrupt", Obj(("threadId", id), ("turnId", expected)), ct);
                    for (var i = 0; i < 40; i++) {
                        lock (gate) if (!active.ContainsKey(id)) break;
                        await Task.Delay(200, ct);
                    }
                    lock (gate) if (active.ContainsKey(id)) throw new CodexError("已请求中断，原任务尚未结束。请刷新状态后重试接管。", 409, "takeover_pending");
                }
            } else if (CodexRollout.WriterLocked(home, RolloutPath(thread))) {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct); probe.CancelAfter(TimeSpan.FromSeconds(3));
                var desktop = await CodexDesktopActivity.Read(home, id, probe.Token);
                if (!desktop.B("available"))
                    throw new CodexError("原所有者无法访问，手机不能安全中断此任务。请退出持有该会话的 Codex 客户端后重试。", 409, "session_owner_unavailable");
                if (desktop.B("running")) {
                    if (expected.Length == 0 || desktop.S("activity_id") != expected)
                        throw new CodexError("任务已变化，请刷新后再次选择中断并接管", 409, "takeover_target_changed");
                    await desktopSync.StopCompact(id, expected);
                    for (var i = 0; i < 20; i++) {
                        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct); poll.CancelAfter(TimeSpan.FromSeconds(2));
                        desktop = await CodexDesktopActivity.Read(home, id, poll.Token);
                        if (desktop.B("available") && !desktop.B("running")) break;
                        await Task.Delay(200, ct);
                    }
                    if (!desktop.B("available") || desktop.B("running"))
                        throw new CodexError("已请求中断，尚未确认原任务结束；请刷新后重试接管。", 409, "takeover_pending");
                }
            }
            try {
                var resumed = await (await EnsureRuntime(id)).Call("thread/resume", await ResumeSessionRequest(id), ct);
                lock (gate) loaded[id] = resumed;
                // Prove writability, then release the idle writer so desktop can also continue.
                await ReleaseSessionCore(id);
                return Obj(("ready", true), ("mode", "mobile"), ("message", "会话已恢复，手机可继续发送；草稿未自动发送"));
            } catch (CodexError error) when (error.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)) {
                await ReleaseSessionCore(id);
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct); probe.CancelAfter(TimeSpan.FromSeconds(3));
                var desktop = await CodexDesktopActivity.Read(home, id, probe.Token);
                if (!desktop.B("available")) throw new CodexError("原所有者仍持有写入权限且无法访问。请退出对应 Codex 客户端后重试。", 409, "session_owner_unavailable");
                if (desktop.B("running")) throw new CodexError("其他端已启动新任务，尚未接管；请刷新状态后重试。", 409, "takeover_target_changed");
                return Obj(("ready", true), ("mode", "desktop_cooperation"), ("message", "原任务已结束，手机可通过桌面协作继续发送；草稿未自动发送"));
            } catch (CodexError error) { await ReleaseSessionCore(id); throw TranslateBusyThread(id, error); }
        } finally { settingsLock.Release(); }
    }
    private void PersistModels() { lock (gate) Atomic(Path.Combine(folder, "model-selections.json"), new JsonObject(sessionOverrides.Select(entry => new KeyValuePair<string, JsonNode>(entry.Key, entry.Value.DeepClone())))); }
    private void Emit(string run, string kind, params (string Key, object Value)[] values) {
        lock (gate) {
            var state = runs[run]!; var seq = state.L("seq") + 1; state["seq"] = seq;
            var value = Obj(values); value["event"] = kind; value["seq"] = seq; value["run_id"] = run;
            if (!events.TryGetValue(run, out var list)) events[run] = list = new();
            list.Add(value); if (list.Count > 256) list.RemoveRange(0, list.Count - 256);
        }
    }
    private bool AcceptNotification(CodexRpc origin, string session, string turn, string method, JsonObject parameters) {
        lock (gate) {
            var owner = sessionRpcs.GetValueOrDefault(session) ?? rpc;
            var run = active.GetValueOrDefault(session);
            var expected = run == null ? "" : runs[run].S("turn_id");
            if (!CodexNotificationScope.Accept(owner, origin, expected, turn)) return false;
            if (!method.StartsWith("item/", StringComparison.Ordinal)) return true;
            var itemId = parameters.S("itemId", parameters["item"].S("id"));
            if (itemId.Length == 0) return expected.Length == 0 || turn == expected;
            var key = session + "\n" + itemId;
            itemTurns.TryGetValue(key, out var known);
            if (!CodexNotificationScope.AcceptItem(expected, turn, known, method == "item/started")) return false;
            if (method == "item/started" && expected.Length > 0) {
                if (itemTurns.Count > 4096) itemTurns.Remove(itemTurns.Keys.First());
                itemTurns[key] = expected;
            }
            return true;
        }
    }
    private void ClearApprovals(string run) {
        lock (gate) foreach (var key in approvals.Where(entry => entry.Value.Run == run).Select(entry => entry.Key).ToArray()) {
            approvals.Remove(key); replyingApprovals.Remove(key);
        }
    }
    private async Task Notification(JsonObject message, CodexRpc origin = null) {
        var method = message.S("method"); var p = message["params"] as JsonObject ?? new JsonObject();
        origin ??= rpc;
        var session = p.S("threadId");
        var turnId = p.S("turnId", p["turn"].S("id", p["item"].S("turnId")));
        if (!AcceptNotification(origin, session, turnId, method, p)) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate) {
            if (session.Length > 0 && active.TryGetValue(session, out var running)) lastEvents[running] = nowMs;
            if (method == "error" && session.Length > 0 && UpstreamErrorText(p) is { Length: > 0 } text) upstreamErrors[session] = text;
        }
        if (method == "item/tool/call" && message.ContainsKey("id") && p.S("tool").StartsWith("phone_", StringComparison.Ordinal)) {
            // Do not block ordered lifecycle notifications while Android executes.
            _ = HandlePhoneCall(message.DeepClone().AsObject(), origin, session);
            return;
        }
        if (method == "turn/started") await BindQueuedNativeTurn(p.S("threadId"), p["turn"].S("id"), origin);
        if (method == "thread/closed") {
            lock (gate) {
                loaded.Remove(session);
                if (active.Remove(session, out var closedRun)) { CodexRunRecovery.Recover(runs[closedRun]!.AsObject(), false); Persist(); }
            }
        }
        if (method == "thread/tokenUsage/updated") {
            // 上游断流/空回合可能给出个位数伪快照, 会把真实上下文覆盖成 "2";
            // 真实上下文不会低于系统提示的量级, 太小的值丢弃、留给 rollout 回读。
            if (ContextFromUsage(p["tokenUsage"]) is { } snapshot)
                lock (gate) contexts[p.S("threadId")] = snapshot;
        }
        string run; lock (gate) active.TryGetValue(p.S("threadId"), out run);
        if (message.ContainsKey("id")) {
            if (run == null) { await (origin ?? rpc).Write(Obj(("id", message["id"]), ("error", Obj(("code", -32601), ("message", "No mobile turn owns this request"))))); return; }
            var nativeId = message["id"]!.ToJsonString();
            string key; bool created;
            lock (gate) {
                key = approvals.FirstOrDefault(entry => entry.Value.Run == run && entry.Value.NativeId == nativeId &&
                    ReferenceEquals(entry.Value.Origin, origin)).Key;
                created = key == null;
                key ??= "approval_" + Guid.NewGuid().ToString("N");
                approvals[key] = new ApprovalRequest(run, session, nativeId, origin, message.DeepClone().AsObject());
            }
            var approval = CodexApproval.Describe(key, message);
            lock (gate) runs[run]!["approval"] = approval.DeepClone();
            if (created) Emit(run, "approval.request", approval.Select(x => (x.Key, (object)x.Value)).ToArray());
            return;
        }
        if (run == null) {
            if (method == "turn/completed") { bool owned; lock (gate) owned = loaded.ContainsKey(p.S("threadId")); if (owned) _ = ReleaseAndNotify(p.S("threadId")); }
            return;
        }
        if (method == "thread/compacted" && runs[run].S("kind") == "compact") {
            lock (gate) { runs[run]!["status"] = "completed"; runs[run]!["output"] = ""; active.Remove(p.S("threadId")); contexts.Remove(p.S("threadId")); Persist(); }
            Emit(run, "run.completed"); _ = ReleaseAndNotify(p.S("threadId")); return;
        }
        var item = p["item"];
        if (method == "turn/started") { lock (gate) runs[run]!["turn_id"] = p["turn"].S("id"); Persist(); }
        else if (method == "item/agentMessage/delta") {
            var delta = p.S("delta");
            // Publish output and its SSE sequence together, so polling cannot double-count a delta.
            lock (gate) {
                runs[run]!["output"] = runs[run].S("output") + delta;
                Emit(run, "message.delta", ("delta", delta), ("item_id", p.S("itemId")));
            }
        } else if (method is "item/started" or "item/completed" && item.S("type") == "agentMessage") {
            if (method == "item/completed" && item.S("phase") == "final_answer")
                lock (gate) runs[run]!["output"] = item.S("text");
            Emit(run, method.EndsWith("/started") ? "message.started" : "message.completed", ("item_id", item.S("id")),
                ("phase", item.S("phase")), ("text", item.S("text")), ("citations", CodexCitations.Read(item)), ("timestamp", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        } else if (method is "item/started" or "item/completed" && item != null && item.S("type") is not ("userMessage" or "agentMessage" or "reasoning")) {
            if (CodexCompactionEvent.Create(item, method.EndsWith("/completed")) is { } compaction) {
                var phase = compaction.S("event"); compaction.Remove("event");
                Emit(run, phase, compaction.Select(pair => (pair.Key, (object)pair.Value)).ToArray());
                return;
            }
            var kind = item.S("type");
            var name = item.S("tool", item.S("name", kind switch { "commandExecution" => "终端", "fileChange" => "文件修改", "mcpToolCall" => "MCP", "webSearch" => "搜索", "imageView" => "查看图片", _ => kind }));
            var preview = item.S("command", item.S("query", item.S("arguments")));
            preview = CodexToolEvent.Preview(preview);
            Emit(run, method.EndsWith("/started") ? "tool.started" : "tool.completed",
                CodexToolEvent.Fields(item, name, preview));
        } else if (method == "turn/completed") {
            var turn = p["turn"]; var status = turn.S("status");
            lock (gate) {
                var state = runs[run]!.AsObject(); state["status"] = status == "completed" ? "completed" : status == "interrupted" ? "interrupted" : "failed";
                state["error"] = turn?["error"].S("message"); state.Remove("approval"); active.Remove(p.S("threadId"));
            }
            Emit(run, status == "completed" ? "run.completed" : "run.failed"); Persist();
            ClearApprovals(run);
            if (status == "completed") _ = StartQueuedIfIdle(p.S("threadId"), completedTurn: true);
            _ = ReleaseAndNotify(p.S("threadId"));
        } else if (method == "serverRequest/resolved") { lock (gate) runs[run]!.AsObject().Remove("approval"); }
    }
    private JsonObject Session(JsonNode thread, JsonArray projects = null) {
        var result = Obj(("id", thread.S("id")), ("title", thread.S("name", thread.S("preview", "未命名会话"))),
        ("preview", thread.S("preview")), ("cwd", thread.S("cwd")), ("source", thread.S("source", "codex")),
        ("originator", thread.S("originator")),
        ("model", thread.S("model")), ("project_id", thread?["projectId"]), ("message_count", thread.A("turns").Count), ("status", thread?["status"]));
        var messageTime = CodexRolloutMessageTimes.LatestSessionMessageTime(home, thread.S("id"), thread.S("path"));
        result["last_active"] = messageTime > 0 ? JsonValue.Create(messageTime)
            : (thread?["createdAt"] ?? thread?["created_at"])?.DeepClone();
        if (projects != null) {
            var projectId = thread.S("projectId");
            var projectName = projectId.Length > 0 ? projects.FirstOrDefault(project => project.S("id") == projectId)?.S("name") ?? null : null;
            if (!string.IsNullOrEmpty(projectName)) {
                // 会话已归属项目（thread/metadata/update）：项目名是权威分组，优先于 cwd 匹配。
                result["group_name"] = projectName;
                result["project_name"] = projectName;
            } else {
                var (groupName, fromProject) = CodexProjects.GroupName(thread.S("cwd"), projects);
                if (groupName != null) {
                    result["group_name"] = groupName;
                    if (fromProject) result["project_name"] = groupName;
                }
            }
        }
        var (contextUsed, contextWindow) = CodexRolloutMessageTimes.LatestSessionContext(home, thread.S("id"), thread.S("path"));
        if (contextUsed > 0) {
            result["context_used"] = contextUsed;
            // rollout 没有 model_context_window 时按 1M 兜底。
            result["context_window"] = contextWindow > 0 ? contextWindow : 1_000_000;
        }
        result["pinned"] = sessionPins.Contains(thread.S("id"));
        if (thread["status"].S("type") != "active" && CodexRollout.IsRunning(home, RolloutPath(thread))) result["status"] = Obj(("type", "active"), ("activeFlags", new JsonArray()));
        return result;
    }

    private async Task<JsonObject> CreateSession(JsonObject body) {
        await settingsLock.WaitAsync();
        try {
            var mode = body.S("project_mode", "none"); string cwd; JsonNode project = null;
            if (mode == "existing") {
                var id = body.S("project_id");
                if (id.Length == 0) throw new CodexError("请选择已有项目");
                project = (await rpc.Call("project/read", Obj(("projectId", id))))["project"]!;
                cwd = CodexProjects.ProjectDirectory(project, body.S("cwd"));
            } else if (mode == "new") {
                var paths = body.A("roots").Select(root => CodexProjects.DirectoryPath(root.S("path"))).Distinct(CodexProjects.PathComparer).ToArray();
                if (paths.Length == 0) paths = new[] { CodexProjects.DirectoryPath(body.S("cwd")) };
                if (paths.Length > 16) throw new CodexError("一个项目最多选择 16 个工作目录");
                cwd = body.S("cwd").Length > 0 ? CodexProjects.DirectoryPath(body.S("cwd")) : paths[0];
                if (!paths.Contains(cwd, CodexProjects.PathComparer)) throw new CodexError("默认工作目录必须是项目中的文件夹");
                var name = body.S("project_name").Trim();
                if (name.Length is < 1 or > 120) throw new CodexError("项目名称需为 1～120 个字符");
                var roots = new JsonArray(paths.Select(path => (JsonNode)Obj(("path", path))).ToArray());
                var signature = CodexProjects.RootSignature(roots);
                project = (await CodexProjects.List(rpc)).FirstOrDefault(row => CodexProjects.RootSignature(row.A("roots")) == signature);
                project ??= (await rpc.Call("project/create", Obj(("name", name), ("roots", roots),
                    ("idempotencyKey", "chuckie-project-" + Hash(signature)))))["project"]!;
            } else if (mode == "none") {
                cwd = Path.Combine(settings.S("working_directory"), DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd"), "chat-" + Guid.NewGuid().ToString("N")[..12]);
                Directory.CreateDirectory(cwd);
            } else throw new CodexError("请选择已有项目、新项目或无项目");
            var request = Obj(("cwd", cwd), ("projectId", project?.S("id")), ("ephemeral", false));
            var fullAccess = settings.B("new_session_full_access");
            if (fullAccess) CodexSessionPermissions.ApplyStart("full", request);
            var phoneBinding = body["phone_binding"] as JsonObject;
            if (phoneBinding?.S("mode") == "tools") request["dynamicTools"] = PhoneDynamicTools(phoneBinding);
            if (body.S("phone_description").Length > 0) request["developerInstructions"] = body.S("phone_description");
            if (project != null) request["runtimeWorkspaceRoots"] = new JsonArray(project.A("roots").Select(root => (JsonNode)JsonValue.Create(root.S("path"))).ToArray());
            var owner = await CreateRuntime(); JsonObject result;
            try { await owner.Initialize(); result = await owner.Call("thread/start", request); }
            catch { await owner.DisposeAsync(); throw; }
            var thread = result["thread"]!;
            if (fullAccess) sessionPermissions.Set(thread.S("id"), "full");
            if (phoneBinding != null) Atomic(Path.Combine(folder, "phone-tools", thread.S("id") + ".json"), phoneBinding);
            lock (gate) sessionRpcs[thread.S("id")] = owner;
            var title = body.S("title", "手机 Codex 对话");
            await owner.Call("thread/name/set", Obj(("threadId", thread.S("id")), ("name", title)));
            lock (gate) loaded[thread.S("id")] = result;
            thread["name"] = title;
            titles.Register(thread.S("id"), title, body.B("auto_title"));
            var session = Session(thread); session["project_name"] = project?.S("name");
            // Empty threads may not have a durable rollout yet. Keep the initial
            // subscription until their first input is accepted instead of losing it.
            if (File.Exists(thread.S("path"))) await ReleaseSessionCore(thread.S("id"));
            await NotifyDesktop(new[] { thread.S("id") });
            return Obj(("session", session));
        } finally { settingsLock.Release(); }
    }
    /// <summary>放弃手机端所有权：中断进行中的轮，释放 bridge 持有的 writer（桌面即可打开会话继续）。</summary>
    private async Task<JsonObject> HandoverSession(string session, JsonObject body, CancellationToken ct) {
        var run = active.GetValueOrDefault(session);
        if (run != null && runs[run].S("status") == "started" && runs[run].S("owner") != "desktop") {
            var turnId = runs[run].S("turn_id");
            if (turnId.Length > 0) {
                try { await Runtime(session).Call("turn/interrupt", Obj(("threadId", session), ("turnId", turnId))); }
                catch (CodexError) { /* Already interrupted or the runtime is gone; the wait below settles it. */ }
                for (var waited = 0; waited < 40 && !ct.IsCancellationRequested; waited++) {
                    await Task.Delay(250, ct);
                    lock (gate) if (!active.ContainsKey(session)) break;
                }
            }
            lock (gate) { if (runs[run].S("status") == "started") { runs[run]!["status"] = "interrupted"; Persist(); } active.Remove(session); }
        }
        await ReleaseSessionCore(session);
        await desktopSync.NotifyAvailable(new[] { session });
        return Obj(("released", true));
    }
    private async Task<JsonObject> CompactSession(string id, string key) {
        if (!Regex.IsMatch(key, "^[a-zA-Z0-9_-]{16,120}$")) throw new CodexError("压缩需要唯一请求标识");
        await settingsLock.WaitAsync();
        try {
            lock (gate) {
                var existing = runs.FirstOrDefault(entry => entry.Value.S("key") == key);
                if (existing.Value != null) {
                    if (existing.Value.S("session_id") != id || existing.Value.S("kind") != "compact") throw new CodexError("请求标识内容不一致", 409);
                    return Obj(("run_id", existing.Key), ("replayed", true));
                }
                if (active.ContainsKey(id)) throw new CodexError("请先等待当前任务结束再压缩上下文", 409);
            }
            var thread = (await ReadThread(id, false))["thread"]!;
            if (thread["status"].S("type") == "active" || CodexRollout.IsRunning(home, RolloutPath(thread))) throw new CodexError("此会话正在运行，请结束任务后再压缩", 409);
            var run = "codex_" + Guid.NewGuid().ToString("N");
            JsonObject resumed;
            try { resumed = await (await EnsureRuntime(id)).Call("thread/resume", await ResumeSessionRequest(id)); }
            catch (CodexError error) when (error.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)) {
                await ReleaseSessionCore(id);
                var path = thread.S("path");
                var offset = new FileInfo(path).Length;
                lock (gate) {
                    active[id] = run;
                    runs[run] = Obj(("run_id", run), ("key", key), ("kind", "compact"), ("owner", "desktop"), ("session_id", id), ("status", "started"), ("output", "")); Persist();
                }
                try { await desktopSync.Compact(id); }
                catch (CodexError desktopError) {
                    lock (gate) { runs[run]!["status"] = desktopError.Status == 504 ? "acceptance_unknown" : "failed"; runs[run]!["error"] = desktopError.Message; active.Remove(id); Persist(); }
                    if (desktopError.Status == 504) _ = ObserveDesktopCompact(id, run, path, offset);
                    return Obj(("run_id", run), ("status", runs[run].S("status")));
                }
                _ = ObserveDesktopCompact(id, run, path, offset);
                return Obj(("run_id", run), ("status", "started"));
            }
            lock (gate) {
                loaded[id] = resumed; active[id] = run;
                runs[run] = Obj(("run_id", run), ("key", key), ("kind", "compact"), ("session_id", id), ("status", "started"), ("output", ""), ("model", resumed.S("model")), ("provider", resumed.S("modelProvider"))); Persist();
            }
            try { await Runtime(id).Call("thread/compact/start", Obj(("threadId", id))); }
            catch (Exception error) {
                lock (gate) { runs[run]!["status"] = error is CodexError { Status: 400 or 409 } ? "failed" : "acceptance_unknown"; active.Remove(id); Persist(); }
                _ = ReleaseSession(id); throw;
            }
            return Obj(("run_id", run), ("status", runs[run].S("status")));
        } finally { settingsLock.Release(); }
    }
    private async Task ObserveDesktopCompact(string id, string run, string path, long offset) {
        var deadline = DateTime.UtcNow.AddMinutes(15);
        try {
            while (DateTime.UtcNow < deadline) {
                var result = CodexRollout.CompactResult(home, path, offset);
                if (result.Length > 0) {
                    lock (gate) { runs[run]!["status"] = result; runs[run]!["output"] = ""; active.Remove(id); contexts.Remove(id); Persist(); }
                    Emit(run, result == "completed" ? "run.completed" : "run.failed"); return;
                }
                await Task.Delay(1000);
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        lock (gate) { runs[run]!["status"] = "acceptance_unknown"; runs[run]!["error"] = "压缩结果尚未确认，请核对会话历史；不会自动重发"; active.Remove(id); Persist(); }
        Emit(run, "run.failed");
    }
    private async Task<JsonObject> Config(CancellationToken ct = default) => (await rpc.Call("config/read", Obj(("includeLayers", false)), ct))["config"]!.AsObject();
    /** cc-switch 会把 requires_openai_auth 的三方条目标成「用官方登录凭据」，这类条目不需要单独 key。 */
    private static bool usesOpenAiAuth(JsonNode provider) => provider.B("requires_openai_auth");

    private string launchedConfigStamp;
    private JsonObject officialCatalogCache;
    private CodexError officialCatalogFailure;
    private long officialCatalogCacheAt;
    private string officialCatalogAuthStamp;
    private readonly SemaphoreSlim officialCatalogLock = new(1, 1);

    private async Task InvalidateOfficialCatalog(CancellationToken ct) {
        await officialCatalogLock.WaitAsync(ct);
        try { lock (gate) { officialCatalogCache = null; officialCatalogFailure = null; officialCatalogCacheAt = 0; } }
        finally { officialCatalogLock.Release(); }
    }

    /** 官方模型目录必须来自「官方端点」的运行时；用当前（可能是三方）运行时取会拿到三方的模型。 */
    private async Task<JsonObject> OfficialCatalog(CancellationToken ct) {
        await officialCatalogLock.WaitAsync(ct);
        try {
        var auth = Path.Combine(home, "auth.json");
        var authBytes = File.Exists(auth) ? await File.ReadAllBytesAsync(auth, ct) : Array.Empty<byte>();
        var authStamp = Hash(Convert.ToBase64String(authBytes));
        lock (gate) if (officialCatalogAuthStamp == authStamp) {
            var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - officialCatalogCacheAt;
            if (officialCatalogFailure != null && age < 45) throw officialCatalogFailure;
            if (officialCatalogCache != null && age < (officialCatalogCache.A("data").Count > 0 ? 600 : 45)) return officialCatalogCache;
        }
        var temporary = Path.Combine(folder, "official-catalog", Guid.NewGuid().ToString("N"));
        IdentityDataDirectory.Ensure(temporary);
        CodexRpc probe = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try {
            if (authBytes.Length > 0) { await File.WriteAllBytesAsync(Path.Combine(temporary, "auth.json"), authBytes, timeout.Token); IdentityDataDirectory.EnsureFile(Path.Combine(temporary, "auth.json")); }
            // Empty model_catalog_json is a path override, not an unset value.
            // A separate home avoids loading any third-party catalog or defaults.
            probe = new CodexRpc(settings.S("executable"), temporary, new Dictionary<string,string>(), _ => Task.CompletedTask,
                "cli_auth_credentials_store=\"file\"", "model_provider=\"openai\"");
            await probe.Initialize(timeout.Token);
            var list = await probe.Call("model/list", new(), timeout.Token);
            lock (gate) { officialCatalogCache = list; officialCatalogFailure = null; officialCatalogCacheAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); officialCatalogAuthStamp = authStamp; }
            return list;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is CodexError or IOException or UnauthorizedAccessException or OperationCanceledException) {
            var failure = new CodexError("暂无法读取官方模型目录，请稍后重试或刷新", 503, "official_catalog_unavailable");
            lock (gate) {
                officialCatalogCache = null; officialCatalogFailure = failure;
                officialCatalogCacheAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); officialCatalogAuthStamp = authStamp;
            }
            throw failure;
        } finally {
            if (probe != null) await probe.DisposeAsync();
            try { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        } finally { officialCatalogLock.Release(); }
    }

    private async Task<JsonObject> CatalogSessionSelection(string session, CancellationToken ct) {
        if (string.IsNullOrEmpty(session)) return null;
        var saved = await SessionSelection(session);
        if (saved != null) return saved;
        // External desktop/CLI sessions have no RemoteTool override. Read only
        // persisted metadata; never resume a thread or acquire its writer here.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try {
            var thread = (await ReadThread(session, false, timeout.Token))["thread"];
            var native = CodexProviderModels.NativeSessionSelection(thread, CodexRollout.LastSettings(home, RolloutPath(thread)));
            if (native != null) return native;
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception error) when (error is CodexError or IOException or UnauthorizedAccessException) { }
        ct.ThrowIfCancellationRequested();
        // A new app-owned session may not have a rollout yet.
        lock (gate) return loaded.TryGetValue(session, out var current)
            ? CodexProviderModels.NativeSessionSelection(current, current) : null;
    }

    private async Task<JsonObject> ProviderCatalog(string provider, CancellationToken ct = default, string session = null) {
        var config = await Config(ct);
        if(!providerAvailability.Enabled(CodexProviderModels.IsOfficial(provider,config["model_providers"]?[provider])?"openai":provider))throw new CodexError("此供应商已禁用，请在 Provider 管理中启用或切换其他供应商",409,"provider_disabled","rejected");
        if (provider != "openai" && config["model_providers"]?[provider] == null) throw new CodexError("Provider 不存在，请刷新列表");
        var official = CodexProviderModels.IsOfficial(provider, config["model_providers"]?[provider]);
        var currentProvider = config.S("model_provider", "openai");
        var native = official ? CodexProviderModels.IsOfficial(currentProvider, config["model_providers"]?[currentProvider])
            ? await rpc.Call("model/list", new(), ct) : await OfficialCatalog(ct) : new JsonObject();
        var discovered = official ? null : await CodexProviderModels.Discover(config["model_providers"]?[provider], providers[provider], ct);
        var selection = await CatalogSessionSelection(session, ct);
        return CodexProviderModels.Catalog(provider, config, providers[provider], native, discovered, selection);
    }
    private async Task<JsonObject> Models(CancellationToken ct = default, string session = null) {
        var config = await Config(ct); var catalog = await rpc.Call("model/list", new(), ct);
        var selection = await CatalogSessionSelection(session, ct);
        var officialAuth = accounts.CurrentAuth();
        var current = config.S("model_provider", "openai");
        var aggregate = IsAggregateCatalog(config) ||
            catalog.A("data").Any(row => row.S("model", row.S("id")).StartsWith("ccs-", StringComparison.OrdinalIgnoreCase));
        var currentOfficial = CodexProviderModels.IsOfficial(current, config["model_providers"]?[current]);
        // 当前运行时可能就是三方端点：官方行绝不能复用它返回的目录。
        JsonObject officialCatalog = currentOfficial ? catalog : null;
        if (officialCatalog == null) {
            try { officialCatalog = await OfficialCatalog(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is CodexError or IOException or UnauthorizedAccessException or OperationCanceledException) { officialCatalog = null; }
        }
        var known = config["model_providers"]?.DeepClone() as JsonObject ?? new();
        known["openai"] ??= Obj(("name", "OpenAI / ChatGPT"));
        var rows = new JsonArray(await Task.WhenAll(known.Where(entry=>providerAvailability.Enabled(CodexProviderModels.IsOfficial(entry.Key,entry.Value)?"openai":entry.Key)).Select(async entry => {
            var official = CodexProviderModels.IsOfficial(entry.Key, entry.Value);
            var discovered = official ? null : await CodexProviderModels.Discover(entry.Value, providers[entry.Key], ct);
            var native = official ? officialCatalog ?? new JsonObject() : new JsonObject();
            var choices = CodexProviderModels.Catalog(entry.Key, config, providers[entry.Key], native, discovered, selection);
            if (aggregate && entry.Key == current) {
                // 聚合目录在运行时里已经是合并后的列表（ccs-<provider>/<model>），直接透传并标注来源。
                var merged = new JsonArray();
                foreach (var model in catalog.A("data")) {
                    var clone = model.DeepClone().AsObject();
                    var slug = clone.S("model", clone.S("id"));
                    clone["source"] = slug.StartsWith("ccs-", StringComparison.OrdinalIgnoreCase)
                        ? slug[4..].Split('/').FirstOrDefault() : "官方";
                    merged.Add(clone);
                }
                choices["data"] = merged;
            }
            if (official && officialCatalog == null && choices.S("models_warning").Length == 0)
                choices["models_warning"] = "暂无法读取官方模型目录，请刷新重试";
            if (official && officialCatalog != null && choices.A("data").Count == 0)
                choices["models_warning"] = "官方模型目录为空，请刷新重试";
            var authState = CodexProviderModels.AuthState(official, entry.Value, providers[entry.Key], officialAuth);
            return (JsonNode)Obj(("slug", entry.Key), ("id", entry.Key), ("name", entry.Value.S("name", entry.Key)), ("authenticated", true), ("is_current", entry.Key == current), ("current", entry.Key == current),
                ("auth_known", authState.B("auth_known")), ("auth_kind", authState.S("auth_kind")), ("auth_verified", false),
                ("models_status", !official ? discovered.S("models_warning").Length > 0 ? "discovery_failed" : "available" : officialCatalog == null ? "probe_failed" : choices.A("data").Count == 0 ? "empty_catalog" : "available"),
                ("is_user_defined", !official), ("supports_service_tier", official), ("official_provider", official),
                ("uses_openai_auth", entry.Value.B("requires_openai_auth")), ("has_credential", providers[entry.Key].S("api_key").Length > 0 ||
                    entry.Value.S("env_key").Length > 0 || entry.Value.S("experimental_bearer_token").Length > 0 || usesOpenAiAuth(entry.Value)),
                ("models_warning", choices.S("models_warning")), ("models", choices.A("data")));
        })));
        rows = CodexProviderModels.MergeOfficialAliases(rows, current);
        return Obj(("providers", rows), ("provider", current), ("model", config.S("model")), ("aggregate", aggregate),
            ("reasoning_effort", config["model_reasoning_effort"]), ("service_tier", config["service_tier"]));
    }
    private async Task EditConfig(params (string Key, object Value)[] edits) {
        if (handoff.HasPending) throw new CodexError("升级前仍有任务执行，配置未修改，请等待任务结束", 409, "shared_native_busy", "rejected");
        lock (gate) if (active.Count > 0) throw new CodexError("请先停止手机 Codex 任务再修改全局配置", 409);
        var backup = Path.Combine(home, "backups", "chuckie-helper", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(backup);
        if (File.Exists(Path.Combine(home, "config.toml"))) File.Copy(Path.Combine(home, "config.toml"), Path.Combine(backup, "config.toml"));
        var changes = new JsonArray(edits.Select(edit => (JsonNode)Obj(("keyPath", edit.Key), ("value", edit.Value), ("mergeStrategy", "upsert"))).ToArray());
        await rpc.Call("config/batchWrite", Obj(("edits", changes), ("reloadUserConfig", true)));
    }
    private int[] OwnedProcessIds() {
        lock (gate) return sessionRpcs.Values.Where(client => client.Running).Select(client => client.ProcessId)
            .Concat(rpc?.Running == true ? new[] { rpc.ProcessId } : Array.Empty<int>())
            .Concat(loginRpc?.Running == true ? new[] { loginRpc.ProcessId } : Array.Empty<int>()).Distinct().ToArray();
    }
    private bool DesktopBusy() => CodexAccountStore.DesktopBusy(OwnedProcessIds());
    private async Task SwitchAccount(string id) {
        await settingsLock.WaitAsync();
        CodexSharedEndpoint shared = null;
        try {
            if (handoff.HasPending) throw new CodexError("升级前仍有任务执行，工作空间未切换，请等待任务结束", 409, "shared_native_busy", "rejected");
            accounts.ValidateWorkspaceSwitch(id);
            // The saved login may already be current while routing is third-party.
            // Explicit workspace selection must still restore direct official routing.
            if (OperatingSystem.IsMacOS() && DesktopBusy())
                throw new CodexError("请先退出 Mac 上的 Codex 桌面和其他 Codex CLI 后再切换账号，避免桌面继续使用旧身份", 409, "desktop_running");
            // Verify the target before stopping processes; failed validation leaves the
            // running desktop and its current credentials intact.
            var targetAuth = accounts.WorkspaceAuth(id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var target = await CodexWorkspaceUsage.Read(settings.S("executable"), folder, targetAuth, timeout.Token);
            accounts.RecoverWorkspaceAuth(id, targetAuth, target.Auth);
            var desktop = CodexDesktopRestart.Capture(OwnedProcessIds());
            var previousConfig = await Config();
            var previousConfigPath = Path.Combine(home, "config.toml");
            var previousConfigText = File.Exists(previousConfigPath) ? await File.ReadAllTextAsync(previousConfigPath) : null;
            RememberProviderModel(previousConfig);
            JsonObject previous = null;
            shared = CodexSharedEndpoint.Find(home);
            if (shared != null) { sharedTransition = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)); shared = shared with { Transition = sharedTransition }; await shared.Control("quiesce", new()); }
            try {
                lock (gate) {
                    foreach (var run in active.Values) { runs[run]!["status"] = "interrupted"; runs[run]!["error"] = "切换工作空间已停止旧进程"; }
                    active.Clear(); approvals.Clear(); Persist();
                }
                await rpc.DisposeAsync();
                foreach (var session in sessionRpcs.Keys.ToArray()) await ReleaseSessionCore(session);
                await desktop.Stop();
                previous = accounts.CurrentAuth();
                accounts.Use(id);
                await CodexOfficialRouting.PrepareWorkspace(home);
                await Launch();
                var current = await rpc.Call("account/read", Obj(("refreshToken", false)));
                if (current["account"] == null) throw new CodexError("目标登录已失效，请重新授权", 409);
                var routed = current["workspaceRouting"].S("chatgptAccountId");
                if (routed.Length > 0 && routed != CurrentWorkspace()) throw new CodexError("Codex 后台工作空间不匹配，已取消切换", 409);
                accounts.Capture(accounts.CurrentAuth());
            } catch {
                if (rpc != null) await rpc.DisposeAsync();
                CodexDesktopRestart.RestoreOwned(desktop.targets);
                if (previousConfigText != null) await File.WriteAllTextAsync(previousConfigPath, previousConfigText);
                else if (File.Exists(previousConfigPath)) File.Delete(previousConfigPath);
                if (previous?.Count > 0) accounts.Restore(previous);
                await Launch(); throw;
            } finally { desktop.Restart(); }
        } finally {
            if (shared != null) try { await shared.Control("release", new()); } catch (Exception error) when (error is HttpRequestException or CodexError or OperationCanceledException) { }
            sharedTransition = "";
            settingsLock.Release();
        }
    }
    /** 聚合（stack）模式的唯一可靠特征：目录里出现 cc- switch 编码的 ccs-<provider>/<model> slug。
        路由模式同样会写 model_catalog_json，只看这个键会误判。 */
    private bool IsAggregateCatalog(JsonObject config) {
        var path = config.S("model_catalog_json");
        if (path.Length == 0) return false;
        try {
            var full = Path.IsPathRooted(path) ? path : Path.Combine(home, path);
            if (!File.Exists(full)) return false;
            var catalog = JsonNode.Parse(File.ReadAllText(full)) as JsonObject;
            return catalog?["models"] is JsonArray models &&
                models.Any(row => row.S("slug", row.S("model", row.S("id"))).StartsWith("ccs-", StringComparison.OrdinalIgnoreCase));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
    }

    /** 切换 provider 只改 config 不重启的话，正在运行的运行时仍走旧端点；桌面端还会把旧配置写回。 */
    private async Task RestartForProviderChange() {
        var desktop = CodexDesktopRestart.Capture(OwnedProcessIds());
        var shared = CodexSharedEndpoint.Find(home);
        try {
            if (shared != null) { sharedTransition = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)); shared = shared with { Transition = sharedTransition }; await shared.Control("quiesce", new()); }
            if (rpc != null) await rpc.DisposeAsync();
            foreach (var session in sessionRpcs.Keys.ToArray()) await ReleaseSessionCore(session);
            await desktop.Stop();
            await Launch();
        } finally {
            if (shared != null) try { await shared.Control("release", new()); } catch (Exception error) when (error is HttpRequestException or CodexError or OperationCanceledException) { }
            sharedTransition = "";
            desktop.Restart();
        }
    }

    private void RememberProviderModel(JsonObject config) {
        var provider = config.S("model_provider", "openai");
        var model = config.S("model");
        if (model.Length == 0 || CodexProviderModels.IsOfficial(provider, config["model_providers"]?[provider])) return;
        providers[provider] ??= new JsonObject();
        providers[provider]!["model"] = model;
        Atomic(Path.Combine(folder, "providers.json"), providers);
    }

    private async Task<JsonObject> BeginLogin(JsonObject body) {
        await settingsLock.WaitAsync();
        try { return await BeginLoginCore(body); }
        finally { settingsLock.Release(); }
    }
    private async Task<JsonObject> BeginLoginCore(JsonObject body) {
        if (loginRpc?.Running == true && login != null && !login.B("completed")) return login.DeepClone().AsObject();
        if (loginRpc != null) { await loginRpc.DisposeAsync(); loginRpc = null; }
        loginFolder = Path.Combine(folder, "login-capture", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(loginFolder);
        loginName = body.S("name"); login = Obj(("completed", false), ("success", false));
        var overrides = new List<string> { "cli_auth_credentials_store=\"file\"" };
        if (body.S("workspace_id").Length > 0) overrides.Add("forced_chatgpt_workspace_id=" + JsonValue.Create(body.S("workspace_id"))!.ToJsonString());
        var loginRecord = login;
        loginRpc = new CodexRpc(settings.S("executable"), loginFolder, new Dictionary<string, string>(), message => {
            if (message.S("method") == "account/login/completed") lock (gate) { loginRecord["completed"] = true; loginRecord["success"] = message["params"].B("success"); loginRecord["error"] = message["params"].S("error"); }
            return Task.CompletedTask;
        }, overrides.ToArray());
        try {
            await loginRpc.Initialize();
            var result = await loginRpc.Call("account/login/start", Obj(("type", "chatgptDeviceCode")));
            lock (gate) foreach (var entry in result) login[entry.Key] = entry.Value?.DeepClone();
            return login.DeepClone().AsObject();
        } catch { await loginRpc.DisposeAsync(); loginRpc = null; login = null; throw; }
    }
    private async Task<JsonObject> LoginStatus() {
        await settingsLock.WaitAsync();
        try { return await LoginStatusCore(); }
        finally { settingsLock.Release(); }
    }
    private async Task<JsonObject> LoginStatusCore() {
        if (login == null) return Obj(("completed", true), ("success", false));
        if (login.B("completed") && login.B("success") && !login.B("saved")) {
            var auth = Read(Path.Combine(loginFolder, "auth.json"));
            login["account_id"] = accounts.Capture(auth, loginName); login["saved"] = true;
            await loginRpc.DisposeAsync(); loginRpc = null;
            // Only the dedicated capture directory is removed; shared CODEX_HOME stays intact.
            if (Path.GetFullPath(loginFolder).StartsWith(Path.GetFullPath(Path.Combine(folder, "login-capture")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Directory.Delete(loginFolder, true);
        }
        return login.DeepClone().AsObject();
    }
    private async Task<JsonObject> StartRun(JsonObject body, string key, CancellationToken ct) {
        await settingsLock.WaitAsync(ct);
        try { ct.ThrowIfCancellationRequested(); return await StartRunCore(body, key, ct); }
        finally { settingsLock.Release(); }
    }
    private static string RunDelivery(JsonNode state) => state.S("delivery") is { Length: > 0 } known ? known :
        state.S("turn_id").Length > 0 ? "accepted" :
        state.S("phase") == "preparing" && state.S("status") == "failed" ? "rejected" : "unknown";
    private async Task<JsonObject> StartRunCore(JsonObject body, string key, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        if (!Regex.IsMatch(key, "^[a-zA-Z0-9_-]{16,120}$")) throw new CodexError("缺少任务幂等标识");
        var fingerprint = Hash(body.ToJsonString()); var session = body.S("session_id"); var run = "codex_" + Guid.NewGuid().ToString("N");
        var permissionMode = sessionPermissions.Get(session);
        lock (gate) foreach (var entry in runs) if (entry.Value.S("key") == key) {
            if (entry.Value.S("fingerprint") != fingerprint) throw new CodexError("相同任务标识内容不一致", 409);
            return Obj(("run_id", entry.Key), ("status", entry.Value.S("status")), ("delivery", RunDelivery(entry.Value)), ("replayed", true));
        }
        if (body.S("account_id").Length > 0 && body.S("account_id") != accounts.List().S("current")) throw new CodexError("电脑登录身份已变化，请刷新后发送", 409, "account_changed", "rejected");
        if (await handoff.SessionBusy(session)) throw new CodexError("此会话仍由升级前的连接执行，请等待当前任务结束；本次消息未写入。", 409, "session_writer_busy");
        if (body.B("defer_if_busy")) {
            // Scheduled messages stay in the Web host's durable queue until idle.
            // Reject before reserving a run/key so a busy check can be retried safely.
            bool busy; lock (gate) busy = active.ContainsKey(session);
            var thread = (await ReadThread(session, false, ct))["thread"];
            if (busy || thread?["status"].S("type") == "active" || CodexRollout.IsRunning(home, RolloutPath(thread)))
                throw new CodexError("会话正在运行，定时消息等待空闲后发送", 409, "session_writer_busy", "rejected");
        }
        ct.ThrowIfCancellationRequested();
        lock (gate) {
            foreach (var entry in runs) if (entry.Value.S("key") == key) {
                if (entry.Value.S("fingerprint") != fingerprint) throw new CodexError("相同任务标识内容不一致", 409);
                return Obj(("run_id", entry.Key), ("status", entry.Value.S("status")), ("delivery", RunDelivery(entry.Value)), ("replayed", true));
            }
            if (!rpc.ToolsAvailable) throw new CodexError("Codex 已更新，正在等待现有任务结束以刷新工具；本次消息未写入。", 409, "codex_update_pending", "rejected");
            if (active.ContainsKey(session)) throw new CodexError("此会话已有手机任务在运行", 409);
            runs[run] = Obj(("run_id", run), ("session_id", session), ("key", key), ("fingerprint", fingerprint), ("status", "submitting"), ("phase", "preparing"),
                ("output", ""), ("created_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("account_id", accounts.List().S("current")),
                ("attachment_ids", body.A("attachment_ids")));
            messageSnapshots.Remove(session);
            active[session] = run; Persist();
        }
        try {
            await ApplyRequestedSelection(session, body, ct);
            bool desktopOwner = false;
            string steeringTurn = "";
            var questionReply = body.S("question_reply_id");
            if (questionReply.Length > 0) lock (gate) { runs[run]!["question_reply_id"] = questionReply; Persist(); }
            if (questionReply.Length > 0) {
                var thread = (await ReadThread(session, true))["thread"]!;
                var pending = CodexSessionDetails.Read(home, RolloutPath(thread))["question"];
                if (pending.S("request_id") != questionReply) throw new CodexError("该问题已回答或过期，请刷新会话", 409);
                steeringTurn = thread.A("turns").LastOrDefault(turn => turn.S("status") == "inProgress").S("id");
            }
            JsonObject resumed; lock (gate) loaded.TryGetValue(session, out resumed);
            if (resumed == null) {
                JsonObject request;
                try { request = await ResumeSessionRequest(session); }
                catch (CodexError error) { throw TranslateBusyThread(session, error); }
                try { resumed = await (await EnsureRuntime(session)).Call("thread/resume", request); }
                catch (CodexError error) when (error.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)) {
                    await ReleaseSessionCore(session);
                    var thread = (await ReadThread(session, false))["thread"]!;
                    if (questionReply.Length == 0 && (thread["status"].S("type") == "active" || CodexRollout.IsRunning(home, RolloutPath(thread)))) throw new CodexError("此会话正在另一端执行任务，本次消息未写入；可等待结束，或选择中断并接管。", 409, "session_writer_busy");
                    desktopOwner = true;
                    lock (gate) if (body.ContainsKey("model_settings") && sessionOverrides.TryGetValue(session, out var requested) &&
                        requested.S("modelProvider") != thread.S("modelProvider"))
                        throw new CodexError("桌面端当前 Provider 与本次模型设置不一致，请先在桌面切换 Provider；本次消息未写入。", 409, "model_settings_changed", "rejected");
                    resumed = Obj(("model", CodexRollout.LastModel(home, RolloutPath(thread))), ("modelProvider", thread.S("modelProvider")),
                        ("collaborationMode", CodexRollout.LastSettings(home, RolloutPath(thread))["collaborationMode"]));
                }
                catch (CodexError error) { throw TranslateBusyThread(session, error); }
            }
            lock (gate) { if (!desktopOwner) loaded[session] = resumed; runs[run]!["model"] = resumed.S("model"); runs[run]!["provider"] = resumed.S("modelProvider"); }
            var inputs = CodexAttachmentInput.Build(body.S("input", "请查看附件"), body.A("attachment_paths"), settings.S("attachments"), session);
            JsonObject selection = null;
            lock (gate) if (sessionOverrides.TryGetValue(session, out var chosen)) selection = chosen.DeepClone().AsObject();
            if(providerAvailability.HasDisabled){var availabilityConfig=await Config(ct);var availabilityId=resumed.S("modelProvider");
                if(!providerAvailability.Enabled(CodexProviderModels.IsOfficial(availabilityId,availabilityConfig["model_providers"]?[availabilityId])?"openai":availabilityId))throw new CodexError("此会话的供应商已禁用或删除，请先切换供应商",409,"provider_disabled","rejected");}
            var turnRequest = Obj(("threadId", session), ("input", inputs), ("clientUserMessageId", key));
            CodexSessionPermissions.Apply(permissionMode, turnRequest);
            if (selection != null) {
                // Selection already contains validated defaults. Custom endpoints need
                // not be queried again on the latency-sensitive send path.
                var catalog = selection.S("modelProvider") == "openai" || selection.B("officialProvider") ? await rpc.Call("model/list", new(), ct) : new JsonObject();
                var detail = catalog.A("data").FirstOrDefault(row => row.S("model", row.S("id")) == selection.S("model")) as JsonObject ?? new();
                CodexModelSettings.ApplyTurn(turnRequest, selection, detail, resumed["collaborationMode"] as JsonObject);
                lock (gate) runs[run]!["model"] = turnRequest["model"]?.DeepClone();
            }
            ct.ThrowIfCancellationRequested(); // No new write after the HTTP caller has left during preparation.
            lock (gate) {
                runs[run]!["status"] = "started"; runs[run]!["phase"] = "dispatching";
                var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                runs[run]!["started_at_ms"] = started; lastEvents[run] = started; Persist();
            }
            if (body.S("outbox") is { Length: > 0 } outbox)
                turnRequest["additionalContext"] = Obj(("chuckie-attachments", Obj(("kind", "application"),
                    ("value", "生成给用户下载的文件保存到 " + outbox + "，回复中用标准 Markdown 链接 [名称](绝对路径) 给出，含空格的路径用 < > 包裹。"))));
            JsonObject result;
            if (desktopOwner) {
                lock (gate) { runs[run]!["owner"] = "desktop"; Persist(); }
                if (steeringTurn.Length > 0) {
                    await desktopSync.SteerTurn(session, inputs, key);
                    result = Obj(("turn", Obj(("id", steeringTurn))));
                } else { turnRequest.Remove("threadId"); result = (await desktopSync.StartTurn(session, turnRequest))["result"] as JsonObject ?? new(); }
            } else {
                try { result = await Runtime(session).Call("turn/start", turnRequest); }
                catch (CodexError error) { throw TranslateBusyThread(session, error); }
            }
            lock (gate) { runs[run]!["turn_id"] = result["turn"].S("id"); runs[run]!["delivery"] = "accepted"; Persist(); }
            if (desktopOwner) _ = ObserveDesktopRun(session, run, key);
            try { if (titles.Claim(session)) _ = GenerateTitle(session, body.S("input")); }
            catch (IOException) { /* Title persistence must not change an accepted chat result. */ }
            return Obj(("run_id", run), ("status", runs[run].S("status")), ("delivery", "accepted"), ("replayed", false));
        } catch (Exception error) {
            lock (gate) {
                if (runs[run].S("status") is not ("completed" or "failed" or "interrupted")) runs[run]!["status"] = runs[run].S("phase") == "preparing" || error is CodexError { Delivery: "rejected" } ? "failed" : "acceptance_unknown";
                runs[run]!["delivery"] = runs[run].S("turn_id").Length > 0 ? "accepted" :
                    runs[run].S("phase") == "preparing" || error is CodexError { Delivery: "rejected" } ? "rejected" : "unknown";
                runs[run]!["error"] = error is CodexError ? error.Message : "连接中断，请查看会话历史核对原任务";
                if (error is CodexError known) runs[run]!["error_code"] = known.Code;
                active.Remove(session); Persist();
            }
            if (runs[run].S("status") == "failed") _ = ReleaseSession(session);
            if (runs[run].S("phase") == "preparing" && error is CodexError preparation)
                throw new CodexError(preparation.Message, preparation.Status, preparation.Code, "rejected");
            throw;
        }
    }
    private async Task GenerateTitle(string session, string input) {
        try {
            var title = CodexTitleGenerator.DirectTitle(input) ?? await titles.Generate(input);
            await settingsLock.WaitAsync();
            try {
                var thread = (await ReadThread(session, false))["thread"];
                if (!titles.CanApply(session, thread.S("name"))) { titles.Finish(session, false); return; }
                await rpc.Call("thread/name/set", Obj(("threadId", session), ("name", title)));
                titles.Finish(session, true);
            } finally { settingsLock.Release(); }
            await NotifyDesktop(new[] { session });
        } catch (Exception error) when (error is CodexError or IOException or InvalidOperationException or OperationCanceledException) {
            try { titles.Finish(session, false); } catch (IOException) { }
        }
    }
    private static IEnumerable<JsonNode> DesktopTurns(JsonObject state) {
        foreach (var turn in state.A("turns")) yield return turn;
        if (state["turnHistory"]?["history"]?["entitiesByKey"] is JsonObject entities) foreach (var entry in entities) yield return entry.Value;
    }
    private async Task ObserveDesktopRun(string session, string run, string key) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromHours(2));
        var seenTools = new Dictionary<string, string>();
        var assistantMessages = new CodexAssistantMessageStream();
        try {
            await foreach (var snapshot in desktopSync.Follow(session, timeout.Token)) {
                string turnId; lock (gate) turnId = runs[run].S("turn_id");
                var turn = DesktopTurns(snapshot).LastOrDefault(t => (turnId.Length > 0 && t.S("turnId") == turnId) || t["params"].S("clientUserMessageId") == key);
                if (turn == null) continue;
                var text = CodexAssistantMessageStream.FinalAnswer(turn);
                lock (gate) { runs[run]!["output"] = text; runs[run]!["turn_id"] = turn.S("turnId"); }
                foreach (var change in assistantMessages.Update(turn)) {
                    var kind = change.S("event"); change.Remove("event");
                    Emit(run, kind, change.Select(pair => (pair.Key, (object)pair.Value)).ToArray());
                }
                foreach (var item in turn.A("items")) {
                    var kind = item.S("type");
                    if (kind is "userMessage" or "agentMessage" or "reasoning" or "userInputResponse") continue;
                    if (CodexCompactionEvent.Create(item, item.B("completed")) is { } compaction) {
                        var compactionPhase = compaction.S("event"); var compactionKey = "compaction:" + item.S("id");
                        if (seenTools.GetValueOrDefault(compactionKey) == compactionPhase) continue;
                        seenTools[compactionKey] = compactionPhase; compaction.Remove("event");
                        Emit(run, compactionPhase, compaction.Select(pair => (pair.Key, (object)pair.Value)).ToArray());
                        continue;
                    }
                    var completed = item.B("completed") || item.S("status") is "completed" or "failed" or "declined";
                    var phase = completed ? "tool.completed" : "tool.started"; var id = item.S("id");
                    if (seenTools.GetValueOrDefault(id) == phase) continue; seenTools[id] = phase;
                    var preview = CodexToolEvent.Preview(item.S("command", item.S("query", item.S("arguments"))));
                    Emit(run, phase, CodexToolEvent.Fields(item,
                        item.S("tool", item.S("name", kind)), preview));
                }
                var request = snapshot.A("requests").FirstOrDefault(r => r["params"].S("turnId") == turn.S("turnId") && r.S("method") is "item/tool/requestUserInput" or "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or "item/permissions/requestApproval");
                if (request != null) {
                    var nativeId = request["id"]!.ToJsonString(); var p = request["params"];
                    string requestKey; bool changed;
                    lock (gate) {
                        requestKey = approvals.FirstOrDefault(entry => entry.Value.Run == run && entry.Value.NativeId == nativeId && entry.Value.Origin == null).Key;
                        requestKey ??= "approval_" + Guid.NewGuid().ToString("N");
                        changed = runs[run]?["approval"].S("request_id") != requestKey;
                        approvals[requestKey] = new ApprovalRequest(run, session, nativeId, null, request.DeepClone().AsObject());
                    }
                    var approval = CodexApproval.Describe(requestKey, request.AsObject());
                    lock (gate) runs[run]!["approval"] = approval.DeepClone();
                    if (changed) Emit(run, "approval.request", approval.Select(x => (x.Key, (object)x.Value)).ToArray());
                } else lock (gate) runs[run]!.AsObject().Remove("approval");
                if (ContextFromUsage(snapshot["latestTokenUsageInfo"]) is { } usageSnapshot)
                    lock (gate) contexts[session] = usageSnapshot;
                var status = turn.S("status");
                if (status is "completed" or "failed" or "interrupted") {
                    lock (gate) { runs[run]!["status"] = status; runs[run]!["error"] = turn["error"].S("message"); runs[run]!.AsObject().Remove("approval"); active.Remove(session); Persist(); }
                    Emit(run, status == "completed" ? "run.completed" : "run.failed"); ClearApprovals(run); return;
                }
            }
        } catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException or CodexError or ArgumentException or System.ComponentModel.Win32Exception) { }
        lock (gate) {
            if (!CodexRunRecovery.Recover(runs[run]!.AsObject(), false)) return;
            if (active.GetValueOrDefault(session) == run) active.Remove(session);
            Persist();
        }
        ClearApprovals(run);
        Emit(run, "run.failed");
    }
    private static long MessageId(string id) => CodexHistoryWindow.MessageId(id);
    private async Task<JsonObject> Route(HttpContext context, JsonObject body) {
        var method = context.Request.Method; var path = context.Request.Path.Value!.Trim('/'); var p = path.Split('/');
        if (path == "health") {
            using var process = Process.GetCurrentProcess();
            return Obj(("agent", "codex"), ("implementation", "dotnet-v2"), ("state_version", RemoteToolPaths.CodexBridgeVersion),
                ("ready", rpc?.Ready == true), ("tools_ready", rpc?.Ready == true && rpc.ToolsAvailable), ("cli_pid", rpc?.ProcessId), ("shared_native", rpc?.Shared == true),
                ("maintenance_shutdown", true), ("bridge_pid", Environment.ProcessId), ("process_started_ticks", process.StartTime.ToUniversalTime().Ticks));
        }
        if (path == "capabilities") return Obj(("agent", "codex"), ("sessions", true), ("runs", true), ("model_options", true), ("attachments", true), ("attachment_steering", true), ("message_items", true), ("native_compaction_history", true), ("session_takeover", true), ("title_model", true), ("message_actions", true), ("native_session_search", true), ("model_settings_snapshot", true), ("phone_tools", true), ("session_permissions", true), ("approval_choices", true), ("state_version", RemoteToolPaths.CodexBridgeVersion));
        if (path == "sessions/search" && method == "GET") {
            var query = context.Request.Query["query"].ToString().Trim();
            if (query.Length is < 1 or > 500) throw new CodexError("搜索关键词应为 1 至 500 字", 400);
            var request = Obj(("searchTerm", query), ("limit", 50), ("sortKey", "recency_at"));
            if (context.Request.Query["cursor"].Count > 0) request["cursor"] = context.Request.Query["cursor"].ToString();
            JsonObject result;
            try { result = await rpc.Call("thread/search", request, context.RequestAborted); }
            catch (CodexError error) when (error.Message.Contains("method", StringComparison.OrdinalIgnoreCase)) {
                throw new CodexError("此设备的 Codex 版本暂不支持原生搜索，请更新 Codex", 501);
            }
            var rows = new JsonArray();
            foreach (var hit in result.A("data")) {
                if (hit["thread"] is not JsonObject thread) continue;
                var row = Session(thread); row["search_snippet"] = hit.S("snippet"); rows.Add(row);
            }
            return Obj(("data", rows), ("next_cursor", result["nextCursor"]), ("has_more", result.S("nextCursor").Length > 0));
        }
        if (path == "title-model") return method == "GET" ? titles.PublicConfig() : titles.Save(body);
        if (path == "title-model/test") return Obj(("title", await titles.Generate("修复手机会话的消息顺序与状态显示")));
        if (path == "title-model/generate") return Obj(("title", await titles.Generate(body.S("input"), context.RequestAborted)));
        if (path == "title-model/models") return await titles.Models(body, context.RequestAborted);
        if (path == "model-options") {
            if (bool.TryParse(context.Request.Query["refresh"], out var refresh) && refresh)
                await InvalidateOfficialCatalog(context.RequestAborted);
            return await Models(context.RequestAborted, context.Request.Query["session"].ToString());
        }
        if (path == "projects" && method == "GET") return Obj(("data", await CodexProjects.List(rpc)));
        if (path == "workspaces/warmup") {
            if (method == "POST") {
                if (body["enabled"] is not JsonValue enabled || !enabled.TryGetValue<bool>(out var value)) throw new CodexError("请提供自动热身开关状态");
                warmup.SetEnabled(value);
                if (value) StartWarmupScan();
            }
            return warmup.Status();
        }
        if (path == "workspaces/warmup/scan" && method == "POST") { StartWarmupScan(); return warmup.Status(); }
        if (path == "usage") {
            var snapshot = accounts.List();
            var current = snapshot.S("current");
            var workspace = snapshot["current_identity"].S("workspace_id");
            JsonObject usage;
            if (current.Length == 0) usage = (await CodexWorkspaceUsage.Read(settings.S("executable"), folder, accounts.CurrentAuth(), context.RequestAborted)).Usage;
            else {
                var quota = await WorkspaceUsage(current, false, context.RequestAborted);
                if (!quota.B("available")) throw new CodexError(quota.S("error"), 502);
                usage = quota["usage"]!.DeepClone().AsObject();
            }
            if (CurrentWorkspace() != workspace) throw new CodexError("电脑工作空间已变化，请刷新用量", 409, "account_changed");
            usage["chatgpt_account_id"] = workspace;
            usage["account_id"] = current;
            return usage;
        }
        if (p.Length == 3 && p[0] == "workspaces" && p[2] == "usage" && method == "GET") return await WorkspaceUsage(p[1], context.Request.Query["refresh"].ToString() is "1" or "true", context.RequestAborted);
        if (p.Length == 3 && p[0] == "workspaces" && p[2] == "rate-limit-resets" && method == "GET") return await WorkspaceResetCredits(p[1], context.RequestAborted);
        if (p.Length == 4 && p[0] == "workspaces" && p[2] == "rate-limit-resets" && p[3] == "consume" && method == "POST")
            return await ConsumeWorkspaceResetCredit(p[1], body.S("creditId"), body.B("useNextAvailable"), context.Request.Headers["Idempotency-Key"].ToString(), context.RequestAborted);
        if (path == "accounts") { var result = accounts.List(); result["desktop_running"] = DesktopBusy(); return result; }
        if (path == "accounts/import") {
            var imported = accounts.CurrentAuth();
            if (imported.Count == 0) throw new CodexError("电脑当前没有官方登录记录；请先在电脑登录 Codex，或使用“登录其他工作空间”", 409, "not_logged_in");
            var verified = imported;
            try { CodexAccountStore.Identity(imported); }
            catch (CodexError error) when (error.Message.Contains("工作空间标识不一致") || error.Message.Contains("访问令牌与目标工作空间不一致")) {
                verified = await CodexWorkspaceUsage.RefreshDesktopLogin(settings.S("executable"), folder, imported, context.RequestAborted);
            }
            await settingsLock.WaitAsync(context.RequestAborted);
            try {
                var captured = accounts.CaptureDesktopLogin(imported, verified);
                workspaceUsage.Clear();
                return Obj(("saved", true), ("current", captured));
            } finally { settingsLock.Release(); }
        }
        if (path == "accounts/login") return await BeginLogin(body);
        if (path == "accounts/login-status") return await LoginStatus();
        if (p.Length == 3 && p[0] == "accounts" && p[2] == "remove") { accounts.Remove(p[1]); return Obj(("removed", true)); }
        if (p.Length == 3 && p[0] is "accounts" or "workspaces" && p[2] == "use") { await SwitchAccount(p[1]); return Obj(("current", p[1])); }
        if (path == "workspaces") {
            if (method == "POST") return await BeginLogin(body);
            var result = accounts.List(); var email = result["current_identity"].S("email");
            result["data"] = new JsonArray(result.A("data").Where(row => email.Length == 0 || row.S("email") == email).Select(row => row!.DeepClone()).ToArray()); return result;
        }
        if(path is "providers/state" or "providers/delete") {
            if(method!="POST")throw new CodexError("不支持的操作",405);
            var config=await Config(context.RequestAborted);var id=body.S("id");
            if(id!="openai"&&config["model_providers"]?[id]==null)throw new CodexError("供应商不存在，请刷新列表",404);
            if(path=="providers/state"){
                if(body["enabled"] is not JsonValue flag||!flag.TryGetValue<bool>(out var enabled))throw new CodexError("请提供有效的启用状态",400);
                providerAvailability.Set(CodexProviderModels.IsOfficial(id,config["model_providers"]?[id])?"openai":id,enabled);return Obj(("success",true));
            }
            if(id=="openai"||CodexProviderModels.IsOfficial(id,config["model_providers"]?[id]))throw new CodexError("内置供应商仅支持禁用",400);
            if(id==config.S("model_provider","openai"))throw new CodexError("请先切换全局默认供应商后再删除",409);
            await settingsLock.WaitAsync(context.RequestAborted);
            try {
                var latest=await Config(context.RequestAborted);
                if(id==latest.S("model_provider","openai"))throw new CodexError("此供应商已变为全局默认，请刷新并切换后再删除",409);
                if(CodexProviderModels.IsOfficial(id,latest["model_providers"]?[id]))throw new CodexError("内置供应商仅支持禁用",400);
                lock(gate)if(active.Count>0)throw new CodexError("请等待正在运行的 Codex 任务结束后再删除供应商",409);
                if(DesktopBusy())throw new CodexError("桌面 Codex 正在执行任务，请结束后再删除供应商",409);
                var backup=Path.Combine(folder,"provider-backups",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(backup);
                if(!OperatingSystem.IsWindows())File.SetUnixFileMode(backup,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                var providerFile=Path.Combine(folder,"providers.json");if(providers[id]!=null)Atomic(Path.Combine(backup,"provider.json"),Obj((id,providers[id])));
                await EditConfig(("model_providers."+JsonValue.Create(id)!.ToJsonString(),null));
                if((await Config())["model_providers"]?[id]!=null)throw new CodexError("Codex 未确认删除供应商配置，请刷新核对",409);
                providers.Remove(id);Atomic(providerFile,providers);providerAvailability.Set(id,false);
                // Idle RPC processes inherited provider keys at launch. Recreate
                // only our own idle clients so later turns cannot reuse a removed key.
                string[] idleSessions;lock(gate)idleSessions=sessionRpcs.Keys.ToArray();
                foreach(var sessionId in idleSessions)await ReleaseSessionCore(sessionId);
                await rpc.DisposeAsync();await Launch();
                return Obj(("success",true));
            }finally{settingsLock.Release();}
        }
        if (path == "providers") {
            var config = await Config();
            if (method == "GET") {
                var rows = new JsonArray();
                var currentProvider = config.S("model_provider", "openai");
                foreach (var entry in config["model_providers"]?.AsObject() ?? new JsonObject()) rows.Add(Obj(("id", entry.Key), ("name", entry.Value.S("name", entry.Key)),
                    ("base_url", entry.Value.S("base_url")), ("model", providers[entry.Key].S("model", entry.Key == currentProvider ? config.S("model") : "")),
                    ("api_mode", "codex_responses"),
                    ("current", entry.Key == currentProvider),
                    ("official_provider", CodexProviderModels.IsOfficial(entry.Key, entry.Value)),
                    ("compatibility", CodexSessionModelSelection.ManagedProxy(entry.Value) ? "cc_switch_managed_proxy" : ""),
                    // requires_openai_auth 的三方条目复用官方登录凭据，本身不需要单独的 key。
                    ("uses_openai_auth", usesOpenAiAuth(entry.Value)),
                    ("has_api_key", providers[entry.Key].S("api_key").Length > 0 || entry.Value.S("env_key").Length > 0 ||
                        entry.Value.S("experimental_bearer_token").Length > 0 || usesOpenAiAuth(entry.Value))));
                var officialAuth = accounts.CurrentAuth();
                if(!rows.Any(r=>r.S("id")=="openai")&&(officialAuth.Count>0||currentProvider=="openai"))
                    rows.Add(Obj(("id","openai"),("name","OpenAI / ChatGPT"),("official_provider",true),("current",currentProvider=="openai"),("model",currentProvider=="openai"?config.S("model"):"")));
                foreach (var row in rows) {
                    var state = CodexProviderModels.AuthState(row.B("official_provider"), config["model_providers"]?[row.S("id")], providers[row.S("id")], officialAuth);
                    foreach (var field in state) row[field.Key] = field.Value?.DeepClone();
                }
                foreach(var row in rows){row["slug"]=row.S("id");row["is_current"]=row.B("current");}
                rows=CodexProviderModels.MergeOfficialAliases(rows,currentProvider);
                foreach(var row in rows){if(row.B("official_provider"))row["id"]="openai";row["enabled"]=providerAvailability.Enabled(row.S("id"));}
                if(!bool.TryParse(context.Request.Query["include_disabled"],out var includeDisabled)||!includeDisabled)
                    rows=new JsonArray(rows.Where(r=>r.B("enabled")).Select(r=>r.DeepClone()).ToArray());
                return Obj(("endpoints", rows), ("provider", currentProvider),
                    ("official_provider", CodexProviderModels.IsOfficial(currentProvider, config["model_providers"]?[currentProvider])));
            }
            var id = body.S("id", "mobile_" + Guid.NewGuid().ToString("N")[..8]);
            if (id is "openai" or "ollama" or "lmstudio" or "amazon-bedrock") throw new CodexError("此标识由 Codex 内置 Provider 保留，请使用其他标识");
            if (!Regex.IsMatch(id, "^[a-zA-Z0-9_-]{1,80}$") || !Uri.TryCreate(body.S("base_url"), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0) throw new CodexError("Provider 标识或 API 地址无效");
            if (body.S("api_mode") is not ("" or "codex_responses")) throw new CodexError("Codex Provider 需要 Responses API 兼容端点");
            await settingsLock.WaitAsync();
            try {
                var existed=config["model_providers"]?[id]!=null;
                var value = config["model_providers"]?[id]?.DeepClone() as JsonObject ?? new();
                value["name"] = body.S("name"); value["base_url"] = CodexProviderModels.BaseUri(body.S("base_url")).AbsoluteUri.TrimEnd('/'); value["wire_api"] = "responses";
                var saved = providers[id]?.DeepClone() as JsonObject ?? new(); saved["model"] = body.S("model");
                if (body.S("api_key").Length > 0) { saved["api_key"] = body.S("api_key"); value.Remove("experimental_bearer_token"); value["env_key"] = "CHUCKIE_CODEX_" + id.ToUpperInvariant() + "_KEY"; value["requires_openai_auth"] = false; }
                var discovered = await CodexProviderModels.Discover(value, saved, context.RequestAborted);
                if (discovered.S("base_url").Length > 0) value["base_url"] = discovered.S("base_url");
                await EditConfig(("model_providers." + id, value)); providers[id] = saved; Atomic(Path.Combine(folder, "providers.json"), providers);if(!existed)providerAvailability.Set(id,true);
                if (body.S("api_key").Length > 0) { await rpc.DisposeAsync(); await Launch(); }
                return Obj(("saved", true));
            } finally { settingsLock.Release(); }
        }
        if (path == "default-model") {
            if (method == "POST") {
                await settingsLock.WaitAsync(context.RequestAborted);
                try {
                    context.RequestAborted.ThrowIfCancellationRequested();
                    var runtimeModels = (await rpc.Call("model/list", new(), context.RequestAborted)).A("data");
                    var switchConfig = await Config();
                    var targetProvider = body.S("provider");
                    if (CodexSessionModelSelection.ManagedProxy(switchConfig["model_providers"]?[targetProvider]))
                        throw new CodexError("此 Provider 是 CC Switch 托管的占位代理，RemoteTool 不支持直接切换，请配置实际 Provider", 409, "unsupported_provider", "rejected");
                    var switchCatalog = await ProviderCatalog(targetProvider, context.RequestAborted);
                    // Explicit manual model entry is necessary for endpoints without /models.
                    if (!CodexProviderModels.IsOfficial(targetProvider, switchConfig["model_providers"]?[targetProvider]) &&
                        switchCatalog.S("models_warning").Length > 0 && body.S("model").Trim().Length > 0 &&
                        !switchCatalog.A("data").Any(row => row.S("model", row.S("id")) == body.S("model").Trim()))
                        switchCatalog.A("data").Add(CodexProviderModels.Normalize(Obj(("data", new JsonArray(body.S("model").Trim()))))[0]!.DeepClone());
                    var selected = CodexModelSettings.Validate(body, switchCatalog,
                        targetProvider == switchConfig.S("model_provider", "openai") ? runtimeModels : null);
                    RememberProviderModel(switchConfig);
                    var edits = new List<(string Key, object Value)> { ("model_provider", selected.S("modelProvider")), ("model", selected.S("model")) };
                    if (selected.S("providerBaseUrl").Length > 0) edits.Add(("model_providers." + selected.S("modelProvider") + ".base_url", selected["providerBaseUrl"]));
                    if (selected.ContainsKey("reasoningEffort")) edits.Add(("model_reasoning_effort", selected["reasoningEffort"]));
                    if (selected.ContainsKey("serviceTier")) edits.Add(("service_tier", selected["serviceTier"]));
                    // 聚合模式下模型目录由 cc-switch 生成（含 ccs-* 编码 slug）；切到官方或普通 provider
                    // 必须同时清掉这个键，否则模型列表仍是聚合目录、选中项也没有代理解码。
                    var leavingAggregate = IsAggregateCatalog(await Config());
                    var officialTarget = CodexProviderModels.IsOfficial(targetProvider, switchConfig["model_providers"]?[targetProvider]);
                    if (!officialTarget) edits.Add(("model_catalog_json", CodexRuntimeCatalog.WriteProvider(folder, targetProvider, switchCatalog.A("data"), selected.S("model"))));
                    lock (gate) if (active.Count > 0) throw new CodexError("请先停止手机 Codex 任务再修改全局配置", 409);
                    var originalPath = Path.Combine(home, "config.toml");
                    var originalText = File.Exists(originalPath) ? await File.ReadAllTextAsync(originalPath) : null;
                    try {
                    if (leavingAggregate || officialTarget && switchConfig.S("model_catalog_json").Length > 0) {
                        lock (gate) if (active.Count > 0) throw new CodexError("请先停止手机 Codex 任务再修改全局配置", 409);
                        await CodexOfficialRouting.PrepareWorkspace(home, context.RequestAborted);
                    }
                    await EditConfig(edits.ToArray());
                    await RestartForProviderChange();
                    RememberProviderModel(await Config());
                    } catch {
                        if (rpc != null) await rpc.DisposeAsync();
                        if (originalText != null) await File.WriteAllTextAsync(originalPath, originalText);
                        else if (File.Exists(originalPath)) File.Delete(originalPath);
                        await Launch();
                        throw;
                    }
                    return Obj(("saved", true), ("left_aggregate", leavingAggregate));
                }
                finally { settingsLock.Release(); }
            }
            return await Models(context.RequestAborted);
        }
        if (p[0] == "sessions") {
            if (p.Length == 3 && p[2] is "fork" or "rewind" && method == "POST") return await MessageAction(p[1], p[2], body, context.RequestAborted);
            if (p.Length == 3 && p[2] == "pin" && method == "POST") {
                if (body["pinned"] is not JsonValue flag || !flag.TryGetValue<bool>(out var pinned)) throw new CodexError("pinned 必须为布尔值");
                await ReadThread(p[1], false); // Validate without acquiring a writer or resuming.
                sessionPins.Set(p[1], pinned);
                return Obj(("pinned", pinned));
            }
            if (p.Length == 3 && p[2] == "archive" && method == "POST") {
                if (body["archived"] is not JsonValue archiveFlag || !archiveFlag.TryGetValue<bool>(out var archived)) throw new CodexError("archived 必须为布尔值");
                await rpc.Call(archived ? "thread/archive" : "thread/unarchive", Obj(("threadId", p[1])));
                return Obj(("archived", archived));
            }
            if (p.Length == 3 && p[2] == "move" && method == "POST") {
                var projectId = body.S("projectId", "").Trim();
                if (projectId.Length > 120 || projectId.Contains('\n') || projectId.Contains('\r')) throw new CodexError("projectId 不合法");
                var update = Obj(("threadId", p[1]));
                update["projectId"] = projectId; // 空串 = 移出项目（官方接口语义）
                await rpc.Call("thread/metadata/update", update);
                // 官方索引不会跟着搬家：记下来，列表装配时按 id 回填，避免"移动 = 消失"。
                sessionMoves.Set(p[1], projectId);
                // 桌面端侧栏按它自己的 .codex-global-state.json 分组，不读 app-server 的 project_id，
                // 不同步这份状态就会出现"手机端移动成功、桌面端还在原项目"。
                var desktopSync = "failed";
                try { desktopSync = CodexDesktopProjects.SyncMove(home, p[1], projectId); }
                catch (Exception) { /* 桌面端状态不可写不应影响移动本身 */ }
                var thread = (await ReadThread(p[1], false))["thread"]!;
                return Obj(("session", Session(thread, await CodexProjects.CachedList(rpc))),
                    ("desktop_sync", desktopSync),
                    ("desktop_running", CodexDesktopProjects.DesktopRunning()));
            }
            if (p.Length == 3 && p[2] == "archived-state" && method == "GET") return ArchivedState(p[1]);
            if (p.Length == 3 && p[2] == "queue") return await Queue(p[1], method, body, context.RequestAborted);
            if (p.Length == 3 && p[2] == "takeover" && method == "POST") return await TakeoverSession(p[1], body, context.RequestAborted);
            if (p.Length == 3 && p[2] == "handover" && method == "POST") return await HandoverSession(p[1], body, context.RequestAborted);
            if (p.Length == 3 && p[2] == "active-run" && method == "GET") return await FindActiveRun(p[1], context.RequestAborted);
            if (p.Length == 3 && p[2] == "desktop-activity" && method == "GET") return await CodexDesktopActivity.Read(home, p[1], context.RequestAborted);
            if (p.Length == 1 && method == "GET") {
                var request = Obj(("limit", 50), ("sortKey", "updated_at"), ("sourceKinds", new JsonArray("cli", "vscode", "appServer")), ("modelProviders", new JsonArray()));
                if (context.Request.Query["cursor"].Count > 0) request["cursor"] = context.Request.Query["cursor"].ToString();
                var result = await rpc.Call("thread/list", request);
                // Pins must remain reachable even when their activity falls outside page one.
                if (context.Request.Query["cursor"].Count == 0) {
                    var visible = result.A("data").Select(thread => thread.S("id")).ToHashSet();
                    foreach (var id in sessionPins.Ids.Where(id => !visible.Contains(id))) {
                        context.RequestAborted.ThrowIfCancellationRequested();
                        try {
                            var pin = (await ReadThread(id, false))["thread"];
                            if (pin != null) result["data"]!.AsArray().Add(pin.DeepClone());
                        } catch (CodexError error) when (error.Status == 404 || error.Message.Contains("thread not found", StringComparison.OrdinalIgnoreCase)
                            || error.Message.Contains("no rollout found", StringComparison.OrdinalIgnoreCase)) {
                            sessionPins.Set(id, false);
                        }
                    }
                }
                _ = NotifyDesktop(result.A("data").Where(thread => thread.S("originator") is "chuckie_helper_mobile" or "remote_tool").Select(thread => thread.S("id")).ToArray());
                var projects = await CodexProjects.CachedList(rpc);
                // 官方语义：默认列表只含未归属会话；项目归属/存档的会话要按官方桌面端的方式分路查询后合并，
                // 否则移动过/存档过的会话会从列表里"消失"。
                CodexRpc listConnection = rpc;
                try { listConnection = await EnsureListRpc(); } catch (Exception) { }
                async System.Threading.Tasks.Task<JsonArray> ListPage(JsonObject request) {
                    try { return (await listConnection.Call("thread/list", request)).A("data"); }
                    catch (CodexError error) when (error.Status == 400 || error.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)) { return new JsonArray(); }
                    catch (Exception) { return new JsonArray(); }
                }
                foreach (var project in projects) {
                    var projectId = project.S("id");
                    if (projectId.Length == 0) continue;
                    var page = await ListPage(Obj(("limit", 50), ("projectId", projectId)));
                    foreach (var thread in page) result["data"]!.AsArray().Add(thread.DeepClone());
                }
                // 桌面端关闭时把没生效的移动补写到它自己的状态文件（它运行时会覆盖，写了也白写）。
                if (context.Request.Query["cursor"].Count == 0
                    && sessionMoves.Entries.Length > 0
                    && DateTime.UtcNow - lastDesktopSyncAttempt > TimeSpan.FromSeconds(60)) {
                    lastDesktopSyncAttempt = DateTime.UtcNow;
                    try {
                        if (!CodexDesktopProjects.DesktopRunning()) CodexDesktopProjects.SyncPending(home, sessionMoves.Entries);
                    } catch (Exception) { /* 桌面端状态同步失败不影响列表 */ }
                }
                // 移动过的会话不在任何分路结果里（见 CodexSessionMoves 注释），按 id 补回。
                if (context.Request.Query["cursor"].Count == 0) {
                    var listed = result.A("data").Select(thread => thread.S("id")).ToHashSet();
                    foreach (var id in sessionMoves.Ids.Where(id => !listed.Contains(id))) {
                        context.RequestAborted.ThrowIfCancellationRequested();
                        try {
                            var moved = (await ReadThread(id, false))["thread"];
                            if (moved != null) result["data"]!.AsArray().Add(moved.DeepClone());
                        } catch (CodexError error) when (error.Status == 404 || error.Message.Contains("thread not found", StringComparison.OrdinalIgnoreCase)
                            || error.Message.Contains("no rollout found", StringComparison.OrdinalIgnoreCase)) {
                            sessionMoves.Remove(id);
                        } catch (Exception) { /* 单条回填失败不影响整表 */ }
                    }
                }
                // 官方 {"archived": true} 查询对刚存档的会话不可见（物化滞后且翻页也不含），
                // 改为直读同一 state db 的 archived 行（同源数据，即时准确）。
                foreach (var archivedRow in ArchivedSessionRows(projects)) result["data"]!.AsArray().Add(archivedRow.DeepClone());
                var archivedIds = result.A("data").Where(t => t.S("archived") == "true").Select(t => t.S("id")).ToHashSet();
                var threads = result.A("data").Where(t => t.S("id").Length > 0).GroupBy(t => t.S("id")).Select(group => group.First()).ToArray();
                var previews = LatestSessionPreview.Read(Path.Combine(home, "thread_history_1.sqlite"), threads.Select(thread => thread.S("id")), true);
                var unique = threads.Select(thread => {
                    var row = Session(thread, projects);
                    if (archivedIds.Contains(thread.S("id"))) row["archived"] = true;
                    if (previews.TryGetValue(thread.S("id"), out var text)) { row["latest_user_message"] = text; row["preview"] = text; }
                    var continuation = CodexPreviewRollout.Read(home, thread.S("id"), thread.S("path"));
                    if (continuation.Length > 0) { row["latest_user_message"] = continuation; row["preview"] = continuation; }
                    return (JsonNode)row;
                });
                // 排序只认真实消息活动（最后一条用户/助手消息），不能按 app-server 的 updated_at：
                // Codex 桌面端仅打开查看会话也会刷新它，旧会话会被顶到新会话前面。
                static long ActiveKey(JsonNode row) {
                    if (row["last_active"] is JsonValue value) {
                        if (value.TryGetValue<long>(out var ms)) return ms;
                        if (value.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, out var at)) return at.ToUnixTimeMilliseconds();
                    }
                    return 0;
                }
                return Obj(("data", new JsonArray(unique.OrderByDescending(ActiveKey).ToArray())), ("next_cursor", result["nextCursor"]), ("has_more", result.S("nextCursor").Length > 0));
            }
            if (p.Length == 1) {
                return await CreateSession(body);
            }
            var session = p[1];
            if (p.Length == 3 && p[2] == "permissions") {
                if (method == "POST") {
                    context.RequestAborted.ThrowIfCancellationRequested();
                    // Validate the target without resuming or interrupting its writer.
                    await ReadThread(session, false, context.RequestAborted);
                    sessionPermissions.Set(session, body.S("mode"));
                    return Obj(("mode",sessionPermissions.Get(session)),("applies_to","next_turn"));
                } else if (method != "GET") throw new CodexError("不支持的请求方式", 405);
                var info=await ReadThread(session,false,context.RequestAborted);
                var rollout=CodexRolloutSnapshot.Read(home,RolloutPath(info["thread"]));
                var actual=CodexPermissionState.Describe(rollout["permissions"],"last_turn",
                    rollout.B("running")?"本轮实际权限（原生会话记录）":"最近一轮实际权限（原生会话记录）");
                JsonObject initial;lock(gate)loaded.TryGetValue(session,out initial);
                actual??=CodexPermissionState.Describe(initial,"native_session","会话创建或恢复时的原生权限");
                JsonObject defaults=null;
                if(actual==null)defaults=CodexPermissionState.Configuration(await Config(context.RequestAborted));
                return Obj(("mode", sessionPermissions.Get(session)), ("applies_to", "next_turn"),
                    ("current",actual),("configuration",defaults));
            }
            if (p.Length == 3 && p[2] == "compact" && method == "POST") return await CompactSession(session, context.Request.Headers["Idempotency-Key"].ToString());
            if (p.Length == 3 && p[2] == "context") {
                var rolloutPath = CodexPreviewRollout.LatestPath(home, session, "");
                var thread = rolloutPath.Length > 0 ? Obj(("id", session), ("path", rolloutPath)) : (await ReadThread(session, false, context.RequestAborted))["thread"]!;
                var detail = CodexSessionDetails.Read(home, RolloutPath(thread));
                lock (gate) if (contexts.TryGetValue(session, out var current)) detail["context"] = current.DeepClone();
                detail["control"] = SessionControl(thread);
                detail["title"] = thread["name"]?.DeepClone();
                return detail;
            }
            if (p.Length == 2 && method == "GET") {
                var selection = await SessionSelection(session);
                var result = await ReadThread(session, false, context.RequestAborted);
                var thread = result["thread"]!; var model = CodexRollout.LastModel(home, RolloutPath(thread)); var provider = thread.S("modelProvider");
                lock (gate) if (loaded.TryGetValue(session, out var current)) {
                    if (model.Length == 0) model = current.S("model");
                    if (provider.Length == 0) provider = current.S("modelProvider");
                }
                if (selection != null) { model = selection.S("model", model); provider = selection.S("modelProvider", provider); }
                var info = Session(thread); info["model"] = model; info["provider"] = provider;
                var tuning = CodexRollout.LastSettings(home, RolloutPath(thread));
                if (selection != null) tuning = selection.DeepClone().AsObject();
                info["reasoning_effort"] = tuning["reasoningEffort"]?.DeepClone(); info["service_tier"] = tuning["serviceTier"]?.DeepClone();
                var detail = CodexSessionDetails.Read(home, RolloutPath(thread)); info["context"] = detail["context"]?.DeepClone();
                info["usage"] = detail["usage"]?.DeepClone(); info["question"] = detail["question"]?.DeepClone();
                info["control"] = SessionControl(thread);
                info["title_generation"] = titles.State(session);
                return Obj(("session", info));
            }
            if (p.Length == 2 && method == "PATCH") {
                await settingsLock.WaitAsync();
                try { await rpc.Call("thread/name/set", Obj(("threadId", session), ("name", body.S("title")))); titles.Manual(session); }
                finally { settingsLock.Release(); }
                return Obj(("session", Obj(("id", session), ("title", body.S("title")))));
            }
            if (p.Length == 2 && method == "POST" && body.S("action") == "handover") {
                // 会话级转交：不依赖 run——空闲会话也可能挂着 idle writer（thread/resume 后未释放），
                // 桌面因此显示「已在另一个应用中打开」。进行中的轮先中断，再释放 bridge 持有的连接。
                var run = active.GetValueOrDefault(session);
                if (run != null && runs[run].S("status") == "started" && runs[run].S("owner") != "desktop") {
                    var turnId = runs[run].S("turn_id");
                    if (turnId.Length > 0) {
                        try { await Runtime(session).Call("turn/interrupt", Obj(("threadId", session), ("turnId", turnId))); }
                        catch (CodexError) { /* Already interrupted or the runtime is gone; the wait below settles it. */ }
                        for (var waited = 0; waited < 40; waited++) {
                            await Task.Delay(250, context.RequestAborted);
                            lock (gate) if (!active.ContainsKey(session)) break;
                            if (context.RequestAborted.IsCancellationRequested) break;
                        }
                    }
                    lock (gate) { if (runs[run].S("status") == "started") { runs[run]!["status"] = "interrupted"; Persist(); } active.Remove(session); }
                }
                await ReleaseSessionCore(session);
                await desktopSync.NotifyAvailable(new[] { session });
                return Obj(("released", true));
            }
            if (p.Length == 3 && p[2] == "delete") {
                await settingsLock.WaitAsync();
                try {
                    lock (gate) if (active.ContainsKey(session)) throw new CodexError("运行中的会话不可删除", 409);
                    await ReleaseSessionCore(session);
                    await rpc.Call("thread/delete", Obj(("threadId", session)));
                    sessionPins.Set(session, false);
                    sessionPermissions.Remove(session);
                    sessionMoves.Remove(session);
                    lock (gate) { sessionOverrides.Remove(session); PersistModels(); }
                    await desktopSync.NotifyRemoved(new[] { session });
                    return Obj(("deleted", true));
                } finally { settingsLock.Release(); }
            }
            if (p.Length == 3 && p[2] == "model") {
                await settingsLock.WaitAsync();
                try {
                    lock (gate) if (active.ContainsKey(session)) throw new CodexError("请先停止任务再切换模型", 409);
                    CodexSessionModelSelection.RequireCurrentRequest(body, await Config());
                    var sessionCatalog = await ProviderCatalog(body.S("provider"), context.RequestAborted, session);
                    var selection = CodexModelSettings.Validate(body, sessionCatalog,
                        body.S("provider") == (await Config()).S("model_provider", "openai") ? (await rpc.Call("model/list", new(), context.RequestAborted)).A("data") : null);
                    var request = await ResumeSessionRequest(session, applySelection: false); CodexModelSettings.ApplyResume(request, selection);
                    try {
                        // config/batchWrite reloads its own connection only. An idle
                        // session runtime may predate the newly added provider/key.
                        await ReleaseSessionCore(session);
                        // 跨 Provider 切换: codex 会拿 rollout 记录的 provider 和当前 provider 比对并拒绝,
                        // 这里先把会话归属改写到目标 Provider(备份原文件), 再恢复。
                        var recordedThread = (await ReadThread(session, false))["thread"]!;
                        if (recordedThread.S("modelProvider") is { Length: > 0 } recorded && recorded != selection.S("modelProvider")) {
                            CodexRollout.RehomeProvider(home, RolloutPath(recordedThread), selection.S("modelProvider"));
                            CodexThreadProvider.Rehome(home, session, selection.S("modelProvider"), selection.S("model"));
                        }
                        var resumed = await (await EnsureRuntime(session, selection)).Call("thread/resume", request);
                        lock (gate) loaded[session] = resumed;
                        if (File.Exists(resumed["thread"].S("path"))) await ReleaseSessionCore(session);
                    }
                    catch (CodexError error) when (error.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)) {
                        await ReleaseSessionCore(session);
                        var thread = (await ReadThread(session, false))["thread"]!;
                        if (thread["status"].S("type") == "active" || CodexRollout.IsRunning(home, RolloutPath(thread))) throw new CodexError("请等待当前任务结束后修改模型设置", 409);
                        if (thread.S("modelProvider") != selection.S("modelProvider")) throw new CodexError("该会话由桌面端管理，请在桌面切换 Provider；手机可修改模型、思考程度和速度", 409);
                    }
                    selection["selectedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    lock (gate) { sessionOverrides[session] = selection; PersistModels(); }
                    return Obj(("model", selection["model"]), ("provider", selection["modelProvider"]), ("reasoning_effort", selection["reasoningEffort"]), ("service_tier", selection["serviceTier"]));
                } finally { settingsLock.Release(); }
            }
            if (p.Length == 4 && p[2] == "tools" && method == "GET") {
                var offset = int.TryParse(context.Request.Query["offset"], out var parsedOffset) ? parsedOffset : 0;
                var cached = ToolHistoryCache.Read("codex", session, p[3], offset, true);
                if (cached != null) return cached;
                var thread = (await ReadThread(session, true))["thread"];
                CodexToolHistory.Populate(thread, session, home);
                return ToolHistoryCache.Read("codex", session, p[3], offset, false) ?? throw new CodexError("该轮记录已变化或不再存在，请刷新会话", 404);
            }
            if (p.Length == 3 && p[2] == "messages") {
                var limit = int.TryParse(context.Request.Query["limit"], out var requestedLimit) ? Math.Clamp(requestedLimit, 1, 500) : 100;
                var from = context.Request.Query["from_id"].FirstOrDefault(); var older = context.Request.Query["older_before"].FirstOrDefault();
                var windowKey = $"{limit}|{from}|{older}";
                if (CachedMessages(session, windowKey) is { } cached) return cached;
                var before = CodexHistoryFileStamp.Capture(CodexPreviewRollout.LatestPath(home, session, ""));
                var result = await ReadThreadTurnsPaged(session, context.RequestAborted, new CodexHistoryWindow(limit, from, older)); var rows = new JsonArray();
                CodexToolHistory.Populate(result["thread"], session, home);
                var times = CodexMessageTimes.Read(home, session);
                var source = CodexRolloutMessageTimes.ReadSession(home, session, result["thread"].S("path"));
                Dictionary<string, string> primaryRequestKeys;
                lock (gate) primaryRequestKeys = runs.Select(entry => (state: entry.Value, key: entry.Value.S("key")))
                    .Where(entry => entry.state.S("session_id") == session && entry.state.S("turn_id").Length > 0 &&
                        entry.state.S("question_reply_id").Length == 0 && entry.key.Length > 0)
                    .GroupBy(entry => entry.state.S("turn_id"))
                    .Where(group => group.Select(entry => entry.key).Distinct().Count() == 1)
                    .ToDictionary(group => group.Key, group => group.First().key);
                long position = 0;
                foreach (var turn in result["thread"].A("turns")) {
                var firstRow = rows.Count;
                foreach (var item in turn.A("items")) {
                    var kind = item.S("type");
                    if(kind == "contextCompaction") {
                        // Keep the native item at its original position, even without a timestamp.
                        var completed = source.Resolve(item.S("id"), "system", "", ref position, out var compactedAt);
                        rows.Add(Obj(("id", MessageId(item.S("id"))), ("role", "system"), ("type", "contextCompaction"),
                            ("timestamp", completed ? (object)compactedAt : times.TryGetValue(item.S("id"), out var storedTime) ? storedTime : null),
                            ("content", completed || turn.S("status") == "completed" ? "上下文压缩完成" : "上下文压缩"),
                            ("turn_id", turn.S("id")), ("editable", false)));
                        continue;
                    }
                    if(kind is not ("userMessage" or "agentMessage"))continue;
                    var role=kind=="userMessage"?"user":"assistant";
                    var firstUser = role == "user" && ReferenceEquals(item, turn.A("items").FirstOrDefault(candidate => candidate.S("type") == "userMessage"));
                    var requestKey = role == "user" ? CodexRunAttachments.RequestKey(item) : "";
                    if (firstUser && requestKey.Length == 0) primaryRequestKeys.TryGetValue(turn.S("id"), out requestKey);
                    var text=role=="user"?string.Join('\n',item.A("content").Where(c=>c.S("type")=="text").Select(c=>c.S("text"))):item.S("text");
                    object timestamp=source.Resolve(item.S("id"),role,text,ref position,out var nativeTime)?nativeTime:
                        times.TryGetValue(item.S("id"),out var exact)?exact:null;
                    JsonArray attachedIds = null;
                    if (role == "user" && !string.IsNullOrEmpty(requestKey)) lock (gate) {
                        attachedIds = CodexRunAttachments.Read(runs,session,requestKey);
                    }
                    rows.Add(Obj(("id",MessageId(item.S("id"))),("native_item_id",item.S("id")),("role",role),("timestamp",timestamp),("content",text),("phase",role=="assistant"?item.S("phase"):null),
                        ("turn_id", turn.S("id")), ("client_request_id", requestKey), ("attachment_ids", attachedIds), ("editable", firstUser), ("citations", role == "assistant" ? CodexCitations.Read(item) : null)));
                }
                var toolCount = turn.A("items").Count(item => item.S("type") is
                    "commandExecution" or "fileChange" or "mcpToolCall" or "dynamicToolCall" or "webSearch" or "imageView" or "imageGeneration" or "collabAgentToolCall");
                if (toolCount > 0 && turn.S("status") is "completed" or "failed" or "interrupted") {
                    var last = rows.Skip(firstRow).LastOrDefault();
                    var summary = ToolHistoryCache.Summary(turn.S("id"), CodexToolHistory.Tools(turn), last?["timestamp"]);
                    summary["turn_id"] = turn.S("id"); rows.Add(summary);
                }
                }
                var payload = Obj(("data", rows), ("has_more", result["thread"].B("history_partial")));
                CacheMessages(session, result["thread"], payload, before, windowKey);
                return payload;
            }
        }
        if (p[0] == "runs") {
            if (path == "runs/lookup" && method == "GET") {
                var key = context.Request.Query["key"].ToString();
                if (!Regex.IsMatch(key, "^[a-zA-Z0-9_-]{16,120}$")) throw new CodexError("无效的请求标识");
                string pendingId; lock (gate) pendingId = runs.FirstOrDefault(entry => entry.Value.S("key") == key).Key;
                if (pendingId != null && handoff.Contains(pendingId)) {
                    var live = await handoff.Read(pendingId, context.RequestAborted);
                    return Obj(("found", true), ("run_id", pendingId), ("status", live.S("status")), ("session_id", live.S("session_id")));
                }
                string foundId; lock (gate) foundId = runs.FirstOrDefault(entry => entry.Value.S("key") == key).Key;
                if (foundId != null) {
                    var found = await ReconcileRun(foundId, context.RequestAborted);
                    return Obj(("found", true), ("run_id", foundId), ("status", found.S("status")),
                        ("delivery", RunDelivery(found)), ("session_id", found.S("session_id")));
                }
                lock (gate) {
                    var steering = runs.Where(entry => entry.Value?["steering_requests"]?[key] != null).Take(2).ToArray();
                    if (steering.Length != 1) return Obj(("found", false));
                    var receipt = steering[0].Value["steering_requests"][key];
                    var status = receipt.S("status");
                    return Obj(("found", true), ("kind", "steering"), ("run_id", steering[0].Key),
                        ("session_id", steering[0].Value.S("session_id")), ("status", status),
                        ("delivery", status == "accepted" ? "accepted" : status == "rejected" ? "rejected" : "unknown"));
                }
            }
            if (p.Length == 1) return await StartRun(body, context.Request.Headers["Idempotency-Key"].ToString(), context.RequestAborted);
            var state = await ReconcileRun(p[1], context.RequestAborted);
            if (p.Length == 2) {
                if (state.S("owner") == "desktop" && state.S("status") == "started" && state.S("turn_id").Length > 0) {
                    var observed = await CodexDesktopActivity.Read(home, state.S("session_id"), context.RequestAborted);
                    if (observed.B("available") && (observed.S("activity_id") != state.S("turn_id") || !observed.B("running"))) {
                        // The tracked desktop turn ended or a newer one replaced it. Never keep its old timer alive.
                        var known = observed["turn_statuses"].S(state.S("turn_id"));
                        // A still-running tracked turn only means the snapshot ordering has not
                        // caught up yet; treat a missing status as unknown only when idle.
                        var finished = known is "completed" or "failed" or "interrupted" ? known
                            : known == "inProgress" || observed.B("running") ? "started" : "acceptance_unknown";
                        lock (gate) {
                            if (runs[p[1]].S("status") == "started") {
                                runs[p[1]]!["status"] = finished;
                                if (finished == "acceptance_unknown") runs[p[1]]!["error"] = "桌面已进入另一轮任务，原轮次结果不在当前快照中，请查看会话历史核对";
                                if (active.GetValueOrDefault(state.S("session_id")) == p[1]) active.Remove(state.S("session_id"));
                                Persist();
                            }
                            state = runs[p[1]]!.DeepClone().AsObject();
                        }
                    }
                }
                state["runtime"] = Obj(("model", state.S("model")), ("provider", state.S("provider"))); return state;
            }
            if (p[2] == "stop") {
                if (state.S("status") == "started" && state.S("owner") == "desktop") await desktopSync.StopCompact(state.S("session_id"));
                else if (state.S("turn_id").Length > 0 && state.S("status") == "started") await Runtime(state.S("session_id")).Call("turn/interrupt", Obj(("threadId", state.S("session_id")), ("turnId", state.S("turn_id"))));
                return Obj(("stop_requested", state.S("status") == "started"), ("stopped", state.S("status") is not ("started" or "submitting")));
            }
            if (p[2] == "handover") {
                // 放弃手机端所有权，把会话还给桌面 Codex App：中断进行中的轮（codex 的 writer
                // 锁在 app-server 进程上，turn 跑完前任何客户端都无法写入），然后释放 bridge 持有的
                // 会话连接——锁随进程消失，桌面立即能打开该会话继续。
                if (state.S("status") == "started" && state.S("turn_id").Length > 0 && state.S("owner") != "desktop") {
                    try { await Runtime(state.S("session_id")).Call("turn/interrupt", Obj(("threadId", state.S("session_id")), ("turnId", state.S("turn_id")))); }
                    catch (CodexError) { /* Already interrupted or the runtime is gone; the wait below settles it. */ }
                    for (var waited = 0; waited < 40; waited++) {
                        await Task.Delay(250, context.RequestAborted);
                        lock (gate) if (!active.ContainsKey(state.S("session_id"))) break;
                        if (context.RequestAborted.IsCancellationRequested) break;
                    }
                }
                await ReleaseSessionCore(state.S("session_id"));
                lock (gate) { active.Remove(state.S("session_id")); }
                await desktopSync.NotifyAvailable(new[] { state.S("session_id") });
                return Obj(("released", true), ("interrupted", state.S("status") == "started"));
            }
            if (p[2] == "approval") {
                var key = body.S("request_id"); ApprovalRequest saved;
                lock (gate) {
                    if (runs[p[1]].A("answered_approvals").Any(value => value?.ToString() == key)) return Obj(("accepted", true), ("replayed", true));
                    if (!approvals.TryGetValue(key, out saved) || saved.Run != p[1] || saved.Session != state.S("session_id") ||
                        (state.S("owner") == "desktop") != (saved.Origin == null) ||
                        saved.Origin != null && !ReferenceEquals(saved.Origin, sessionRpcs.GetValueOrDefault(saved.Session) ?? rpc))
                        throw new CodexError("审批已过期", 409);
                    if (!replyingApprovals.Add(key)) throw new CodexError("正在发送该回答，请稍候", 409);
                }
                try {
                var request = saved.Message;
                var answer = CodexApproval.Answer(request, body);
                if (state.S("owner") == "desktop") await desktopSync.Reply(state.S("session_id"), request, answer);
                else await saved.Origin.Write(Obj(("id", request["id"]), ("result", answer)));
                lock (gate) {
                    approvals.Remove(key);
                    var current = runs[p[1]]!.AsObject();
                    if (current["approval"].S("request_id") == key) current.Remove("approval");
                    var answered = current.A("answered_approvals"); answered.Add(key); current["answered_approvals"] = answered.DeepClone(); Persist();
                }
                return Obj(("accepted", true));
                } finally { lock (gate) replyingApprovals.Remove(key); }
            }
            if (p[2] == "steer") {
                await settingsLock.WaitAsync(context.RequestAborted);
                try {
                    context.RequestAborted.ThrowIfCancellationRequested();
                    state = await ReconcileRun(p[1]);
                    if (state.S("status") != "started" || state.S("kind") == "compact") throw new CodexError("原任务已结束或连接已释放，本次插话未写入。请刷新后作为新消息发送。", 409, "run_stale");
                    var key = context.Request.Headers["Idempotency-Key"].ToString();
                    if (!Regex.IsMatch(key, "^[a-zA-Z0-9_-]{16,120}$")) throw new CodexError("插话需要唯一请求标识");
                    if (body.S("session_id").Length > 0 && body.S("session_id") != state.S("session_id")) throw new CodexError("附件不属于当前任务的会话");
                    var input = CodexAttachmentInput.Build(body.S("input"), body.A("attachment_paths"), settings.S("attachments"), state.S("session_id"));
                    var fingerprint = Hash(body.ToJsonString());
                    JsonObject record;
                    context.RequestAborted.ThrowIfCancellationRequested();
                    lock (gate) {
                        var requests = runs[p[1]]!["steering_requests"] as JsonObject;
                        if (requests == null) runs[p[1]]!["steering_requests"] = requests = new();
                        if (requests[key] != null) {
                            if (requests[key].S("fingerprint") != fingerprint) throw new CodexError("相同插话标识内容不一致", 409);
                            if (requests[key].S("status") != "accepted") throw new CodexError("上次插话结果未确认，请核对历史；不会再次发送", 409);
                            return Obj(("accepted", true), ("replayed", true));
                        }
                        requests[key] = record = Obj(("fingerprint", fingerprint), ("status", "dispatching"), ("attachment_ids", body.A("attachment_ids"))); Persist();
                        messageSnapshots.Remove(state.S("session_id"));
                    }
                    try {
                        context.RequestAborted.ThrowIfCancellationRequested();
                        if (state.S("owner") == "desktop") await desktopSync.SteerTurn(state.S("session_id"), input, key);
                        else try { await Runtime(state.S("session_id")).Call("turn/steer", Obj(("threadId", state.S("session_id")), ("expectedTurnId", state.S("turn_id")), ("input", input), ("clientUserMessageId", key))); }
                        catch (CodexError error) {
                            if (error.Message.Contains("thread not found", StringComparison.OrdinalIgnoreCase)) {
                                lock (gate) { CodexRunRecovery.Recover(runs[p[1]]!.AsObject(), false); active.Remove(state.S("session_id")); loaded.Remove(state.S("session_id")); Persist(); }
                                throw new CodexError("原任务连接已释放，本次插话未写入。请刷新后作为新消息发送。", 409, "run_stale");
                            }
                            throw TranslateBusyThread(state.S("session_id"), error);
                        }
                        lock (gate) { record["status"] = "accepted"; Persist(); }
                    } catch (Exception error) { lock (gate) { record["status"] = error is CodexError { Delivery: "rejected" } ? "rejected" : "unconfirmed"; Persist(); } throw; }
                    return Obj(("accepted", true));
                } finally { settingsLock.Release(); }
            }
        }
        throw new CodexError("不支持的 Codex 操作", 404);
    }
    private async Task Serve(HttpContext context) {
        var supplied = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()); var expected = Encoding.UTF8.GetBytes("Bearer " + settings.S("token"));
        if (!CryptographicOperations.FixedTimeEquals(supplied, expected)) { context.Response.StatusCode = 401; return; }
        var tracked = false;
        try {
            var path = context.Request.Path.Value!.Trim('/');
            if (path == "maintenance/shutdown" && HttpMethods.IsPost(context.Request.Method)) {
                if (!maintenance.TryBeginShutdown(() => {
                    lock (gate) return active.Count > 0 || handoff.HasPending || warmup.BlocksMaintenance || runs.Any(pair => RemoteTool.Updates.UpdateContract.RunBlocksMaintenance(pair.Value));
                })) throw new CodexError("Codex 有运行中、排队或待确认任务，请等待空闲", 409, "bridge_busy", "rejected");
                // Resolve before request completion; the request scope is unavailable inside OnCompleted.
                var lifetime = context.RequestServices.GetRequiredService<IHostApplicationLifetime>();
                context.Response.OnCompleted(() => { lifetime.StopApplication(); return Task.CompletedTask; });
                await context.Response.WriteAsJsonAsync(new { accepted = true }); return;
            }
            if (path != "health") {
                if (!maintenance.TryEnter()) throw new CodexError("Codex 正在维护，请稍后重连", 503, "bridge_updating", "rejected");
                tracked = true;
            }
            if (await handoff.Forward(context, path)) return;
            // Account reads and login capture use isolated credentials; they must not
            // stop or depend on a task owned by the current inference app-server.
            if (path != "health" && path != "usage" && !path.StartsWith("accounts", StringComparison.Ordinal) && !path.StartsWith("workspaces", StringComparison.Ordinal)) await EnsureConnection();
            if (Regex.IsMatch(path, "^runs/[a-zA-Z0-9_-]+/events$")) { await Stream(context, path.Split('/')[1]); return; }
            if (context.Request.ContentLength > 2 * 1024 * 1024) throw new CodexError("请求过大", 413);
            var body = context.Request.ContentLength is > 0 ? (await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted))!.AsObject() : new JsonObject();
            var value = await Route(context, body); await context.Response.WriteAsJsonAsync(value, context.RequestAborted);
        } catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (CodexError error) when (!context.Response.HasStarted) { context.Response.StatusCode = error.Status; await context.Response.WriteAsJsonAsync(new { message = error.Message, code = error.Code, delivery = error.Delivery }); }
        catch (Exception) when (!context.Response.HasStarted) { context.Response.StatusCode = 503; await context.Response.WriteAsJsonAsync(new { message = "本机 Codex 处理失败；任务不会自动重发" }); }
        finally { if (tracked) maintenance.Leave(); }
    }
    private async Task Stream(HttpContext context, string run) {
        await ReconcileRun(run, context.RequestAborted);
        context.Response.ContentType = "text/event-stream"; context.Response.Headers.CacheControl = "no-store";
        long.TryParse(context.Request.Headers["Last-Event-ID"], out var last);
        last = Math.Max(0, last);
        while (!context.RequestAborted.IsCancellationRequested) {
            List<JsonObject> batch; bool done;
            lock (gate) { batch = events.GetValueOrDefault(run)?.Where(e => e.L("seq") > last).Select(e => e.DeepClone().AsObject()).ToList() ?? new(); done = runs[run].S("status") is "completed" or "failed" or "interrupted" or "acceptance_unknown"; }
            if (batch.Count > 0 && CodexEventReplayGap.Marker(last, batch[0].L("seq")) is { } gap) {
                await context.Response.WriteAsync("id: " + gap.L("seq") + "\ndata: " + gap.ToJsonString() + "\n\n", context.RequestAborted);
                last = gap.L("seq");
            }
            foreach (var value in batch) { await context.Response.WriteAsync("id: " + value.L("seq") + "\ndata: " + value.ToJsonString() + "\n\n", context.RequestAborted); last = value.L("seq"); }
            await context.Response.WriteAsync(": keepalive\n\n", context.RequestAborted); await context.Response.Body.FlushAsync(context.RequestAborted);
            if (done) return; await Task.Delay(1000, context.RequestAborted);
        }
    }
    public static async Task RunAsync(string config) {
        await using var agent = new CodexAgent(config); await agent.Launch(); agent.accounts.List();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = Array.Empty<string>(), ContentRootPath = Path.GetDirectoryName(config) });
        builder.Logging.ClearProviders(); builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        var app = builder.Build(); app.Run(agent.Serve); await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Atomic(Path.Combine(Path.GetDirectoryName(config)!, "status.json"), Obj(("port", new Uri(address).Port), ("pid", Environment.ProcessId)));
        _ = agent.handoff.Retire();
        await app.WaitForShutdownAsync();
    }
    public async ValueTask DisposeAsync() {
        warmupShutdown.Cancel();
        await warmupTask;
        warmup.Dispose(); warmupShutdown.Dispose();
        handoff.Dispose();
        foreach (var id in sessionRpcs.Keys.ToArray()) await ReleaseSessionCore(id);
        if (loginRpc != null) await loginRpc.DisposeAsync(); if (rpc != null) await rpc.DisposeAsync();
    }
}
