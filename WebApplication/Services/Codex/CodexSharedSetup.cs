using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using SQLite;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

namespace RemoteTool.WebApi.Services.Codex;

// Explicit operator command. Building or deploying the Web application never changes desktop startup.
internal static class CodexSharedSetup
{
    internal interface IStartup {
        string EnvironmentValue { get; set; }
        string ReadRun(string name);
        void WriteRun(string name, string value);
        void Notify();
    }
    private sealed class WindowsStartup : IStartup {
        public string EnvironmentValue { get => Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.User); set => Environment.SetEnvironmentVariable(Variable, value, EnvironmentVariableTarget.User); }
        public string ReadRun(string name) { using var run = Registry.CurrentUser.OpenSubKey(RunKey); return run?.GetValue(name)?.ToString(); }
        public void WriteRun(string name, string value) { using var run = Registry.CurrentUser.CreateSubKey(RunKey); if (value == null) run.DeleteValue(name, false); else run.SetValue(name, value); }
        public void Notify() => BroadcastEnvironment();
    }
    private const string Variable = "CODEX_APP_SERVER_WS_URL";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string RunName(string home) => "RemoteToolCodexNative-" + Hash(Path.GetFullPath(home))[..12];
    internal static async Task Run(string action, string bridgeConfig, IStartup startup = null) {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Automatic desktop setup is currently verified on Windows only");
        var settings = Read(Path.GetFullPath(bridgeConfig)); var home = settings.S("home");
        if (!Path.IsPathFullyQualified(home)) throw new InvalidOperationException("A fully qualified Codex home is required");
        var path = CodexSharedEndpoint.ConfigurationPath(home); var root = Path.GetDirectoryName(path)!;
        if (action == "plan") {
            Console.WriteLine(Obj(("home", home), ("configuration", path), ("startup", "current-user Run entry"), ("desktop_environment", Variable),
                ("shared", CodexSharedEndpoint.Find(home) != null), ("restarts_desktop", false), ("sends_messages", false)).ToJsonString()); return;
        }
        Secure(root);
        if (action == "acknowledge-unknown") {
            var endpoint = CodexSharedEndpoint.Find(home) ?? throw new InvalidOperationException("Shared native routing is not enabled");
            await endpoint.Control("acknowledge-unknown", Obj(("reviewed", true)));
            Console.WriteLine("Unknown results acknowledged for maintenance. No request was replayed and no message receipt was changed."); return;
        }
        var receiptPath = Path.Combine(root, "installation.json");
        startup ??= new WindowsStartup();
        if (action == "disable") {
            var rollback = Read(receiptPath);
            if (rollback.Count == 0) throw new InvalidOperationException("No setup receipt; existing settings were retained");
            var endpoint = CodexSharedEndpoint.Find(home);
            try {
                if (endpoint != null) { endpoint = endpoint with { Transition = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) }; await endpoint.Control("quiesce", new()); }
                var value = Read(path); value["enabled"] = false; Atomic(path, value);
                if (startup.EnvironmentValue == rollback.S("installed_url")) startup.EnvironmentValue = rollback["previous_environment"]?.GetValue<string>();
                if (startup.ReadRun(RunName(home)) == rollback.S("installed_run")) startup.WriteRun(RunName(home), rollback["previous_run"]?.GetValue<string>());
                startup.Notify();
                if (endpoint != null) await endpoint.Control("shutdown", new());
                Console.WriteLine("Shared native service disabled; previous startup settings restored; data and backups retained.");
            } catch { if (endpoint != null) try { await endpoint.Control("release", new()); } catch { } throw; }
            return;
        }
        if (action != "enable") throw new ArgumentException("Expected plan, enable, disable or acknowledge-unknown");
        if (Environment.GetEnvironmentVariable("CODEX_APP_SERVER_FORCE_CLI", EnvironmentVariableTarget.User) == "1" || Environment.GetEnvironmentVariable("CODEX_APP_SERVER_FORCE_CLI") == "1")
            throw new InvalidOperationException("CODEX_APP_SERVER_FORCE_CLI=1 would bypass shared desktop transport; startup settings were not changed");
        var existing = Read(path);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var backup = Path.Combine(root, "backups", stamp); Secure(backup);
        if (File.Exists(path)) File.Copy(path, Path.Combine(backup, "connection.json"));
        foreach (var file in new[] { "config.toml", "auth.json", ".codex-global-state.json" }) if (File.Exists(Path.Combine(home, file))) File.Copy(Path.Combine(home, file), Path.Combine(backup, file));
        SQLitePCL.Batteries_V2.Init();
        var databases = Directory.EnumerateFiles(home, "*.sqlite", SearchOption.TopDirectoryOnly)
            .Concat(new[] { Path.Combine(home, "sqlite", "codex-dev.db") }.Where(File.Exists));
        foreach (var database in databases) {
            var destination = Path.Combine(backup, Path.GetRelativePath(home, database)); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var source = new SQLiteConnection(database, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex)) { source.BusyTimeout = TimeSpan.FromSeconds(5); source.Backup(destination); }
            using var check = new SQLiteConnection(destination, SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.FullMutex);
            if (check.ExecuteScalar<string>("PRAGMA integrity_check") != "ok") throw new IOException("Codex database backup integrity check failed");
        }
        var port = (int)existing.L("port");
        if (port is < 1024 or > 65535) { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); }
        var token = existing.S("token"); if (token.Length < 32) token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var executable = CodexExecutable.Resolve(settings.S("executable"), home);
        var currentDll = typeof(CodexSharedSetup).Assembly.Location;
        var sources = Directory.EnumerateFiles(AppContext.BaseDirectory).Where(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)).ToArray();
        var runtimes = Path.Combine(AppContext.BaseDirectory, "runtimes");
        var nativeFiles = Directory.Exists(runtimes) ? Directory.EnumerateFiles(runtimes, "*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".so", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)).ToArray() : [];
        var manifest = sources.Concat(nativeFiles).OrderBy(file => Path.GetRelativePath(AppContext.BaseDirectory, file), StringComparer.Ordinal)
            .Select(file => Path.GetRelativePath(AppContext.BaseDirectory, file) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
        var bundle = Path.Combine(root, "worker", Hash(string.Join('\n', manifest))[..16]);
        Secure(bundle);
        foreach (var file in sources) {
            var target = Path.Combine(bundle, Path.GetFileName(file));
            if (!File.Exists(target)) File.Copy(file, target);
            else if (!SHA256.HashData(File.ReadAllBytes(file)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(target)))) throw new IOException("Shared worker bundle mismatch");
        }
        foreach (var file in nativeFiles) {
            var target = Path.Combine(bundle, "runtimes", Path.GetRelativePath(runtimes, file)); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!File.Exists(target)) File.Copy(file, target);
            else if (!SHA256.HashData(File.ReadAllBytes(file)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(target)))) throw new IOException("Shared native dependency mismatch");
        }
        Atomic(Path.Combine(bundle, "bundle-manifest.json"), Obj(("sha256", new JsonArray(manifest.Select(value => (JsonNode)JsonValue.Create(value)).ToArray()))));
        var dll = Path.Combine(bundle, Path.GetFileName(currentDll));
        var dotnet = RemoteTool.WebApi.Services.RemoteControl.InteractiveProcessLauncher.GetDotnetPath();
        var command = $"\"{dotnet}\" \"{dll}\" --codex-shared-host \"{path}\"";
        var desktopUrl = $"ws://127.0.0.1:{port}/desktop";
        var previousEnvironment = startup.EnvironmentValue;
        var previousRun = startup.ReadRun(RunName(home));
        var receipt = Read(receiptPath);
        if (receipt.Count == 0 || !existing.B("enabled")) receipt = Obj(("previous_environment", previousEnvironment), ("previous_run", previousRun));
        receipt["installed_url"] = desktopUrl; receipt["installed_run"] = command; receipt["backup"] = backup; receipt["worker_assembly"] = dll; receipt["dotnet"] = dotnet;
        Atomic(receiptPath, receipt);
        var config = Obj(("enabled", true), ("home", home), ("url", $"http://127.0.0.1:{port}/"), ("port", port), ("token", token), ("executable", executable),
            ("providers_path", Path.Combine(settings.S("state_folder", Path.GetDirectoryName(Path.GetFullPath(bridgeConfig))!), "providers.json")));
        foreach (var key in new[] { "desktop_resources", "native_arguments", "environment" }) if (existing[key] != null) config[key] = existing[key]!.DeepClone();
        var started = false;
        try {
            Atomic(path, config);
            var endpoint = CodexSharedEndpoint.Find(home)!;
            try {
                var health = await endpoint.Control("health");
                if (!health.B("ready") || health.L("protocol") != 1 || !CodexSharedEndpoint.SameHome(home, health.S("home")))
                    throw new InvalidOperationException("Existing shared native service is not ready or belongs to another home; startup settings were not changed");
            }
            catch (Exception connectionFailure) when (connectionFailure is HttpRequestException or TaskCanceledException) {
                // Windows shell launch detaches inherited console/pipe handles from the installing agent's terminal.
                var start = new ProcessStartInfo(dotnet) { UseShellExecute = OperatingSystem.IsWindows(), WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true, WorkingDirectory = bundle };
                foreach (var argument in new[] { dll, "--codex-shared-host", path }) start.ArgumentList.Add(argument);
                using var child = Process.Start(start) ?? throw new IOException("Cannot start shared native worker");
                started = true;
                var ready = false;
                for (var attempt = 0; attempt < 80; attempt++) {
                    await Task.Delay(250);
                    try { var health = await endpoint.Control("health"); if (health.B("ready") && CodexSharedEndpoint.SameHome(home, health.S("home"))) { ready = true; break; } }
                    catch (Exception error) when (error is HttpRequestException or TaskCanceledException or CodexError) { }
                }
                if (!ready) throw new IOException("Shared native worker did not become ready; desktop startup was not changed");
            }
            startup.WriteRun(RunName(home), command);
            startup.EnvironmentValue = desktopUrl; startup.Notify();
            Console.WriteLine("Shared native service ready. Current-user automatic startup configured. Restart desktop only after its tasks finish. Rollback backup: " + backup);
        } catch {
            if (started) try { await CodexSharedEndpoint.Find(home)!.Control("shutdown", new()); } catch { }
            if (existing.Count > 0) Atomic(path, existing); else { config["enabled"] = false; Atomic(path, config); }
            startup.EnvironmentValue = previousEnvironment; startup.WriteRun(RunName(home), previousRun); startup.Notify();
            throw;
        }
    }
    internal static void Secure(string path) {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); return; }
        using var user = WindowsIdentity.GetCurrent(); var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { user.User!, new SecurityIdentifier("S-1-5-18") })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(acl);
    }
    private static void BroadcastEnvironment() => SendMessageTimeout(new IntPtr(0xffff), 0x001a, IntPtr.Zero, "Environment", 2, 3000, out _);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wparam, string lparam, uint flags, uint timeout, out IntPtr result);
}
