using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using SQLite;

namespace RemoteTool.WebApi.Services;

/// <summary>Read-only observation of turns owned by CLI, TUI, gateway or another API client.</summary>
public sealed class HermesSessionActivity(IConfiguration configuration)
{
    public string DatabasePath {
        get {
            var home = new HermesProfiles(configuration).Home;
            return Path.Combine(home, "state.db");
        }
    }
    public JsonObject Read(string id) => ReadDatabase(DatabasePath, new[] { id }, true).GetValueOrDefault(id) ?? Unknown(id);
    public IReadOnlyDictionary<string, JsonObject> ReadMany(IEnumerable<string> ids) => ReadDatabase(DatabasePath, ids, false);
    public IReadOnlyList<string> ActiveRunCandidates(string id) => ReadActiveRunCandidates(Path.Combine(Path.GetDirectoryName(DatabasePath)!, "runs_idempotency.db"), id);
    public IReadOnlyList<string> UnknownRunCandidates(string id) => ReadUnknownRunCandidates(DatabasePath, id);

    internal static IReadOnlyList<string> ReadUnknownRunCandidates(string database, string id) {
        if (!Regex.IsMatch(id ?? "", "^[a-zA-Z0-9_-]{1,160}$") || !File.Exists(database)) return Array.Empty<string>();
        try {
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            return db.Query<NativeRunRow>("SELECT request_id AS run_id FROM session_admissions WHERE target_session_id=? " +
                "AND principal_id='api' AND status='unknown' ORDER BY seq LIMIT 3", id)
                .Select(row => row.Id).Where(run => Regex.IsMatch(run ?? "", "^[a-zA-Z0-9_-]{1,160}$")).Distinct().ToArray();
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) {
            return Array.Empty<string>();
        }
    }

    public JsonNode PresentMessageEditability(JsonNode document) {
        if (document?["data"] is not JsonArray data) return document;
        var rows = data.OfType<JsonObject>().Where(row => row["role"]?.ToString() == "user").ToArray();
        var flags = ReadMessageEditability(DatabasePath, rows.Select(row => long.TryParse(row["id"]?.ToString(), out var id) ? id : 0));
        foreach (var row in rows)
            if (long.TryParse(row["id"]?.ToString(), out var id) && flags.TryGetValue(id, out var editable) && row["editable"]?.ToString() != "false")
                row["editable"] = editable;
        return document;
    }

    /**
     * Hermes 压缩会删掉旧消息、并把存活消息的时间戳整批改写成压缩时刻（微秒递增）。
     * 这里按 display_order 还原原始位置：标出时间戳不可信的消息，并在真正发生压缩的位置
     * 插入一条 system 提示，而不是在列表顶部挂一条横幅。
     */
    public void AnnotateHistory(string session, JsonObject document) {
        if (document?["data"] is not JsonArray data || data.Count == 0) return;
        var rows = ReadTimeline(session);
        if (rows.Count == 0) return;
        var active = rows.Where(row => row.Active == 1).ToList();
        var liveUids = active.Select(row => row.MessageUid).Where(uid => !string.IsNullOrEmpty(uid)).ToHashSet(StringComparer.Ordinal);
        var omitted = rows.Where(row => row.Active == 0 && (string.IsNullOrEmpty(row.MessageUid) || !liveUids.Contains(row.MessageUid))).ToList();
        // 时间戳批量改写检测：同一批内相邻间隔 <50ms 且连续 3 条以上。
        var estimated = new HashSet<long>();
        var ordered = active.OrderBy(row => row.DisplayOrder).ToList();
        for (var start = 0; start < ordered.Count;) {
            var stop = start + 1;
            while (stop < ordered.Count && ordered[stop].Timestamp - ordered[stop - 1].Timestamp is > 0 and < 0.05) stop++;
            if (stop - start >= 3) foreach (var row in ordered.Skip(start).Take(stop - start)) estimated.Add(row.Id);
            start = stop;
        }
        var present = new Dictionary<long, string>();
        foreach (var row in data.OfType<JsonObject>()) {
            if (!long.TryParse(row["id"]?.ToString(), out var id)) continue;
            var meta = active.FirstOrDefault(item => item.Id == id);
            if (meta == null) continue;
            if (string.IsNullOrEmpty(row["message_uid"]?.ToString()) && !string.IsNullOrEmpty(meta.MessageUid))
                row["message_uid"] = meta.MessageUid;
            row["display_order"] = meta.DisplayOrder;
            if (estimated.Contains(id)) row["time_estimated"] = true;
            present[meta.DisplayOrder] = "row";
        }
        // 被压缩掉却仍是完整对话的 user/assistant 消息补回来（工具输出仍由汇总行代替）。
        var restored = 0;
        // 只补回"被压缩掉"的消息（compacted=1）。回退/撤回（rewind）作废的消息在客户端里也不再显示，
        // 这里补回来会让人看到已经撤掉的内容。
        foreach (var row in omitted.Where(item => item.Compacted == 1 && item.Role is ("user" or "assistant") && !string.IsNullOrWhiteSpace(item.Content)).OrderBy(item => item.DisplayOrder)) {
            var text = DecodeText(row.Content);
            if (text.Length == 0) continue;
            var item = new JsonObject {
                ["id"] = row.Id, ["role"] = row.Role, ["content"] = text, ["timestamp"] = row.Timestamp,
                ["display_order"] = row.DisplayOrder, ["message_uid"] = row.MessageUid, ["compacted"] = true
            };
            var index = data.Count;
            for (var at = 0; at < data.Count; at++) {
                if (data[at] is JsonObject other && long.TryParse(other["display_order"]?.ToString(), out var order) && order > row.DisplayOrder) { index = at; break; }
            }
            data.Insert(index, item);
            present[row.DisplayOrder] = "row";
            restored++;
        }
        // 只有 Hermes 自己写了压缩摘要（[PRIOR CONTEXT]）才提示压缩，并插在摘要所在位置；
        // 回退/重写留下的 inactive 行不冒充压缩。
        var summary = rows.Where(item => item.Content != null && item.Content.Contains("[PRIOR CONTEXT", StringComparison.Ordinal))
            .OrderBy(item => item.DisplayOrder).FirstOrDefault();
        if (summary == null) return;
        var markerAnchor = present.Keys.Where(order => order < summary.DisplayOrder).DefaultIfEmpty(0).Max();
        var marker = new JsonObject {
            ["id"] = "compaction-1", ["role"] = "system", ["display_kind"] = "compaction",
            ["content"] = "会话已压缩", ["anchor"] = markerAnchor
        };
        var markerIndex = 0;
        if (markerAnchor > 0) {
            markerIndex = data.Count;
            for (var at = 0; at < data.Count; at++)
                if (data[at] is JsonObject other && long.TryParse(other["display_order"]?.ToString(), out var order) && order > markerAnchor) { markerIndex = at; break; }
        }
        data.Insert(markerIndex, marker);
    }

    private int RewindCount(string session) {
        var database = DatabasePath;
        if (!File.Exists(database)) return 0;
        try {
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            return (int)db.QueryScalars<long>("SELECT rewind_count FROM sessions WHERE id=?", session).FirstOrDefault();
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException) { return 0; }
    }

    private static string DecodeText(string content) {
        if (string.IsNullOrEmpty(content)) return "";
        var value = content;
        if (value[0] == '\0' && value.StartsWith("\0json:", StringComparison.Ordinal)) {
            try {
                if (JsonNode.Parse(value[6..]) is JsonArray parts)
                    return string.Join("\n", parts.OfType<JsonObject>().Select(part => part["text"]?.ToString()).Where(text => !string.IsNullOrEmpty(text)));
            } catch (JsonException) { return ""; }
            return "";
        }
        return value.Trim();
    }

    private sealed class TimelineRow { public long Id { get; set; } public long DisplayOrder { get; set; } public long Active { get; set; } public double Timestamp { get; set; } public string MessageUid { get; set; } public string Role { get; set; } public string Content { get; set; } public long Compacted { get; set; } }
    private List<TimelineRow> ReadTimeline(string session) {
        var database = DatabasePath;
        if (!File.Exists(database)) return new List<TimelineRow>();
        try {
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            return db.Query<TimelineRow>("SELECT id, display_order AS DisplayOrder, active, compacted, timestamp, message_uid AS MessageUid, role AS Role, CASE WHEN role IN ('user','assistant') THEN content ELSE NULL END AS Content FROM messages WHERE session_id=? ORDER BY display_order", session).ToList();
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException) { return new List<TimelineRow>(); }
    }

    // The native HTTP projection omits display_metadata. Return only the boolean
    // provenance decision, never expose the gateway input owner's identifier.
    internal static IReadOnlyDictionary<long, bool> ReadMessageEditability(string database, IEnumerable<long> ids) {
        var result = new Dictionary<long, bool>();
        var selected = ids.Where(id => id > 0).Distinct().Take(1000).ToArray();
        if (selected.Length == 0 || !File.Exists(database)) return result;
        try {
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            var placeholders = string.Join(',', selected.Select(_ => "?"));
            foreach (var row in db.Query<MessageProvenanceRow>($"SELECT id,display_metadata FROM messages WHERE role='user' AND display_kind='internal_notification' AND id IN ({placeholders})", selected.Cast<object>().ToArray())) {
                var humanInput = false;
                try {
                    using var metadata = JsonDocument.Parse(row.Metadata ?? "{}");
                    humanInput = metadata.RootElement.ValueKind == JsonValueKind.Object &&
                        metadata.RootElement.TryGetProperty("gateway_input_owner", out var owner) &&
                        owner.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(owner.GetString());
                } catch (JsonException) { }
                result[row.Id] = humanInput;
            }
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) { }
        return result;
    }
    private sealed class MessageProvenanceRow {
        [Column("id")] public long Id { get; set; }
        [Column("display_metadata")] public string Metadata { get; set; }
    }

    public sealed record SessionModelSetting(string Provider, string Effort, string Model = "", string BaseUrl = "", string RuntimeProvider = "");

    /// <summary>会话当前模型设置（提供方 / 思考等级 / 模型）的权威记录，取自 state.db 的 model_config，
    /// 缺失时 provider 退回 billing_provider。网关的会话详情响应不包含这些字段，必须从这里取。</summary>
    public IReadOnlyDictionary<string, SessionModelSetting> SessionModelInfo(IEnumerable<string> ids) {
        var result = new Dictionary<string, SessionModelSetting>();
        var database = DatabasePath;
        if (!File.Exists(database)) return result;
        try {
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            foreach (var id in ids.Distinct()) {
                try {
                var row = db.Query<SessionProviderRow>("SELECT model, model_config, billing_provider, billing_base_url FROM sessions WHERE id=?", id).FirstOrDefault();
                if (row == null) continue;
                var provider = row.BillingProvider; var effort = ""; var model = row.Model; var baseUrl = row.BaseUrl; var runtimeProvider = "";
                try {
                    if (!string.IsNullOrEmpty(row.ModelConfig) && ToolPayloadJson.Parse(row.ModelConfig) is System.Text.Json.Nodes.JsonObject config) {
                        var fromConfig = config["provider"]?.ToString();
                        if (string.IsNullOrEmpty(fromConfig)) fromConfig = (config["gateway_runtime"] as System.Text.Json.Nodes.JsonObject)?["provider"]?.ToString();
                        // 浏览器/移动端锁定的提供方（browser_model_lock）优先于计费归属：
                        // billing_provider 对自定义提供方恒为壳值 "custom"，lock 里才是完整 slug。
                        if ((config["browser_model_lock"] as System.Text.Json.Nodes.JsonObject)?["provider"]?.ToString() is { Length: > 0 } locked) fromConfig = locked;
                        if (!string.IsNullOrEmpty(fromConfig)) provider = fromConfig;
                        baseUrl = config["base_url"]?.ToString()
                            ?? (config["gateway_runtime"] as JsonObject)?["base_url"]?.ToString() ?? baseUrl;
                        // 锁里的 model 优先；锁会被任何 /model 切换清掉（update_session_model 无条件
                        // drop lock 只写路由），此时回退到路由的 top-level model，保证注入完整。
                        model = (config["browser_model_lock"] as System.Text.Json.Nodes.JsonObject)?["model"]?.ToString()
                            ?? config["model"]?.ToString() ?? model;
                        if (config["reasoning_config"] is System.Text.Json.Nodes.JsonObject reasoning) {
                            effort = reasoning["enabled"]?.GetValue<bool>() == false ? "none" : reasoning["effort"]?.ToString() ?? "";
                        }
                        // 回落后真正生效的是 gateway_runtime, 不是 browser_model_lock(用户当初选的)。
                        // 这里只产出"展示用"的 provider, 不覆盖 Provider 字段——后者还要用于提交路由。
                        if (config["gateway_runtime"] is JsonObject gateway && gateway["fallback_active"]?.GetValue<bool>() == true) {
                            var gatewayProvider = gateway["provider"]?.ToString() ?? "";
                            var gatewayBase = gateway["base_url"]?.ToString() ?? "";
                            runtimeProvider = !string.IsNullOrWhiteSpace(gatewayProvider) && gatewayProvider != "custom"
                                ? gatewayProvider
                                : (!string.IsNullOrWhiteSpace(gatewayBase) && Uri.TryCreate(gatewayBase, UriKind.Absolute, out var uri) ? "custom:" + uri.Host : "");
                        }
                    }
                } catch (Exception error) when (SessionReadIsolation.Recoverable(error)) { }
                if (!string.IsNullOrEmpty(provider) || !string.IsNullOrEmpty(effort) || !string.IsNullOrEmpty(model))
                    result[id] = new SessionModelSetting(provider, effort, model, baseUrl, runtimeProvider);
                } catch (Exception error) when (SessionReadIsolation.Recoverable(error)) {
                    System.Diagnostics.Trace.TraceWarning("Session model unavailable: {0} ({1})", id, error.GetType().Name);
                }
            }
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) { }
        return result;
    }

    private sealed class SessionProviderRow {
        [Column("model")] public string Model { get; set; } = "";
        [Column("billing_base_url")] public string BaseUrl { get; set; } = "";
        [Column("model_config")] public string ModelConfig { get; set; } = "";
        [Column("billing_provider")] public string BillingProvider { get; set; } = "";
    }

    // Desktop session streams also publish native run IDs here, without going through
    // RemoteTool's run registry. Candidates must still be authenticated by GET /v1/runs/{id}.
    internal static IReadOnlyList<string> ReadActiveRunCandidates(string database, string id) {
        if (!Regex.IsMatch(id ?? "", "^[a-zA-Z0-9_-]{1,160}$") || !File.Exists(database)) return Array.Empty<string>();
        try {
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            return db.Query<NativeRunRow>("SELECT run_id FROM run_idempotency WHERE " +
                "CASE WHEN json_valid(status_json) THEN json_extract(status_json,'$.session_id') END=? AND " +
                "CASE WHEN json_valid(status_json) THEN json_extract(status_json,'$.status') END " +
                "IN ('started','submitting','queued','running','stopping','waiting_for_approval','unknown') ORDER BY updated_at DESC LIMIT 3", id)
                .Select(row => row.Id).Where(run => Regex.IsMatch(run ?? "", "^[a-zA-Z0-9_-]{1,160}$")).Distinct().ToArray();
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) {
            return Array.Empty<string>();
        }
    }
    private sealed class NativeRunRow { [Column("run_id")] public string Id { get; set; } }

    private sealed class SessionRow {
        [Column("id")] public string Id { get; set; }
        [Column("parent_session_id")] public string Parent { get; set; }
        [Column("source")] public string Source { get; set; }
        [Column("end_reason")] public string EndReason { get; set; }
        [Column("model_config")] public string Config { get; set; }
        [Column("last_activity_description")] public string Description { get; set; }
    }
    private sealed class LeaseRow {
        [Column("holder")] public string Holder { get; set; }
        [Column("acquired_at")] public double Started { get; set; }
        [Column("expires_at")] public double Expires { get; set; }
    }
    private sealed class MessageRow {
        [Column("id")] public long Id { get; set; }
        [Column("role")] public string Role { get; set; }
        [Column("timestamp")] public double Timestamp { get; set; }
        [Column("tool_call_id")] public string CallId { get; set; }
        [Column("tool_calls")] public string Calls { get; set; }
        [Column("failed")] public bool Failed { get; set; }
    }
    private static JsonObject Unknown(string id) => new() { ["session_id"] = id, ["available"] = false, ["running"] = false };
    private static bool IndependentChild(SessionRow row) {
        if (row.Source is "branch" or "fork" or "delegate" or "session_reset") return true;
        try {
            if (ToolPayloadJson.Parse(row.Config ?? "{}") is JsonObject config)
                return new[] { "_branched_from", "_delegate_from", "_reset_from" }.Any(key => config[key]?.ToString() == row.Parent);
        } catch (JsonException) { }
        return false;
    }
    private static bool? HolderAlive(string holder, double started) {
        var match = Regex.Match(holder ?? "", @"(?:^|:)pid=(\d+)(?::|$)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var pid)) return null;
        if (OperatingSystem.IsLinux()) {
            try {
                var remote = Regex.Match(holder ?? "", @"(?:^|:)pidns=(\d+)(?::|$)");
                var local = Regex.Match(new FileInfo("/proc/self/ns/pid").LinkTarget ?? "", @"\[(\d+)\]");
                if (!remote.Success || !local.Success || remote.Groups[1].Value != local.Groups[1].Value) return null;
            } catch (IOException) { return null; }
        }
        try {
            using var process = Process.GetProcessById(pid);
            // A recycled PID is not the owner of the old lease.
            return !process.HasExited && new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds() / 1000.0 <= started + 2;
        } catch (System.ComponentModel.Win32Exception) { return null; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }
    internal static IReadOnlyDictionary<string, JsonObject> ReadDatabase(string database, IEnumerable<string> ids, bool tools,
        double? clock = null, Func<string, double, bool> holderAlive = null) {
        var targets = ids.Where(id => Regex.IsMatch(id ?? "", "^[a-zA-Z0-9_-]{1,160}$")).Distinct().Take(100).ToArray();
        var output = targets.ToDictionary(id => id, Unknown);
        if (!File.Exists(database) || targets.Length == 0) return output;
        try {
            SQLitePCL.Batteries_V2.Init();
            using var db = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            db.BusyTimeout = TimeSpan.FromMilliseconds(250);
            var now = clock ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            foreach (var id in targets) {
                try {
                const string fields = "id,parent_session_id,source,end_reason,model_config,last_activity_description";
                SessionRow Get(string key) => db.Query<SessionRow>($"SELECT {fields} FROM sessions WHERE id=?", key).FirstOrDefault();
                var requested = Get(id); if (requested == null) { output[id]["available"] = true; continue; }
                var root = requested;
                var seen = new HashSet<string> { root.Id };
                for (var depth = 0; depth < 32 && !string.IsNullOrEmpty(root.Parent) && !IndependentChild(root); depth++) {
                    var parent = Get(root.Parent);
                    if (parent == null || parent.EndReason != "compression" || !seen.Add(parent.Id)) break;
                    root = parent;
                }
                var lineage = new List<SessionRow> { root };
                seen = new HashSet<string> { root.Id };
                while (lineage.Count < 32 && lineage[^1].EndReason == "compression") {
                    var next = db.Query<SessionRow>($"SELECT {fields} FROM sessions WHERE parent_session_id=? ORDER BY started_at DESC", lineage[^1].Id)
                        .FirstOrDefault(row => !IndependentChild(row) && !seen.Contains(row.Id));
                    if (next == null) break;
                    seen.Add(next.Id); lineage.Add(next);
                }
                var lease = db.Query<LeaseRow>("SELECT holder,acquired_at,expires_at FROM session_turn_leases WHERE conversation_id=?", root.Id).FirstOrDefault();
                var validLease = lease != null && lease.Started > 0 && lease.Started <= now && lease.Expires > now;
                bool? alive = validLease ? (holderAlive != null ? holderAlive(lease.Holder, lease.Started) : HolderAlive(lease.Holder, lease.Started)) : false;
                var running = validLease && alive == true;
                var placeholders = string.Join(',', lineage.Select(_ => "?"));
                var args = lineage.Select(row => (object)row.Id).ToArray();
                var revision = db.ExecuteScalar<long>($"SELECT COALESCE(MAX(id),0) FROM messages WHERE active=1 AND session_id IN ({placeholders})", args);
                var result = output[id] = new JsonObject { ["session_id"] = id, ["available"] = alive.HasValue, ["running"] = running,
                    ["observed_only"] = true, ["source"] = lineage[^1].Source, ["revision"] = revision, ["progress"] = new JsonArray(), ["event_count"] = 0 };
                if (!running) continue;
                var identity = root.Id + "\n" + lease.Holder + "\n" + lease.Started.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                result["activity_id"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
                result["started_at"] = (long)(lease.Started * 1000);
                result["activity_text"] = lineage[^1].Description;
                var turnArgs = args.Concat(new object[] { lease.Started }).ToArray();
                var where = $"active=1 AND session_id IN ({placeholders}) AND timestamp>=?";
                var response = db.ExecuteScalar<double>($"SELECT COALESCE(MAX(timestamp),0) FROM messages WHERE {where} AND role IN ('assistant','tool')", turnArgs);
                result["last_response_at"] = response > 0 ? JsonValue.Create((long)(response * 1000)) : null;
                if (!tools) continue;
                result["event_count"] = db.ExecuteScalar<int>($"SELECT COALESCE(SUM(CASE WHEN json_valid(tool_calls) AND json_type(tool_calls)='array' THEN json_array_length(tool_calls) ELSE 0 END),0) FROM messages WHERE {where} AND role='assistant'", turnArgs);
                var rows = db.Query<MessageRow>($"SELECT id,role,timestamp,tool_call_id,CASE WHEN length(tool_calls)<=65536 THEN tool_calls ELSE NULL END AS tool_calls," +
                    $"CASE WHEN role='tool' AND (finish_reason='error' OR (json_valid(content) AND json_extract(content,'$.error') IS NOT NULL)) THEN 1 ELSE 0 END AS failed " +
                    $"FROM messages WHERE {where} AND role IN ('assistant','tool') ORDER BY id DESC LIMIT 512", turnArgs);
                var progress = new List<JsonObject>();
                foreach (var row in rows.AsEnumerable().Reverse()) {
                    if (row.Role != "assistant" || string.IsNullOrWhiteSpace(row.Calls)) continue;
                    try {
                        if (ToolPayloadJson.Parse(row.Calls) is not JsonArray calls) continue;
                        var index = 0;
                        foreach (var call in calls.OfType<JsonObject>()) {
                            var callId = call["id"]?.ToString();
                            if (string.IsNullOrWhiteSpace(callId) || call["function"] is not JsonObject function) continue;
                            var completed = rows.FirstOrDefault(item => item.Role == "tool" && item.CallId == callId && item.Id > row.Id);
                            var preview = function?["arguments"]?.ToString() ?? "";
                            try {
                                var parsed = ToolPayloadJson.Parse(preview);
                                preview = parsed?["command"]?.ToString() ?? parsed?["path"]?.ToString() ?? preview;
                            } catch (Exception error) when (error is JsonException or InvalidOperationException) { }
                            preview = Regex.Replace(preview, @"\s+", " ").Trim(); if (preview.Length > 200) preview = preview[..200] + "…";
                            progress.Add(new JsonObject { ["id"] = $"{row.Id}:{index++}:{callId}", ["tool"] = function?["name"]?.ToString() ?? "工具",
                                ["preview"] = preview, ["status"] = completed == null ? "running" : completed.Failed ? "failed" : "completed",
                                ["timestamp"] = (long)((completed?.Timestamp ?? row.Timestamp) * 1000) });
                        }
                    } catch (JsonException) { }
                }
                result["progress"] = new JsonArray(progress.TakeLast(30).Select(row => (JsonNode)row).ToArray());
                } catch (Exception error) when (SessionReadIsolation.Recoverable(error)) {
                    output[id] = Unknown(id);
                    System.Diagnostics.Trace.TraceWarning("Session activity unavailable: {0} ({1})", id, error.GetType().Name);
                }
            }
        } catch (Exception error) when (error is SQLiteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException) {
            return output;
        }
        return output;
    }
}
