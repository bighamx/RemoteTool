using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Diagnostics;
using System.Text.Json.Nodes;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

namespace RemoteTool.WebApi.Services.Codex;

// This file is deliberately per CODEX_HOME, never a machine-wide implicit fallback.
internal sealed record CodexSharedEndpoint(string Home, Uri Address, string Token, string Executable, int NativePid, string Transition = "")
{
    public override string ToString() => "Codex shared native endpoint " + Address;
    internal static string ConfigurationPath(string home) => Path.Combine(home, "remotetool-native", "connection.json");
    internal static CodexSharedEndpoint Find(string home) {
        var path = ConfigurationPath(home);
        if (!File.Exists(path)) return null;
        var value = Read(path);
        if (!value.B("enabled")) return null;
        if (!SameHome(home, value.S("home"))) throw new CodexError("共享 Codex 的用户目录不匹配", 503, "shared_native_home_mismatch", "rejected");
        if (!Uri.TryCreate(value.S("url"), UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1" ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || value.S("token").Length < 32)
            throw new CodexError("共享 Codex 连接配置无效", 503, "shared_native_configuration", "rejected");
        var status = Read(Path.Combine(Path.GetDirectoryName(path)!, "status.json"));
        return new(home, uri, value.S("token"), value.S("executable"), (int)status.L("native_pid"));
    }
    internal static bool SameHome(string a, string b) => Path.IsPathFullyQualified(a) && Path.IsPathFullyQualified(b) &&
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    internal static string Fingerprint(string path) => File.Exists(path) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) : "";
    internal static string ConfigurationFingerprint(string path) {
        if (!File.Exists(path)) return "";
        // The desktop/MCP runtime refreshes this per-process locator itself. It must not cause a native restart loop.
        var lines = File.ReadAllLines(path).Where(line => !System.Text.RegularExpressions.Regex.IsMatch(line, "^\\s*\"?SKY_CUA_NATIVE_PIPE_DIRECTORY\"?\\s*="));
        return Hash(string.Join('\n', lines));
    }
    internal async Task<CodexSharedEndpoint> Refresh(CancellationToken ct = default) {
        JsonObject health;
        try { health = await Control("health", ct: ct); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or TaskCanceledException) {
            await RecoverWorker(ct); health = await Control("health", ct: ct);
        }
        if (health.L("protocol") != 1 || !SameHome(Home, health.S("home")))
            throw new CodexError("共享 Codex 服务身份或状态不匹配", 503, "shared_native_unavailable", "rejected");
        if (!health.B("ready")) {
            if (!health.B("paused")) throw new CodexError("共享 Codex 服务正在恢复，请稍后重试", 503, "shared_native_unavailable", "rejected");
            await Control("reload", new(), ct);
            return Find(Home)!;
        }
        var config = Read(ConfigurationPath(Home));
        if (!CodexExecutable.Complete(Executable) || health.S("config_fingerprint") != ConfigurationFingerprint(Path.Combine(Home, "config.toml")) ||
            health.S("auth_fingerprint") != Fingerprint(Path.Combine(Home, "auth.json")) || health.S("providers_fingerprint") != Fingerprint(config.S("providers_path")))
            try { await Control("reload", new(), ct); }
            catch (CodexError error) when (error.Code == "shared_native_busy") { /* Preserve readers and existing approvals while idle reload is pending. */ }
        return Find(Home)!;
    }
    private async Task RecoverWorker(CancellationToken ct) {
        var root = Path.GetDirectoryName(ConfigurationPath(Home))!;
        var receipt = Read(Path.Combine(root, "installation.json"));
        var assembly = receipt.S("worker_assembly"); var dotnet = receipt.S("dotnet");
        if (!Path.IsPathFullyQualified(assembly) || !Path.GetFullPath(assembly).StartsWith(Path.Combine(root, "worker") + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !File.Exists(assembly) || !Path.IsPathFullyQualified(dotnet) || !File.Exists(dotnet))
            throw new CodexError("共享 Codex 服务未运行，请重新启用本机共享服务", 503, "shared_native_unavailable", "rejected");
        var start = new ProcessStartInfo(dotnet) { UseShellExecute = OperatingSystem.IsWindows(), WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(assembly)! };
        foreach (var argument in new[] { assembly, "--codex-shared-host", ConfigurationPath(Home) }) start.ArgumentList.Add(argument);
        using var worker = Process.Start(start) ?? throw new IOException("Cannot recover shared native worker");
        for (var attempt = 0; attempt < 100; attempt++) {
            await Task.Delay(100, ct);
            try {
                var status = await Control("health", ct: ct);
                if (status.B("ready") && status.L("protocol") == 1 && SameHome(Home, status.S("home"))) return;
            } catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or TaskCanceledException) { }
        }
        throw new CodexError("共享 Codex 服务恢复尚未完成，请稍后重试；消息未投递", 503, "shared_native_unavailable", "rejected");
    }
    internal async Task<ClientWebSocket> Connect(CancellationToken ct) {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await socket.ConnectAsync(new UriBuilder(Address) { Scheme = "ws", Path = "rpc" }.Uri, timeout.Token); return socket; }
        catch { socket.Dispose(); throw new CodexError("共享 Codex 服务未就绪，请检查本机共享服务；本次操作未投递", 503, "shared_native_unavailable", "rejected"); }
    }
    internal async Task<JsonObject> Control(string operation, JsonObject body = null, CancellationToken ct = default) {
        if (body != null && Transition.Length > 0) { body = body.DeepClone().AsObject(); body["transition_id"] = Transition; }
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(Address, operation));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        if (body != null) request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject ?? new();
        if (!response.IsSuccessStatusCode) throw new CodexError(result.S("message", "共享 Codex 管理请求失败"), (int)response.StatusCode, result.S("code"));
        return result;
    }
}
