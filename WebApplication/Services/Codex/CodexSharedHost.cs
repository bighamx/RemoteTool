using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

namespace RemoteTool.WebApi.Services.Codex;

// Independent of IIS and bridge generations. Connections own subscriptions, not the native process.
internal sealed class CodexSharedHost : IAsyncDisposable
{
    private readonly JsonObject configuration;
    private readonly string configPath, home, token;
    private readonly SemaphoreSlim admission = new(1, 1);
    private readonly ConcurrentDictionary<string, Peer> peers = new();
    private readonly HashSet<string> turns = new();
    private readonly HashSet<string> completedTurns = new();
    private readonly HashSet<string> processes = new();
    private readonly Dictionary<string, JsonNode> usage = new();
    private readonly Dictionary<string, Pending> pending = new();
    private Process native;
    private Uri upstream;
    private string nativeTokenFile;
    private string nativeToken;
    private bool uncertain;
    private bool paused;
    private bool shuttingDown;
    private string transition = "";
    private readonly bool fixture;
    private string configFingerprint, authFingerprint, providersFingerprint;
    private CodexSharedDesktopTools desktopTools;
    internal Action Shutdown;
    private sealed record Pending(Peer Peer, JsonObject Message);
    private sealed class Peer(string id, WebSocket frontend, ClientWebSocket backend, int desktop) : IDisposable {
        internal readonly string Id = id;
        internal readonly WebSocket Frontend = frontend;
        internal readonly ClientWebSocket Backend = backend;
        internal readonly int Desktop = desktop;
        internal readonly SemaphoreSlim Write = new(1, 1);
        internal readonly SemaphoreSlim FrontWrite = new(1, 1);
        internal readonly Dictionary<string, string> Calls = new();
        internal readonly Dictionary<string, string> SpawnRequests = new();
        internal readonly HashSet<string> ApprovalIds = new();
        public void Dispose() { Frontend.Abort(); Backend.Abort(); Frontend.Dispose(); Backend.Dispose(); }
    }
    internal CodexSharedHost(string path) {
        configPath = Path.GetFullPath(path); configuration = Read(configPath);
        home = configuration.S("home"); token = configuration.S("token");
        if (!configuration.B("enabled") || token.Length < 32 || !Path.IsPathFullyQualified(home)) throw new InvalidOperationException("Invalid shared native configuration");
        if (!Uri.TryCreate(configuration.S("url"), UriKind.Absolute, out var address) || address.Scheme != "http" || address.Host != "127.0.0.1" || address.AbsolutePath != "/")
            throw new InvalidOperationException("Shared native listener must be loopback-only");
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CODEX_HOME", "CODEX_MCP_PARENT_BINDING", "CODEX_MCP_PARENT_PID", "CODEX_DESKTOP_MCP_BINDINGS", "CODEX_APP_RUNTIME_CLI_PATH", "CODEX_CLI_PATH" };
        if ((configuration["environment"] as JsonObject ?? new()).Any(entry => reserved.Contains(entry.Key))) throw new InvalidOperationException("Shared native environment cannot override its home or parent identity");
        if (configuration.A("native_arguments").Any(value => value!.ToString().StartsWith("--listen", StringComparison.Ordinal) || value.ToString().StartsWith("--ws-", StringComparison.Ordinal) || value.ToString() is "--stdio" or "--startup-sign-out" or "--startup-oauth"))
            throw new InvalidOperationException("Shared native arguments cannot override transport or sign out the user");
    }
    internal CodexSharedHost(string path, Uri fixtureUpstream, string fixtureToken) : this(path) { upstream = fixtureUpstream; nativeToken = fixtureToken; fixture = true; }
    private async Task StartNative(CancellationToken ct) {
        if (await AdoptNative(ct)) return;
        var executable = CodexExecutable.Resolve(configuration.S("executable"), home);
        configuration["executable"] = executable; Atomic(configPath, configuration);
        configFingerprint = CodexSharedEndpoint.ConfigurationFingerprint(Path.Combine(home, "config.toml"));
        authFingerprint = CodexSharedEndpoint.Fingerprint(Path.Combine(home, "auth.json"));
        providersFingerprint = CodexSharedEndpoint.Fingerprint(configuration.S("providers_path"));
        var port = new TcpListener(IPAddress.Loopback, 0); port.Start(); var number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        nativeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        nativeTokenFile = Path.Combine(Path.GetDirectoryName(configPath)!, "native-token-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(nativeTokenFile, nativeToken, ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(nativeTokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-c", "features.code_mode_host=true", "-c", "cli_auth_credentials_store=\"file\"", "app-server", "--listen", "ws://127.0.0.1:" + number,
            "--ws-auth", "capability-token", "--ws-token-file", nativeTokenFile }) start.ArgumentList.Add(arg);
        // Installation may be invoked from an agent. Its current turn's tool binding must never become a service-wide identity.
        foreach (var key in new[] { "CODEX_MCP_PARENT_BINDING", "CODEX_MCP_PARENT_PID", "CODEX_DESKTOP_MCP_BINDINGS", "CODEX_WORK_REPL_CLI_PATH_IS_APP_INJECTED",
            "CODEX_APP_RUNTIME_CLI_PATH", "CODEX_APP_RUNTIME_GIT_PATH", "CODEX_APP_TOOLS_PIPE_PATH", "CODEX_APP_TOOLS_TOKEN", "CODEX_APP_TOOLS_CALLER_HOST_ID", "CODEX_ELECTRON_USER_DATA_PATH", "SKY_CUA_NATIVE_PIPE_DIRECTORY" }) start.Environment.Remove(key);
        start.Environment["CODEX_CLI_PATH"] = executable;
        start.Environment["CODEX_APP_RUNTIME_CLI_PATH"] = executable;
        start.Environment["CODEX_HOME"] = home;
        if (configuration.S("providers_path") is { Length: > 0 } providersPath)
            foreach (var entry in Read(providersPath)) if (entry.Value.S("api_key").Length > 0)
                start.Environment["CHUCKIE_CODEX_" + entry.Key.ToUpperInvariant() + "_KEY"] = entry.Value.S("api_key");
        foreach (var entry in configuration["environment"] as JsonObject ?? new()) start.Environment[entry.Key] = entry.Value!.ToString();
        var resources = configuration.S("desktop_resources");
        if (!Directory.Exists(resources)) resources = CodexSharedDesktopTools.Resources();
        if (resources.Length > 0) {
            start.Environment["CODEX_ELECTRON_RESOURCES_PATH"] = resources;
            var node = Path.Combine(resources, "cua_node", "bin", OperatingSystem.IsWindows() ? "node.exe" : "node");
            if (File.Exists(node)) start.Environment["CODEX_MCP_NODE_PATH"] = node;
            if (OperatingSystem.IsWindows() && desktopTools != null) {
                start.Environment["CODEX_APP_TOOLS_PIPE_PATH"] = desktopTools.PathName;
                foreach (var arg in new[] { "-c", "plugins.codex-app-tools@openai-bundled.mcp_servers.codex_app.enabled=true", "-c", "features.windows_sandbox_service=true",
                    "--plugin-mcp-launch-cwd", "unified-computer-use@openai-bundled", "cua_repl", home,
                    "--mcp-launch-cwd", "node_repl", Path.Combine(resources, "cua_node", "bin", "node_repl.exe"), home,
                    "--mcp-launch-cwd", "artifact_session", Path.Combine(resources, "cua_node", "bin", "node_repl.exe"), home }) start.ArgumentList.Add(arg);
            }
        }
        foreach (var value in configuration.A("native_arguments")) start.ArgumentList.Add(value!.ToString());
        native = Process.Start(start) ?? throw new IOException("Cannot start shared native server");
        var child = native;
        _ = Task.Run(async () => { while (await child.StandardOutput.ReadLineAsync() != null) { } });
        _ = Task.Run(async () => { while (await child.StandardError.ReadLineAsync() != null) { } });
        upstream = new Uri("ws://127.0.0.1:" + number);
        for (var attempt = 0; attempt < 60; attempt++) {
            ct.ThrowIfCancellationRequested();
            if (native.HasExited) throw new IOException("Shared native server exited during startup");
            try { using var probe = await OpenNative(ct); return; }
            catch (WebSocketException) { await Task.Delay(100, ct); }
        }
        throw new IOException("Shared native listener did not become ready");
    }
    private async Task<bool> AdoptNative(CancellationToken ct) {
        var saved = Read(Path.Combine(Path.GetDirectoryName(configPath)!, "status.json"));
        if (saved.L("native_pid") <= 0) return false;
        Process process;
        try { process = Process.GetProcessById((int)saved.L("native_pid")); }
        catch (ArgumentException) { return false; }
        try {
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != saved.L("native_started_ticks")) { process.Dispose(); return false; }
            if (!CodexSharedEndpoint.SameHome(home, saved.S("home")) || process.MainModule?.FileName != saved.S("native_executable") ||
                process.SessionId != Process.GetCurrentProcess().SessionId || !Uri.TryCreate(saved.S("native_url"), UriKind.Absolute, out var address) || address.Scheme != "ws" || address.Host != "127.0.0.1")
                throw new IOException("An existing native owner could not be verified; it was not stopped");
            var root = Path.GetDirectoryName(configPath)! + Path.DirectorySeparatorChar;
            var tokenPath = Path.GetFullPath(saved.S("native_token_file"));
            if (!tokenPath.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new IOException("Invalid native recovery record");
            nativeToken = await File.ReadAllTextAsync(tokenPath, ct); nativeTokenFile = tokenPath; upstream = address;
            using var probe = await OpenNative(ct);
            native = process;
            configFingerprint = saved.S("config_fingerprint"); authFingerprint = saved.S("auth_fingerprint"); providersFingerprint = saved.S("providers_fingerprint");
            return true;
        } catch { process.Dispose(); throw; }
    }
    private async Task<ClientWebSocket> OpenNative(CancellationToken ct) {
        var socket = new ClientWebSocket(); socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + nativeToken);
        try { await socket.ConnectAsync(upstream, ct); return socket; } catch { socket.Dispose(); throw; }
    }
    private bool Authorized(HttpContext context) {
        var supplied = context.Request.Headers.Authorization.ToString(); var expected = "Bearer " + token;
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));
    }
    internal async Task Handle(HttpContext context) {
        if (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)) { context.Response.StatusCode = 403; return; }
        var path = context.Request.Path.Value;
        var authenticated = Authorized(context);
        var desktop = path == "/desktop" && context.WebSockets.IsWebSocketRequest ? CodexSharedDesktopPeer.Trusted(context.Connection.RemotePort, context.Connection.LocalPort) : 0;
        if (!authenticated && desktop == 0) { context.Response.StatusCode = 401; return; }
        try {
            if (path == "/health" && context.Request.Method == "GET") {
                JsonObject status; await admission.WaitAsync(context.RequestAborted);
                try { status = Obj(("ready", native is { HasExited: false }), ("protocol", 1), ("native_pid", native?.Id), ("home", home), ("uncertain", uncertain), ("paused", paused),
                    ("config_fingerprint", configFingerprint), ("auth_fingerprint", authFingerprint), ("providers_fingerprint", providersFingerprint), ("desktop_connections", peers.Values.Count(peer => peer.Desktop != 0)), ("active_turns", turns.Count), ("pending_approvals", pending.Count), ("pending_configuration", Changed())); }
                finally { admission.Release(); }
                await context.Response.WriteAsJsonAsync(status); return;
            }
            if ((path == "/quiesce" || path == "/release") && context.Request.Method == "POST") {
                var body = await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? new();
                await admission.WaitAsync(context.RequestAborted);
                try {
                    RequireTransition(body);
                    if (path == "/quiesce") {
                        RequireIdle(); await RequireNativeIdle(context.RequestAborted);
                        var requested = body.S("transition_id");
                        transition = requested.Length is >= 32 and <= 128 ? requested : Convert.ToHexString(RandomNumberGenerator.GetBytes(24)); paused = true;
                        if (native != null) { foreach (var peer in peers.Values) peer.Dispose(); peers.Clear(); await StopNative(); await SaveStatus(); }
                    } else {
                        if (native == null && !shuttingDown && !fixture) { await StartNative(context.RequestAborted); await SaveStatus(); }
                        paused = false; transition = "";
                    }
                } finally { admission.Release(); }
                await context.Response.WriteAsJsonAsync(Obj(("paused", paused), ("transition_id", transition))); return;
            }
            if (path == "/shutdown" && context.Request.Method == "POST") {
                var body = await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? new();
                await admission.WaitAsync(context.RequestAborted);
                try { RequireTransition(body); RequireIdle(); await RequireNativeIdle(context.RequestAborted); paused = true; shuttingDown = true; foreach (var peer in peers.Values) peer.Dispose(); }
                finally { admission.Release(); }
                context.Response.OnCompleted(() => { Shutdown?.Invoke(); return Task.CompletedTask; });
                await context.Response.WriteAsJsonAsync(Obj(("stopping", true))); return;
            }
            if (path == "/acknowledge-unknown" && context.Request.Method == "POST") {
                var body = await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? new();
                if (!body.B("reviewed")) throw new CodexError("请先核对原会话历史和执行结果", 400, "review_required", "rejected");
                await admission.WaitAsync(context.RequestAborted);
                try { RequireTransition(body); RequireIdle(ignoreUncertain: true); await RequireNativeIdle(context.RequestAborted); uncertain = false; }
                finally { admission.Release(); }
                await context.Response.WriteAsJsonAsync(Obj(("acknowledged", true), ("replayed", false))); return;
            }
            if (path == "/pending" && context.Request.Method == "GET") {
                var session = context.Request.Query["session"].ToString();
                await admission.WaitAsync(context.RequestAborted);
                try { await context.Response.WriteAsJsonAsync(Obj(("data", new JsonArray(pending.Select(pair => {
                    var value = pair.Value.Message.DeepClone().AsObject(); value["id"] = pair.Key; return (JsonNode)value;
                }).Where(value => value["params"].S("threadId") == session).ToArray())), ("usage", usage.GetValueOrDefault(session)))); }
                finally { admission.Release(); } return;
            }
            if (path == "/reply" && context.Request.Method == "POST") {
                var body = await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? new();
                await admission.WaitAsync(context.RequestAborted);
                try {
                    var key = body.S("request_id");
                    if (!pending.TryGetValue(key, out var request) || request.Message["params"].S("threadId") != body.S("session_id"))
                        throw new CodexError("审批已过期，请刷新会话", 409, "approval_stale", "rejected");
                    // The bridge validates decisions using the retained native request; the gateway never expands a scope.
                    if (body["answer"] is not JsonObject answer) throw new CodexError("缺少审批回答");
                    pending.Remove(key); // Never retry a response whose delivery becomes unknown.
                    try { await SendNative(request.Peer, Obj(("id", request.Message["id"]), ("result", answer)), context.RequestAborted); }
                    catch { uncertain = true; throw new CodexError("审批结果尚未确认，请核对原会话；不会自动重发", 504, "delivery_unknown", "unknown"); }
                } finally { admission.Release(); }
                await context.Response.WriteAsJsonAsync(Obj(("accepted", true))); return;
            }
            if (path == "/reload" && context.Request.Method == "POST") {
                var body = await context.Request.ReadFromJsonAsync<JsonObject>(context.RequestAborted) ?? new();
                await admission.WaitAsync(context.RequestAborted);
                try {
                    RequireTransition(body); await Reload(context.RequestAborted);
                } finally { admission.Release(); }
                await context.Response.WriteAsJsonAsync(Obj(("reloaded", true))); return;
            }
            if ((path == "/rpc" || path == "/desktop") && context.WebSockets.IsWebSocketRequest) { await Forward(context, desktop); return; }
            context.Response.StatusCode = 404;
        } catch (CodexError error) {
            if (!context.Response.HasStarted) { context.Response.StatusCode = error.Status; await context.Response.WriteAsJsonAsync(Obj(("message", error.Message), ("code", error.Code), ("delivery", error.Delivery))); }
        }
    }
    private static bool Approval(string method) => method is "item/tool/requestUserInput" or "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or "item/permissions/requestApproval";
    private void RequireIdle(bool ignoreUncertain = false) {
        if (uncertain && !ignoreUncertain || turns.Count > 0 || processes.Count > 0 || pending.Count > 0 || peers.Values.Any(peer => peer.Calls.Values.Any(method => !ReadOnly(method))))
            throw new CodexError("共享 Codex 仍有任务、审批或结果待确认，未重启服务", 409, "shared_native_busy", "rejected");
    }
    private void RequireTransition(JsonObject body) {
        var supplied = body.S("transition_id");
        if (transition.Length > 0 && (supplied.Length != transition.Length || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(transition))))
            throw new CodexError("共享 Codex 正由另一连接切换配置，本次操作未投递", 409, "shared_native_busy", "rejected");
    }
    private static bool ReadOnly(string method) => method is "initialize" or "getAuthStatus" or "windowsSandbox/readiness" or "app/installed" ||
        method.EndsWith("/read", StringComparison.Ordinal) || method.EndsWith("/list", StringComparison.Ordinal) || method.EndsWith("/get", StringComparison.Ordinal);
    private bool Changed() => native != null && (!CodexExecutable.Complete(configuration.S("executable")) || configFingerprint != CodexSharedEndpoint.ConfigurationFingerprint(Path.Combine(home, "config.toml")) ||
        authFingerprint != CodexSharedEndpoint.Fingerprint(Path.Combine(home, "auth.json")) || providersFingerprint != CodexSharedEndpoint.Fingerprint(configuration.S("providers_path")));
    private async Task Reload(CancellationToken ct) {
        RequireIdle(); await RequireNativeIdle(ct); paused = true;
        foreach (var peer in peers.Values) peer.Dispose();
        peers.Clear(); await StopNative(); await StartNative(ct); await SaveStatus(); paused = false; transition = "";
    }
    private async Task RefreshWhenIdle(CancellationToken ct) {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try {
            while (await timer.WaitForNextTickAsync(ct)) {
                await admission.WaitAsync(ct);
                try {
                    if (!shuttingDown && !paused && (native == null || native.HasExited)) {
                        foreach (var peer in peers.Values) peer.Dispose(); peers.Clear(); turns.Clear(); processes.Clear(); pending.Clear();
                        await StopNative(); await StartNative(ct); await SaveStatus(); paused = false;
                    } else if (!shuttingDown && !paused && Changed()) await Reload(ct);
                }
                catch (Exception error) when (error is CodexError or IOException or HttpRequestException or WebSocketException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                finally { admission.Release(); }
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
    private async Task RequireNativeIdle(CancellationToken ct) {
        if (native == null) return; // A test-injected upstream has no owned process to restart.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = await OpenNative(timeout.Token); var sequence = 0;
        async Task<JsonObject> Call(string method, JsonObject parameters) {
            var id = ++sequence;
            await socket.SendAsync(Encoding.UTF8.GetBytes(Obj(("id", id), ("method", method), ("params", parameters)).ToJsonString()), WebSocketMessageType.Text, true, timeout.Token);
            while (await CodexRpc.ReadSocket(socket, timeout.Token) is { } text) {
                var response = JsonNode.Parse(text)!.AsObject();
                if (response.L("id") != id || response.ContainsKey("method")) continue;
                if (response["error"] != null) throw new CodexError("暂时无法核对原生任务，未重启共享 Codex", 409, "shared_native_busy", "rejected");
                return response["result"]?.AsObject() ?? new();
            }
            throw new IOException("Native task check disconnected");
        }
        await Call("initialize", Obj(("clientInfo", Obj(("name", "remotetool_idle_check"), ("version", "1"))), ("capabilities", Obj(("experimentalApi", true)))));
        await socket.SendAsync(Encoding.UTF8.GetBytes(Obj(("method", "initialized")).ToJsonString()), WebSocketMessageType.Text, true, timeout.Token);
        var loaded = await Call("thread/loaded/list", new());
        foreach (var id in loaded.A("data")) {
            var thread = (await Call("thread/read", Obj(("threadId", id), ("includeTurns", false))))["thread"];
            var queue = await Call("thread/queue/list", Obj(("threadId", id), ("limit", 1)));
            var terminals = await Call("thread/backgroundTerminals/list", Obj(("threadId", id)));
            if (thread?["status"].S("type") is not ("idle" or "notLoaded") || queue.A("data").Count > 0 || terminals.A("data").Count > 0)
                throw new CodexError("原生 Codex 仍有任务或队列消息，未重启共享服务", 409, "shared_native_busy", "rejected");
        }
    }
    private static string RequestKey(Peer peer, JsonNode id) => peer.Id + ":" + Hash(id.ToJsonString());
    private static async Task SendNative(Peer peer, JsonObject message, CancellationToken ct) {
        await peer.Write.WaitAsync(ct);
        try { await peer.Backend.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct); }
        finally { peer.Write.Release(); }
    }
    private static async Task SendFrontend(Peer peer, string message, CancellationToken ct) {
        await peer.FrontWrite.WaitAsync(ct);
        try { await peer.Frontend.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, ct); }
        finally { peer.FrontWrite.Release(); }
    }
    private async Task Forward(HttpContext context, int desktop) {
        ClientWebSocket source; WebSocket target; Peer peer;
        await admission.WaitAsync(context.RequestAborted);
        try {
            source = await OpenNative(context.RequestAborted);
            try { target = await context.WebSockets.AcceptWebSocketAsync(); } catch { source.Dispose(); throw; }
            peer = new Peer(Guid.NewGuid().ToString("N"), target, source, desktop); peers[peer.Id] = peer;
        } finally { admission.Release(); }
        using var connection = peer;
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        async Task Downstream() {
            while (await CodexRpc.ReadSocket(source, closed.Token) is { } text) {
                var message = JsonNode.Parse(text) as JsonObject ?? throw new IOException("Invalid native response");
                await admission.WaitAsync(closed.Token);
                try {
                    if (message.ContainsKey("method") && message["id"] != null && Approval(message.S("method"))) {
                        var key = RequestKey(peer, message["id"]); peer.ApprovalIds.Add(key); pending[key] = new(peer, message.DeepClone().AsObject());
                    }
                    if (!message.ContainsKey("method") && message["id"] != null && peer.Calls.Remove(message["id"].ToJsonString(), out var method)) {
                        if (method == "turn/start" && message["result"]?["turn"].S("id") is { Length: > 0 } turn && !completedTurns.Contains(turn)) turns.Add(turn);
                        if (peer.SpawnRequests.Remove(message["id"].ToJsonString(), out var spawned) && message["error"] != null) processes.Remove(spawned);
                    }
                    var turnId = message["params"]?["turn"].S("id");
                    if (message.S("method") == "turn/started" && !completedTurns.Contains(turnId)) turns.Add(turnId);
                    if (message.S("method") == "turn/completed") { turns.Remove(turnId); if (completedTurns.Count >= 4096) completedTurns.Clear(); completedTurns.Add(turnId); }
                    if (message.S("method") == "process/exited") processes.Remove(peer.Id + ":" + message["params"].S("processHandle"));
                    if (message.S("method") == "thread/tokenUsage/updated" && message["params"] is { } details) {
                        if (usage.Count >= 1024) usage.Remove(usage.Keys.First()); usage[details.S("threadId")] = details["tokenUsage"]?.DeepClone();
                    }
                } finally { admission.Release(); }
                await SendFrontend(peer, text, closed.Token);
            }
        }
        async Task Upstream() {
            while (await CodexRpc.ReadSocket(target, closed.Token) is { } text) {
                var message = JsonNode.Parse(text) as JsonObject ?? throw new IOException("Invalid native request");
                await admission.WaitAsync(closed.Token);
                try {
                    if ((paused || message.S("method") is "turn/start" or "thread/queue/add" or "thread/queue/start" && Changed()) && message.ContainsKey("method")) {
                        if (message["id"] != null) await SendFrontend(peer, Obj(("id", message["id"]), ("error", Obj(("code", -32002), ("message", "共享 Codex 正在切换配置，本次请求未投递")))).ToJsonString(), closed.Token);
                        continue;
                    }
                    if (message.ContainsKey("method") && message["id"] != null) {
                        var id = message["id"].ToJsonString(); peer.Calls[id] = message.S("method");
                        if (message.S("method") == "process/spawn" && message["params"].S("processHandle") is { Length: > 0 } handle) {
                            var key = peer.Id + ":" + handle; processes.Add(key); peer.SpawnRequests[id] = key;
                        }
                    }
                    else if (message["id"] != null) {
                        var key = RequestKey(peer, message["id"]);
                        if (peer.ApprovalIds.Contains(key) && !pending.Remove(key)) continue;
                    }
                    await SendNative(peer, message, closed.Token);
                } finally { admission.Release(); }
            }
        }
        var down = Downstream(); var up = Upstream();
        try { await Task.WhenAny(down, up); }
        finally {
            closed.Cancel(); peer.Dispose();
            try { await Task.WhenAll(down, up); } catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException or System.Text.Json.JsonException or ObjectDisposedException) { }
            await admission.WaitAsync();
            try {
                // A lost connection with an unacknowledged mutation cannot prove that it failed.
                if (peer.Calls.Values.Any(method => method is "turn/start" or "turn/steer" or "thread/compact/start" or "command/exec" or "process/spawn")) uncertain = true;
                if (processes.RemoveWhere(key => key.StartsWith(peer.Id + ":", StringComparison.Ordinal)) > 0) uncertain = true;
                foreach (var key in pending.Where(pair => pair.Value.Peer == peer).Select(pair => pair.Key).ToArray()) pending.Remove(key);
                peers.TryRemove(peer.Id, out _);
            } finally { admission.Release(); }
        }
    }
    private Task SaveStatus() {
        Atomic(Path.Combine(Path.GetDirectoryName(configPath)!, "status.json"), Obj(("pid", Environment.ProcessId), ("native_pid", native?.Id ?? 0), ("home", home), ("protocol", 1),
            ("native_started_ticks", native?.StartTime.ToUniversalTime().Ticks ?? 0), ("native_executable", native?.MainModule?.FileName), ("native_url", upstream?.ToString()), ("native_token_file", nativeTokenFile),
            ("config_fingerprint", configFingerprint), ("auth_fingerprint", authFingerprint), ("providers_fingerprint", providersFingerprint)));
        return Task.CompletedTask;
    }
    private async Task StopNative() {
        if (native != null) {
            if (!native.HasExited) native.Kill(true);
            await native.WaitForExitAsync(); native.Dispose(); native = null;
        }
        if (nativeTokenFile != null) File.Delete(nativeTokenFile);
    }
    public async ValueTask DisposeAsync() {
        var mayStop = native == null || native.HasExited || shuttingDown;
        if (!mayStop) try { RequireIdle(); await RequireNativeIdle(CancellationToken.None); mayStop = true; } catch (Exception error) when (error is CodexError or IOException or WebSocketException or OperationCanceledException) { }
        foreach (var peer in peers.Values) peer.Dispose();
        if (mayStop) await StopNative(); else native?.Dispose(); // Keep an active owner available for the next worker to adopt.
        if (desktopTools != null) await desktopTools.DisposeAsync();
    }
    internal static async Task Run(string path) {
        using var singleton = new Mutex(false, "Local\\RemoteTool-Native-" + Hash(Path.GetFullPath(path))[..24]);
        try { if (!singleton.WaitOne(0)) return; } catch (AbandonedMutexException) { }
        // Keep ownership on this thread until exit; don't release the mutex from an async continuation.
        await using var host = new CodexSharedHost(path);
        host.desktopTools = new CodexSharedDesktopTools(host.home, () => host.peers.Values.Where(peer => peer.Desktop != 0).Select(peer => peer.Desktop).ToArray());
        host.desktopTools.Start();
        await host.StartNative(CancellationToken.None);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = Path.GetDirectoryName(Path.GetFullPath(path)) });
        builder.Logging.ClearProviders(); builder.WebHost.UseKestrel().UseUrls(host.configuration.S("url"));
        await using var app = builder.Build(); app.UseWebSockets(); app.Run(host.Handle);
        host.Shutdown = app.Lifetime.StopApplication;
        await app.StartAsync(); await host.SaveStatus();
        using var refresh = new CancellationTokenSource(); var reloading = host.RefreshWhenIdle(refresh.Token);
        try { await app.WaitForShutdownAsync(); }
        finally { refresh.Cancel(); await reloading; }
    }
}

internal static class CodexSharedDesktopPeer
{
    // Match the TCP connection to its client process before accepting the desktop's credential-free handshake.
    internal static int Trusted(int clientPort, int serverPort) {
        if (!OperatingSystem.IsWindows()) return 0;
        var size = 0; GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
        if (size <= 0) return 0;
        var memory = Marshal.AllocHGlobal(size);
        try {
            if (GetExtendedTcpTable(memory, ref size, false, 2, 5, 0) != 0) return 0;
            var count = Marshal.ReadInt32(memory);
            using var current = Process.GetCurrentProcess();
            for (var index = 0; index < count; index++) {
                var offset = 4 + index * 24;
                if (Marshal.ReadInt32(memory, offset) != 5 || Marshal.ReadInt32(memory, offset + 4) != 0x0100007f || Marshal.ReadInt32(memory, offset + 12) != 0x0100007f) continue;
                int Port(int at) => (ushort)IPAddress.NetworkToHostOrder((short)Marshal.ReadInt32(memory, offset + at));
                if (Port(8) != clientPort || Port(16) != serverPort) continue;
                using var process = Process.GetProcessById(Marshal.ReadInt32(memory, offset + 20));
                return CodexDesktopSync.TrustedWindowsProcess(process.MainModule?.FileName ?? "", process.SessionId, current.SessionId) ? Root(process.Id) : 0;
            }
        } catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { Marshal.FreeHGlobal(memory); }
        return 0;
    }
    internal static int Root(int pid) {
        var snapshot = CreateToolhelp32Snapshot(2, 0); if (snapshot == new IntPtr(-1)) return 0;
        var parents = new Dictionary<int, int>(); var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        try { for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry)) parents[(int)entry.Pid] = (int)entry.Parent; }
        finally { CloseHandle(snapshot); }
        using var current = Process.GetCurrentProcess();
        bool Valid(int id) {
            try { using var process = Process.GetProcessById(id); return CodexDesktopSync.TrustedWindowsProcess(process.MainModule?.FileName ?? "", process.SessionId, current.SessionId); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
        if (!Valid(pid)) return 0;
        for (var count = 0; count < 32 && parents.TryGetValue(pid, out var parent) && parent != pid && Valid(parent); count++) pid = parent;
        return pid;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct ProcessEntry { public uint Size, Usage, Pid; public UIntPtr Heap; public uint Module, Threads, Parent; public int Priority; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name; }
    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
