using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteTool.WebApi.Services.Codex;

internal sealed class CodexAccountStore
{
    private readonly string home, folder, path;
    private readonly Mutex mutex;
    public CodexAccountStore(string home, string folder) {
        this.home = home; this.folder = folder; path = Path.Combine(folder, "accounts.json");
        Directory.CreateDirectory(folder);
        mutex = new Mutex(false, "Local\\ChuckieCodexAccounts-" + CodexJson.Hash(path)[..20]);
    }
    private IDisposable Lock() {
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) throw new CodexError("账户库正在使用，请稍后重试", 409); }
        catch (AbandonedMutexException) { }
        return new Release(mutex);
    }
    private sealed class Release(Mutex mutex) : IDisposable { public void Dispose() => mutex.ReleaseMutex(); }
    private JsonObject Read() {
        var value = CodexJson.Read(path);
        value["version"] ??= 2; value["accounts"] ??= new JsonObject(); return value;
    }
    public JsonObject CurrentAuth() => CodexJson.Read(Path.Combine(home, "auth.json"));
    internal static JsonNode IdClaims(JsonObject auth) {
        var parts = auth["tokens"].S("id_token").Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty)) throw new CodexError("登录记录缺少合法 id_token");
        try {
            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')))) as JsonObject
                ?? throw new CodexError("登录记录的 id_token 格式无效");
        } catch (Exception error) when (error is FormatException or System.Text.Json.JsonException) {
            throw new CodexError("登录记录的 id_token 格式无效");
        }
    }
    public static JsonObject Identity(JsonObject auth) {
        var tokens = auth["tokens"];
        var payload = IdClaims(auth);
        var claims = payload["https://api.openai.com/auth"];
        var idWorkspace = claims.S("chatgpt_account_id"); var email = payload.S("email");
        JsonObject accessPayload = null;
        var access = tokens.S("access_token").Split('.');
        if (access.Length == 3) {
            try {
                var encoded = access[1].Replace('-', '+').Replace('_', '/');
                accessPayload = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')))) as JsonObject
                    ?? throw new CodexError("访问令牌格式无效", 409);
            } catch (Exception error) when (error is FormatException or System.Text.Json.JsonException) { throw new CodexError("访问令牌格式无效", 409); }
        }
        var accessClaims = accessPayload?["https://api.openai.com/auth"];
        var routed = accessClaims.S("chatgpt_account_id");
        var workspace = tokens.S("account_id");
        if (workspace.Length == 0) workspace = routed.Length > 0 ? routed : idWorkspace;
        if (workspace.Length == 0 || email.Length == 0 || tokens.S("refresh_token").Length == 0) throw new CodexError("登录记录缺少邮箱、工作空间或刷新令牌");
        if (routed.Length > 0 && routed != workspace) throw new CodexError("访问令牌与目标工作空间不一致，请重新保存登录", 409);
        var subject = payload.S("sub"); var accessSubject = accessPayload.S("sub");
        if (subject.Length > 0 && accessSubject.Length > 0 && subject != accessSubject) throw new CodexError("登录记录与访问令牌不属于同一用户", 409);
        // Native workspace switching may retain the login's original ID token.
        // Accept that only when the access token proves both the user and route.
        if (idWorkspace != workspace && (routed != workspace || subject.Length == 0 || subject != accessSubject))
            throw new CodexError("凭据的工作空间标识不一致");
        var plan = routed == workspace ? accessClaims.S("chatgpt_plan_type") : "";
        if (plan.Length == 0 && idWorkspace == workspace) plan = claims.S("chatgpt_plan_type");
        return CodexJson.Obj(("email", email), ("workspace_id", workspace), ("subject", subject), ("plan_type", plan),
            ("workspace_name", plan.Length == 0 ? "工作空间" : plan is "business" or "team" or "enterprise" or "edu" ? "团队工作空间" : "个人工作空间"));
    }
    private static bool Same(JsonNode row, JsonNode identity) => row.S("email") == identity.S("email") && row.S("chatgpt_account_id") == identity.S("workspace_id");
    public string Capture(JsonObject auth, string name = "") {
        var identity = Identity(auth);
        using var guard = Lock();
        var data = Read(); var accounts = data["accounts"]!.AsObject();
        var key = accounts.FirstOrDefault(x => Same(x.Value!, identity)).Key ?? Guid.NewGuid().ToString();
        var previous = accounts[key];
        var row = identity.DeepClone().AsObject();
        row["account_id"] = key; row["chatgpt_account_id"] = identity.S("workspace_id");
        row["name"] = name.Length > 0 ? name : previous.S("name", identity.S("workspace_name"));
        row["auth"] = auth.DeepClone(); row["token_updated_at_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        accounts[key] = row; CodexJson.Atomic(path, data); return key;
    }
    public string CaptureDesktopLogin(JsonObject original, JsonObject refreshed) {
        Identity(refreshed);
        using var guard = Lock();
        if (CurrentAuth().ToJsonString() != original.ToJsonString())
            throw new CodexError("电脑登录在同步期间发生变化，请重试", 409, "account_changed", "rejected");
        if (refreshed.ToJsonString() != original.ToJsonString()) {
            CodexJson.Atomic(Path.Combine(folder, "backups", "auth-sync-" + Guid.NewGuid().ToString("N") + ".json"), original);
            CodexJson.Atomic(Path.Combine(home, "auth.json"), refreshed);
        }
        return Capture(refreshed);
    }
    public JsonObject List() {
        using var guard = Lock();
        // Derive identity and saved credentials from the same snapshot. An external
        // switch between two reads must never put personal tokens in the team row.
        var currentAuth = CurrentAuth();
        JsonObject current = null;
        try { current = Identity(currentAuth); } catch (CodexError) { }
        var data = Read();
        if (current != null) {
            var row = data["accounts"]!.AsObject().FirstOrDefault(x => Same(x.Value!, current)).Value as JsonObject;
            var writtenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(home, "auth.json"))).ToUnixTimeMilliseconds();
            var unchanged = CurrentAuth().ToJsonString() == currentAuth.ToJsonString();
            if (unchanged && row == null && !File.Exists(path)) {
                Capture(currentAuth);
                data = Read();
            } else if (unchanged && row != null && writtenAt >= row.L("token_updated_at_ms") && row["auth"]?.ToJsonString() != currentAuth.ToJsonString()) {
                row["auth"] = currentAuth.DeepClone(); row["token_updated_at_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); CodexJson.Atomic(path, data);
            }
        }
        var rows = new JsonArray(); string selected = null;
        foreach (var entry in data["accounts"]!.AsObject()) {
            var row = entry.Value!;
            if (current != null && Same(row, current)) selected = entry.Key;
            rows.Add(CodexJson.Obj(("id", entry.Key), ("name", row.S("name", row.S("workspace_name"))), ("email", row.S("email")),
                ("workspace_id", row.S("chatgpt_account_id")), ("workspace_name", row.S("workspace_name")), ("plan_type", row.S("plan_type")), ("authenticated", true), ("auth_type", "chatgpt")));
        }
        return CodexJson.Obj(("current", selected), ("current_identity", current), ("data", rows));
    }
    public void Use(string id) {
        using var guard = Lock();
        var data = Read(); var accounts = data["accounts"]!.AsObject();
        var target = accounts[id] as JsonObject ?? throw new CodexError("登录记录不存在", 404);
        var targetAuth = target["auth"]?.DeepClone() as JsonObject ?? throw new CodexError("此记录需要重新授权");
        Identity(targetAuth);
        var source = CurrentAuth();
        if (source.Count > 0) {
            var info = Identity(source);
            var owner = accounts.FirstOrDefault(x => Same(x.Value!, info)).Value as JsonObject;
            if (owner == null) throw new CodexError("请先保存电脑当前登录；auth.json 未改变", 409);
            owner["auth"] = source.DeepClone(); owner["token_updated_at_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (Same(target, info)) targetAuth = source.DeepClone().AsObject();
        }
        CodexJson.Atomic(path, data); // Recover rotated source credentials first.
        if (source.Count > 0) CodexJson.Atomic(Path.Combine(folder, "backups", "auth-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8] + ".json"), source);
        targetAuth["tokens"]!["account_id"] = target.S("chatgpt_account_id");
        CodexJson.Atomic(Path.Combine(home, "auth.json"), targetAuth);
        if (Identity(CurrentAuth()).S("workspace_id") != target.S("chatgpt_account_id")) {
            if (source.Count > 0) CodexJson.Atomic(Path.Combine(home, "auth.json"), source);
            throw new CodexError("切换核对失败，已恢复登录");
        }
        data["default_account_id"] = id; CodexJson.Atomic(path, data);
    }
    public void ValidateWorkspaceSwitch(string id) {
        using var guard = Lock();
        var data = Read(); var rows = data["accounts"]!.AsObject();
        var target = rows[id] as JsonObject ?? throw new CodexError("工作空间登录记录不存在", 404);
        var targetAuth = target["auth"] as JsonObject ?? throw new CodexError("该工作空间需要重新登录");
        var targetIdentity = Identity(targetAuth);
        // No current auth.json (custom provider active or logged out) means there is no
        // live session to protect: switching back to a saved workspace must be allowed.
        JsonObject sourceIdentity = null;
        try { sourceIdentity = Identity(CurrentAuth()); } catch (CodexError) { }
        if (sourceIdentity != null) {
            if (sourceIdentity.S("email") != targetIdentity.S("email")) throw new CodexError("此操作只切换当前邮箱的个人／团队工作空间", 409);
            if (!rows.Any(x => Same(x.Value!, sourceIdentity))) throw new CodexError("请先保存当前工作空间登录；未结束进程或修改凭据", 409);
        }
    }
    public JsonObject WorkspaceAuth(string id) => ReadWorkspaceAuth(id, allAccounts: false);
    public JsonObject WarmupAuth(string id) => ReadWorkspaceAuth(id, allAccounts: true);
    private JsonObject ReadWorkspaceAuth(string id, bool allAccounts) {
        using var guard = Lock();
        var data = Read();
        var row = data["accounts"]![id] as JsonObject ?? throw new CodexError("工作空间登录记录不存在", 404);
        var saved = row["auth"]?.DeepClone() as JsonObject ?? throw new CodexError("该工作空间需要重新登录");
        var identity = Identity(saved); var current = CurrentAuth();
        // Adopt the entire owner's snapshot, never mix independently rotated tokens.
        var external = CodexGatewayLogin.Read(home, saved);
        if (external != null) {
            saved = external;
            row["auth"] = saved.DeepClone(); row["token_updated_at_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            CodexJson.Atomic(path, data);
        }
        // Missing current login (custom provider or logged out) has no email to match;
        // serve the saved workspace credentials so usage and switching still work.
        if (current.Count > 0) {
            JsonObject source;
            try { source = Identity(current); }
            catch (CodexError) when (allAccounts) { return saved; }
            if (identity.S("email") != source.S("email")) {
                if (allAccounts) return saved;
                throw new CodexError("只能查询当前账户的工作空间", 403);
            }
            return identity.S("workspace_id") == source.S("workspace_id") &&
                CodexGatewayLogin.AccessExpiry(current) >= CodexGatewayLogin.AccessExpiry(saved) ? current : saved;
        }
        return saved;
    }
    public void RecoverWorkspaceAuth(string id, JsonObject original, JsonObject refreshed) {
        var identity = Identity(refreshed); var previous = Identity(original);
        if (identity.S("email") != previous.S("email") || identity.S("workspace_id") != previous.S("workspace_id")) throw new CodexError("用量查询返回了不同工作空间的登录", 409);
        if (refreshed.ToJsonString() == original.ToJsonString()) return;
        using var guard = Lock();
        var data = Read(); var row = data["accounts"]![id] as JsonObject;
        // Do not overwrite a newer login or recreate a record removed during the query.
        if (row == null || row["auth"]?.ToJsonString() != original.ToJsonString()) return;
        row["auth"] = refreshed.DeepClone(); row["token_updated_at_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (CurrentAuth().ToJsonString() == original.ToJsonString()) CodexJson.Atomic(Path.Combine(home, "auth.json"), refreshed);
        CodexJson.Atomic(path, data);
    }
    public void Restore(JsonObject auth) {
        using var guard = Lock();
        CodexJson.Atomic(Path.Combine(home, "auth.json"), auth);
        var data = Read(); var identity = Identity(auth);
        data["default_account_id"] = data["accounts"]!.AsObject().FirstOrDefault(x => Same(x.Value!, identity)).Key;
        CodexJson.Atomic(path, data);
    }
    public void Remove(string id) {
        using var guard = Lock(); var data = Read();
        if (!data["accounts"]!.AsObject().Remove(id)) throw new CodexError("登录记录不存在", 404);
        if (data.S("default_account_id") == id) data["default_account_id"] = null;
        CodexJson.Atomic(path, data); // Native auth.json intentionally stays unchanged.
    }
    public static bool DesktopBusy(IEnumerable<int> excluded) {
        if (OperatingSystem.IsMacOS()) {
            var skip = excluded.ToHashSet();
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("codex")
                .Concat(System.Diagnostics.Process.GetProcessesByName("ChatGPT"))
                .Concat(System.Diagnostics.Process.GetProcessesByName("Codex"))) using (process) {
                try {
                    if (skip.Contains(process.Id) || process.HasExited) continue;
                    if (process.ProcessName.Equals("codex", StringComparison.Ordinal)) return true;
                    var path = process.MainModule?.FileName ?? "";
                    if (path.EndsWith("/ChatGPT.app/Contents/MacOS/ChatGPT", StringComparison.Ordinal) ||
                        path.EndsWith("/Codex.app/Contents/MacOS/Codex", StringComparison.Ordinal)) return true;
                } catch (InvalidOperationException) { }
            }
            return false;
        }
        if (!OperatingSystem.IsWindows()) return false;
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) throw new CodexError("无法检查其他 Codex 进程；未执行切换", 409);
        var exclusion = excluded.ToHashSet(); var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        try {
            var next = Process32First(snapshot, ref entry);
            while (next) {
                if (!exclusion.Contains((int)entry.ProcessId) && (entry.Exe.Equals("codex.exe", StringComparison.OrdinalIgnoreCase) || entry.Exe.Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase))) return true;
                next = Process32Next(snapshot, ref entry);
            }
            return false;
        } finally { CloseHandle(snapshot); }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry { public uint Size, Usage, ProcessId; public UIntPtr Heap; public uint Module, Threads, Parent; public int Priority; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe; }
    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
