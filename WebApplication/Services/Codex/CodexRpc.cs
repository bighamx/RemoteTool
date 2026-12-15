using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Net.WebSockets;

namespace RemoteTool.WebApi.Services.Codex;

internal sealed class CodexError(string message, int status = 400, string code = "", string delivery = "") : Exception(message) {
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string Delivery { get; } = delivery.Length > 0 ? delivery : status >= 500 ? "unknown" : "rejected";
}

internal static class CodexJson
{
    public static JsonObject Obj(params (string Key, object Value)[] values) {
        var result = new JsonObject();
        foreach (var (key, value) in values) result[key] = value is JsonNode node ? node.DeepClone() : System.Text.Json.JsonSerializer.SerializeToNode(value);
        return result;
    }
    public static string S(this JsonNode node, string key, string fallback = "") => node?[key]?.ToString() ?? fallback;
    public static JsonArray A(this JsonNode node, string key) => node?[key] as JsonArray ?? new JsonArray();
    public static bool B(this JsonNode node, string key) => bool.TryParse(node.S(key), out var result) && result;
    public static long L(this JsonNode node, string key) => long.TryParse(node.S(key), out var result) ? result : 0;
    public static void Atomic(string path, JsonNode value) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                var bytes = Encoding.UTF8.GetBytes(value.ToJsonString()); stream.Write(bytes); stream.Flush(true);
            }
            File.Move(temporary, path, true);
        } finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public static JsonObject Read(string path) => File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))!.AsObject() : new JsonObject();
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

internal static class CodexExecutable
{
    public static bool Complete(string executable) => !string.IsNullOrWhiteSpace(executable) && File.Exists(executable) &&
        (executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
         ? File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, "codex-code-mode-host.exe")) &&
           (File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, "codex-command-runner.exe")) ||
            File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(executable)!)!, "codex-resources", "codex-command-runner.exe")))
         : OperatingSystem.IsWindows() || (File.GetUnixFileMode(executable) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);

    /// <summary>测试可指向隔离的记录文件；生产环境用 ProgramData 下的记录。</summary>
    internal static string? ManagedRecordOverride;

    /// <summary>自动安装记录下来的可执行文件（npm 全局目录），存在且完整才返回。</summary>
    public static string? Installed() {
        try {
            var file = ManagedRecordOverride ?? Path.Combine(RemoteToolPaths.CodexManagedTools, "executable.json");
            if (!File.Exists(file)) return null;
            var executable = JsonNode.Parse(File.ReadAllText(file))?["executable"]?.ToString() ?? "";
            return Complete(executable) ? executable : null;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException) { return null; }
    }

    public static string Resolve(string executable, string home) {
        if (Complete(executable)) return executable;
        if (Installed() is { } managed) return managed;
        if (!OperatingSystem.IsWindows() && (string.IsNullOrWhiteSpace(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) {
            if (!string.IsNullOrWhiteSpace(executable) && Path.IsPathFullyQualified(executable))
                throw new CodexError("配置的 Codex 程序不存在或不可执行，请检查 Codex:Executable", 503, "codex_tools_missing", "rejected");
            var name = string.IsNullOrWhiteSpace(executable) ? "codex" : executable;
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Concat(new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/Applications/Codex.app/Contents/Resources" })) {
                if (string.IsNullOrWhiteSpace(directory)) continue;
                var candidate = Path.Combine(directory, name);
                if (Complete(candidate) && (File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0) return candidate;
            }
            throw new CodexError("找不到 Codex，请安装 CLI 并配置 Codex:Executable 的完整路径", 503, "codex_tools_missing", "rejected");
        }
        var profile = Path.GetDirectoryName(Path.GetFullPath(home).TrimEnd(Path.DirectorySeparatorChar));
        var bundled = Path.Combine(profile!, "AppData", "Local", "OpenAI", "Codex", "bin");
        var replacement = Directory.Exists(bundled) ? Directory.EnumerateFiles(bundled, "codex.exe", SearchOption.AllDirectories)
            .Where(Complete).OrderByDescending(File.GetLastWriteTimeUtc).ThenBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault() : null;
        return replacement ?? throw new CodexError("Codex 工具程序不完整，请等待桌面版更新完成后重试；本次消息未写入。", 503, "codex_tools_missing", "rejected");
    }
}

internal sealed class CodexRpc : IAsyncDisposable
{
    private readonly Process process;
    private readonly ClientWebSocket socket;
    private readonly Task socketReady;
    private readonly JsonObject sharedOverrides;
    private readonly string sharedHome;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> requests = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly Func<JsonObject, Task> notification;
    private readonly Channel<JsonObject> notifications = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private long counter;
    private int disposed;
    private int initialized;
    private int disconnected;
    private readonly int processId;
    public int ProcessId {
        get {
            if (!Shared) return processId;
            try { return (int)CodexJson.Read(Path.Combine(Path.GetDirectoryName(CodexSharedEndpoint.ConfigurationPath(sharedHome))!, "status.json")).L("native_pid"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return processId; }
        }
    }
    public string Executable { get; }
    public bool Shared => socket != null;
    public bool Ready => Running && Volatile.Read(ref initialized) != 0;
    public bool ToolsAvailable => CodexExecutable.Complete(Executable);
    public bool Running { get { if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref disconnected) != 0) return false; if (Shared) return !socketReady.IsFaulted && (!socketReady.IsCompleted || socket.State == WebSocketState.Open); try { return !process.HasExited; } catch (InvalidOperationException) { return false; } } }
    internal CodexRpc(CodexSharedEndpoint endpoint, Func<JsonObject, Task> notification, params string[] overrides) {
        this.notification = notification; Executable = endpoint.Executable; processId = endpoint.NativePid; sharedHome = endpoint.Home;
        sharedOverrides = new JsonObject();
        foreach (var entry in overrides) {
            var index = entry.IndexOf('='); if (index < 1) throw new ArgumentException("Invalid shared runtime override");
            var key = entry[..index]; if (key == "cli_auth_credentials_store") continue;
            sharedOverrides[key] = JsonNode.Parse(entry[(index + 1)..]);
        }
        socket = new ClientWebSocket(); socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + endpoint.Token);
        socketReady = ConnectShared(new UriBuilder(endpoint.Address) { Scheme = "ws", Path = "rpc" }.Uri);
        _ = DispatchNotifications(); _ = ReadAsync();
    }
    private async Task ConnectShared(Uri endpoint) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await socket.ConnectAsync(endpoint, timeout.Token); }
        catch { throw new CodexError("共享 Codex 服务未就绪，本次操作未投递", 503, "shared_native_unavailable", "rejected"); }
    }
    public CodexRpc(string executable, string home, IDictionary<string, string> environment, Func<JsonObject, Task> notification, params string[] overrides)
        : this(executable, home, environment, notification, overrides, null) { }
    public CodexRpc(string executable, string home, IDictionary<string, string> environment, Func<JsonObject, Task> notification, string[] overrides, string workingDirectory) {
        this.notification = notification;
        executable = CodexExecutable.Resolve(executable, home);
        Executable = executable;
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? "" };
        info.ArgumentList.Add("app-server"); info.ArgumentList.Add("--stdio");
        foreach (var value in overrides) { info.ArgumentList.Add("-c"); info.ArgumentList.Add(value); }
        info.Environment["CODEX_HOME"] = home;
        foreach (var entry in environment) info.Environment[entry.Key] = entry.Value;
        process = Process.Start(info) ?? throw new CodexError("无法启动本机 Codex", 503);
        processId = process.Id;
        _ = DispatchNotifications();
        _ = ReadAsync();
        // Drain diagnostics without logging prompts, keys or private tool output.
        _ = Task.Run(async () => { while (await process.StandardError.ReadLineAsync() != null) { } });
    }
    public async Task Initialize(CancellationToken ct = default) {
        await Call("initialize", CodexJson.Obj(("clientInfo", CodexJson.Obj(("name", "remote_tool"), ("title", "RemoteTool"), ("version", "1.0"))),
            ("capabilities", CodexJson.Obj(("experimentalApi", true)))), ct);
        await Write(CodexJson.Obj(("method", "initialized")), ct);
        Volatile.Write(ref initialized, 1);
    }
    public async Task<JsonObject> Call(string method, JsonObject parameters, CancellationToken ct = default) {
        if (Shared && method is "thread/start" or "thread/resume" or "thread/fork") {
            parameters = parameters.DeepClone().AsObject();
            // Resume metadata only. Long-lived chats can exceed the bounded WebSocket frame;
            // their history is read through thread/turns/list and thread/items/list instead.
            if (method == "thread/resume" && parameters["excludeTurns"] == null) parameters["excludeTurns"] = true;
            var config = sharedOverrides.DeepClone().AsObject();
            foreach (var entry in parameters["config"] as JsonObject ?? new()) config[entry.Key] = entry.Value?.DeepClone();
            if (config.Count > 0) parameters["config"] = config;
            if (parameters["modelProvider"] == null && sharedOverrides["model_provider"] != null) parameters["modelProvider"] = sharedOverrides["model_provider"].DeepClone();
        }
        var id = Interlocked.Increment(ref counter);
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        requests[id] = completion;
        try {
            await Write(CodexJson.Obj(("id", id), ("method", method), ("params", parameters)), ct);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        } catch (TimeoutException) { throw new CodexError("Codex 请求超时，操作不会自动重发", 504); }
        finally { requests.TryRemove(id, out _); }
    }
    public async Task Write(JsonObject message, CancellationToken ct = default) {
        await writeLock.WaitAsync(ct);
        try {
            if (Shared) await socketReady.WaitAsync(ct);
            if (!Running) throw new CodexError("Codex 连接已关闭", 503);
            if (Shared) await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);
            else {
                await process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
            }
        } finally { writeLock.Release(); }
    }
    private async Task ReadAsync() {
        try {
            if (Shared) await socketReady;
            while ((Shared ? await ReadSocket(socket, CancellationToken.None) : await process.StandardOutput.ReadLineAsync()) is { } line) {
                if (JsonNode.Parse(line) is not JsonObject message) continue;
                if (!message.ContainsKey("method") && long.TryParse(message.S("id"), out var id) && requests.TryGetValue(id, out var completion)) {
                    if (message["error"] is { } error) completion.TrySetException(new CodexError(error.S("message", "Codex 请求失败"), 409));
                    else completion.TrySetResult(message["result"]?.DeepClone() as JsonObject ?? new JsonObject());
                } else if (message.ContainsKey("method")) notifications.Writer.TryWrite(message);
            }
        } catch (Exception) { }
        finally {
            Volatile.Write(ref disconnected, 1);
            Volatile.Write(ref initialized, 0);
            notifications.Writer.TryComplete();
            foreach (var pending in requests.Values) pending.TrySetException(new CodexError(Shared ? "Codex 共享连接已断开，操作结果尚未确认；不会自动重发" : "Codex 进程退出，任务不会自动重发", 503));
        }
    }
    internal static async Task<string> ReadSocket(WebSocket socket, CancellationToken ct) {
        var buffer = new byte[16384]; using var frame = new MemoryStream();
        WebSocketReceiveResult received;
        do {
            received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (received.MessageType == WebSocketMessageType.Close) return null;
            if (received.MessageType != WebSocketMessageType.Text || frame.Length + received.Count > 16 * 1024 * 1024) throw new IOException("Invalid or oversized native frame");
            frame.Write(buffer, 0, received.Count);
        } while (!received.EndOfMessage);
        return Encoding.UTF8.GetString(frame.ToArray());
    }
    private async Task DispatchNotifications() {
        // Preserve notification order while allowing handlers to await RPC responses.
        await foreach (var message in notifications.Reader.ReadAllAsync()) {
            try { await notification(message); }
            catch (Exception error) when (error is CodexError or IOException or InvalidOperationException or OperationCanceledException) { }
        }
    }
    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (Shared) { socket.Abort(); socket.Dispose(); return; }
        if (!process.HasExited) { process.StandardInput.Close(); if (!process.WaitForExit(1000)) process.Kill(true); }
        await process.WaitForExitAsync(); process.Dispose();
    }
}
