using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteTool.WebApi.Services.Codex;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

if (args.Length == 3 && args[0] == "--verify-live-resume") {
    var liveEndpoint = CodexSharedEndpoint.Find(args[1]) ?? throw new Exception("Shared native endpoint is not enabled");
    await using var live = new CodexRpc(liveEndpoint, _ => Task.CompletedTask);
    await live.Initialize();
    var liveResumed = await live.Call("thread/resume", Obj(("threadId", args[2])));
    if (liveResumed["thread"].S("id") != args[2] || liveResumed["thread"].A("turns").Count != 0) throw new Exception("Metadata-only live resume failed");
    var page = await live.Call("thread/turns/list", Obj(("threadId", args[2]), ("limit", 1), ("itemsView", "notLoaded"), ("sortDirection", "desc")));
    Console.WriteLine($"PASS: live shared chat resumes with metadata only ({Encoding.UTF8.GetByteCount(liveResumed.ToJsonString())} bytes); paged history remains accessible ({page.A("data").Count} turns); no messages sent");
    return;
}

var directory = Path.Combine(Path.GetTempPath(), "remotetool-shared-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var checks = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
async Task Wait(Func<bool> condition) { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); while (!condition()) await Task.Delay(10, timeout.Token); }
async Task<Microsoft.AspNetCore.Builder.WebApplication> Server(RequestDelegate action) {
    var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build(); app.UseWebSockets(); app.Run(action); await app.StartAsync(); return app;
}
string Address(Microsoft.AspNetCore.Builder.WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single().TrimEnd('/') + "/";
var answers = new ConcurrentBag<JsonObject>(); var nativeCalls = new ConcurrentBag<string>();
var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
await using var native = await Server(async context => {
    if (context.Request.Headers.Authorization != "Bearer native-fixture") { context.Response.StatusCode = 401; return; }
    using var socket = await context.WebSockets.AcceptWebSocketAsync(); var owner = "";
    async Task Send(JsonObject message, bool fragmented = false) {
        var data = Encoding.UTF8.GetBytes(message.ToJsonString());
        if (!fragmented) { await socket.SendAsync(data, WebSocketMessageType.Text, true, context.RequestAborted); return; }
        for (var offset = 0; offset < data.Length; offset += 10003) {
            var length = Math.Min(10003, data.Length - offset);
            await socket.SendAsync(data.AsMemory(offset, length), WebSocketMessageType.Text, offset + length == data.Length, context.RequestAborted);
        }
    }
    try {
        while (await CodexRpc.ReadSocket(socket, context.RequestAborted) is { } text) {
            var message = JsonNode.Parse(text).AsObject(); var method = message.S("method"); var p = message["params"] as JsonObject ?? new();
            if (method.Length == 0) { answers.Add(Obj(("owner", owner), ("native_id", message["id"]), ("result", message["result"]))); continue; }
            nativeCalls.Add(method);
            if (method == "initialized") continue;
            if (method == "turn/start") { socket.Abort(); return; }
            if (method == "hold") await release.Task;
            var result = method switch {
                "echo" => p.DeepClone().AsObject(),
                "thread/resume" => Obj(("thread", Obj(("id", p["threadId"]), ("legacyHistory", p.S("threadId") == "long-history" && !p.B("excludeTurns") ? new string('x', 17 * 1024 * 1024) : ""))), ("request", p)),
                "large" => Obj(("text", new string('中', 600000))),
                _ => new JsonObject()
            };
            await Send(Obj(("id", message["id"]), ("result", result)), method == "large");
            if (method == "exit-process") await Send(Obj(("method", "process/exited"), ("params", Obj(("processHandle", p["processHandle"]), ("exitCode", 0)))));
            if (method == "question") {
                owner = p.S("session");
                await Send(Obj(("id", "same-native-id"), ("method", "item/tool/requestUserInput"),
                    ("params", Obj(("threadId", owner), ("turnId", "turn-" + owner), ("questions", new JsonArray())))));
            }
        }
    } catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
});
var configPath = CodexSharedEndpoint.ConfigurationPath(directory); Directory.CreateDirectory(Path.GetDirectoryName(configPath));
Atomic(configPath, Obj(("enabled", true), ("home", directory), ("url", "http://127.0.0.1:1/"), ("token", new string('a', 64)), ("executable", "fixture")));
await using var host = new CodexSharedHost(configPath, new Uri(Address(native).Replace("http:", "ws:")), "native-fixture");
await using var gateway = await Server(host.Handle);
var config = Read(configPath); config["url"] = Address(gateway); Atomic(configPath, config);
var endpoint = CodexSharedEndpoint.Find(directory);
var volatileConfig = Path.Combine(directory, "fingerprint.toml");
File.WriteAllText(volatileConfig, "model = \"a\"\n[mcp_servers.node_repl.env]\nSKY_CUA_NATIVE_PIPE_DIRECTORY = \"first\"\n");
var fingerprint = CodexSharedEndpoint.ConfigurationFingerprint(volatileConfig);
File.WriteAllText(volatileConfig, "model = \"a\"\n[mcp_servers.node_repl.env]\nSKY_CUA_NATIVE_PIPE_DIRECTORY = \"second\"\n");
Check(CodexSharedEndpoint.ConfigurationFingerprint(volatileConfig) == fingerprint, "Runtime pipe refresh must not trigger an endless reload loop");
File.WriteAllText(volatileConfig, "model = \"b\"\n[mcp_servers.node_repl.env]\nSKY_CUA_NATIVE_PIPE_DIRECTORY = \"second\"\n");
Check(CodexSharedEndpoint.ConfigurationFingerprint(volatileConfig) != fingerprint, "Real model configuration changes must still be detected");
using (var http = new HttpClient(new HttpClientHandler { UseProxy = false })) {
    Check((await http.GetAsync(new Uri(endpoint.Address, "health"))).StatusCode == HttpStatusCode.Unauthorized, "Unauthenticated health must be rejected");
}
using (var untrusted = new ClientWebSocket()) {
    untrusted.Options.Proxy = null;
    try { await untrusted.ConnectAsync(new UriBuilder(endpoint.Address) { Scheme = "ws", Path = "desktop" }.Uri, CancellationToken.None); throw new Exception("Untrusted desktop accepted"); }
    catch (WebSocketException) { checks++; }
}
var incomingA = Channel.CreateUnbounded<JsonObject>(); var incomingB = Channel.CreateUnbounded<JsonObject>();
await using var a = new CodexRpc(endpoint, message => { incomingA.Writer.TryWrite(message); return Task.CompletedTask; }, "model_provider=\"provider-a\"", "model_context_window=200000");
await using var b = new CodexRpc(endpoint, message => { incomingB.Writer.TryWrite(message); return Task.CompletedTask; });
await Task.WhenAll(a.Initialize(), b.Initialize());
var parallel = await Task.WhenAll(Enumerable.Range(0, 20).Select(async index => await (index % 2 == 0 ? a : b).Call("echo", Obj(("index", index), ("text", "中文 literal $() `")))));
Check(parallel.Select((row, index) => row.L("index") == index && row.S("text") == "中文 literal $() `").All(value => value), "Concurrent responses must stay with their callers");
var request = Obj(("threadId", "thread"), ("config", Obj(("model_context_window", 100000))));
var resumed = await a.Call("thread/resume", request);
Check(resumed["request"].S("modelProvider") == "provider-a", "Provider override must be passed per native resume");
Check(resumed["request"]?["config"].L("model_context_window") == 100000, "Explicit request settings must win over connection defaults");
Check(request["modelProvider"] == null, "Caller request must not be mutated");
Check(resumed["request"].B("excludeTurns") && request["excludeTurns"] == null, "Shared resume must request metadata only without mutating the caller or hydrating unbounded chat history");
Check((await a.Call("thread/resume", Obj(("threadId", "long-history"))))["thread"].S("id") == "long-history" && a.Ready, "A chat with oversized legacy history must resume over the real gateway without disconnecting");
Check((await a.Call("large", new())).S("text").Length == 600000, "Large fragmented Unicode replies must survive the entire gateway");
await a.Call("question", Obj(("session", "session-a"))); await b.Call("question", Obj(("session", "session-b")));
using var eventTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
await incomingA.Reader.ReadAsync(eventTimeout.Token); await incomingB.Reader.ReadAsync(eventTimeout.Token);
var pendingA = (await endpoint.Control("pending?session=session-a")).A("data");
var pendingB = (await endpoint.Control("pending?session=session-b")).A("data");
Check(pendingA.Count == 1 && pendingB.Count == 1 && pendingA[0].S("id") != pendingB[0].S("id"), "Identical native IDs from different connections must remain isolated");
try { await endpoint.Control("reply", Obj(("session_id", "session-b"), ("request_id", pendingA[0]["id"]), ("answer", new JsonObject()))); throw new Exception("Cross-session approval accepted"); }
catch (CodexError error) when (error.Code == "approval_stale") { checks++; }
var answer = Obj(("answers", Obj(("q", Obj(("answers", new JsonArray("ok")))))));
await endpoint.Control("reply", Obj(("session_id", "session-a"), ("request_id", pendingA[0]["id"]), ("answer", answer)));
await Wait(() => answers.Count == 1);
Check(answers.Single().S("owner") == "session-a" && answers.Single().S("native_id") == "same-native-id", "Approval must return to its original native connection and preserve ID type");
await a.Write(Obj(("id", "same-native-id"), ("result", answer))); // A simultaneous desktop reply must not be delivered twice.
await a.Call("echo", new());
Check(answers.Count == 1, "Duplicate approval response must be suppressed");
try { await endpoint.Control("reload", new()); throw new Exception("Reload with pending approval accepted"); }
catch (CodexError error) when (error.Code == "shared_native_busy") { checks++; }
await endpoint.Control("reply", Obj(("session_id", "session-b"), ("request_id", pendingB[0]["id"]), ("answer", answer)));
await Wait(() => answers.Count == 2);
var held = a.Call("hold", new()); await Wait(() => nativeCalls.Contains("hold"));
try { await endpoint.Control("quiesce", new()); throw new Exception("Quiesce with in-flight call accepted"); }
catch (CodexError error) when (error.Code == "shared_native_busy") { checks++; }
release.SetResult(); await held;
await a.Call("process/spawn", Obj(("processHandle", "same-handle"))); await b.Call("process/spawn", Obj(("processHandle", "same-handle")));
try { await endpoint.Control("quiesce", new()); throw new Exception("Active background process was ignored"); }
catch (CodexError error) when (error.Code == "shared_native_busy") { checks++; }
await a.Call("exit-process", Obj(("processHandle", "same-handle")));
try { await endpoint.Control("quiesce", new()); throw new Exception("One client's process exit released another client's background process"); }
catch (CodexError error) when (error.Code == "shared_native_busy") { checks++; }
await b.Call("exit-process", Obj(("processHandle", "same-handle")));
await b.Call("echo", new());
var transition = (await endpoint.Control("quiesce", new())).S("transition_id"); var holder = endpoint with { Transition = transition }; var before = nativeCalls.Count;
try { await a.Call("echo", Obj(("should_not_send", true))); throw new Exception("Paused request was forwarded"); }
catch (CodexError) { checks++; }
Check(nativeCalls.Count == before, "Maintenance rejection must occur before native delivery");
try { await endpoint.Control("release", new()); throw new Exception("Another connection released the active transition"); }
catch (CodexError error) when (error.Code == "shared_native_busy") { checks++; }
await holder.Control("release", new()); await a.Call("echo", new());
await b.DisposeAsync(); Check((await a.Call("echo", Obj(("alive", true)))).B("alive"), "Closing one client must not stop shared service or other clients");
try { await a.Call("turn/start", Obj(("threadId", "uncertain"))); throw new Exception("Lost mutation reply reported success"); }
catch (CodexError error) { Check(error.Delivery == "unknown", "Lost mutation delivery must stay unknown"); }
await Wait(() => !a.Ready && !a.Running);
Check(!a.Ready && !a.Running, "A disconnected shared transport must stop reporting initialized readiness");
await Wait(asyncUncertain);
bool asyncUncertain() => endpoint.Control("health").GetAwaiter().GetResult().B("uncertain");
try { await endpoint.Control("reload", new()); throw new Exception("Uncertain mutation was discarded by reload"); }
catch (CodexError error) when (error.Code == "shared_native_busy") { checks++; }
Check(nativeCalls.Count(value => value == "turn/start") == 1, "Uncertain native mutation must never be replayed");
try { await endpoint.Control("acknowledge-unknown", new()); throw new Exception("Unknown delivery was cleared without explicit review"); }
catch (CodexError error) when (error.Code == "review_required") { checks++; }
var acknowledged = await endpoint.Control("acknowledge-unknown", Obj(("reviewed", true)));
Check(acknowledged.B("acknowledged") && !acknowledged.B("replayed") && nativeCalls.Count(value => value == "turn/start") == 1, "Explicit maintenance acknowledgment must not replay or classify the original operation");
Console.WriteLine($"Shared native gateway: {checks} checks passed (real WebSocket chain; isolated simulated native server)");
if (args.Length == 1 && OperatingSystem.IsWindows()) {
    var setupHome = Path.Combine(directory, "setup-home"); Directory.CreateDirectory(setupHome);
    File.WriteAllText(Path.Combine(setupHome, "config.toml"), "model = \"fixture\"\n");
    using (var database = new SQLite.SQLiteConnection(Path.Combine(setupHome, "backup-fixture.sqlite"))) database.Execute("CREATE TABLE fixture(value TEXT)");
    Directory.CreateDirectory(Path.Combine(setupHome, "sqlite"));
    using (var database = new SQLite.SQLiteConnection(Path.Combine(setupHome, "sqlite", "codex-dev.db"))) database.Execute("CREATE TABLE fixture(value TEXT)");
    var bridgeConfig = Path.Combine(directory, "setup-bridge.json");
    Atomic(bridgeConfig, Obj(("home", setupHome), ("executable", Path.GetFullPath(args[0])), ("state_folder", directory)));
    var startup = new FakeStartup(); var original = Environment.GetEnvironmentVariable("CODEX_APP_SERVER_WS_URL", EnvironmentVariableTarget.User);
    await CodexSharedSetup.Run("enable", bridgeConfig, startup);
    var installed = CodexSharedEndpoint.Find(setupHome); var ready = await installed.Control("health");
    Check(ready.B("ready"), "Installer staged worker must actually start and pass authenticated readiness");
    var receipt = Read(Path.Combine(setupHome, "remotetool-native", "installation.json"));
    Check(startup.EnvironmentValue == receipt.S("installed_url") && startup.Runs.Values.Contains(receipt.S("installed_run")), "Desktop URL and login startup must use the staged worker");
    Check(receipt.S("installed_run").Contains("remotetool-native") && receipt.S("installed_run").Contains("worker"), "Login startup must not depend on the IIS shadow-copy directory");
    var backup = receipt.S("backup"); Check(File.Exists(Path.Combine(backup, "config.toml")), "Installer backs up existing user configuration");
    using (var database = new SQLite.SQLiteConnection(Path.Combine(backup, "backup-fixture.sqlite"))) Check(database.ExecuteScalar<string>("PRAGMA integrity_check") == "ok", "Installer makes consistent, verified SQLite backups");
    using (var database = new SQLite.SQLiteConnection(Path.Combine(backup, "sqlite", "codex-dev.db"))) Check(database.ExecuteScalar<string>("PRAGMA integrity_check") == "ok", "Desktop state database is backed up consistently too");
    var token = installed.Token;
    var ownerStatus = Read(Path.Combine(setupHome, "remotetool-native", "status.json"));
    using (var owner = System.Diagnostics.Process.GetProcessById((int)ownerStatus.L("pid"))) { owner.Kill(); await owner.WaitForExitAsync(); }
    installed = await installed.Refresh();
    Check((await installed.Control("health")).L("native_pid") == ready.L("native_pid"), "Bridge wake-up recovers its staged worker without replacing the surviving native process");
    using (var nativeProcess = System.Diagnostics.Process.GetProcessById((int)ready.L("native_pid"))) {
        using var handoff = new CodexHandoff(Obj(("shared_native", true), ("cli_pid", nativeProcess.Id), ("cli_started_ticks", nativeProcess.StartTime.ToUniversalTime().Ticks)), "unused", (_, _) => { });
        await handoff.Retire();
        Check((await installed.Control("health")).L("native_pid") == nativeProcess.Id && !nativeProcess.HasExited, "Retiring an old bridge must not terminate its shared native service");
    }
    await CodexSharedSetup.Run("enable", bridgeConfig, startup);
    Check(CodexSharedEndpoint.Find(setupHome).Token == token, "Repeated setup preserves active credentials");
    await CodexSharedSetup.Run("disable", bridgeConfig, startup);
    Check(startup.EnvironmentValue == "previous-environment" && startup.Runs.Values.All(value => value == "previous-run"), "Rollback restores previous startup settings");
    Check(CodexSharedEndpoint.Find(setupHome) == null && File.Exists(Path.Combine(setupHome, "state_5.sqlite")), "Rollback disables routing while retaining native user data");
    Check(Environment.GetEnvironmentVariable("CODEX_APP_SERVER_WS_URL", EnvironmentVariableTarget.User) == original, "Installer tests do not change the actual user's startup configuration");
    Console.WriteLine($"Shared native total: {checks} checks passed; installer used an isolated home and in-memory OS settings");
}

sealed class FakeStartup : CodexSharedSetup.IStartup {
    public string EnvironmentValue { get; set; } = "previous-environment";
    internal readonly Dictionary<string,string> Runs = new();
    public string ReadRun(string name) => Runs.GetValueOrDefault(name, "previous-run");
    public void WriteRun(string name, string value) { if (value == null) Runs.Remove(name); else Runs[name] = value; }
    public void Notify() { }
}
