using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

namespace RemoteTool.WebApi.Services.Codex;

// Stable, same-user pipe for the bundled desktop MCP. Resolve the current desktop on each new connection.
// Frames, parent metadata, token fields and request IDs pass through unchanged; lost calls are never replayed.
internal sealed class CodexSharedDesktopTools(string home, Func<int[]> desktopRoots) : IAsyncDisposable
{
    private readonly CancellationTokenSource shutdown = new();
    private readonly string name = "RemoteTool-CodexTools-" + Hash(Path.GetFullPath(home))[..24];
    private Task listening;
    internal string PathName => @"\\.\pipe\" + name;
    internal void Start() { if (OperatingSystem.IsWindows()) listening = Listen(); }
    private async Task Listen() {
        while (!shutdown.IsCancellationRequested) {
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(shutdown.Token); _ = Handle(pipe); }
            catch (OperationCanceledException) { pipe.Dispose(); break; }
            catch { pipe.Dispose(); throw; }
        }
    }
    private async Task Handle(NamedPipeServerStream caller) {
        using (caller) {
            JsonNode request = null; var sent = false;
            try {
                var header = new byte[4]; await caller.ReadExactlyAsync(header, shutdown.Token);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 1 or > 8 * 1024 * 1024) throw new IOException("Invalid desktop MCP frame");
                var payload = new byte[length]; await caller.ReadExactlyAsync(payload, shutdown.Token);
                request = JsonNode.Parse(payload);
                var roots = desktopRoots().Distinct().ToArray();
                if (roots.Length != 1) throw new IOException("桌面应用工具暂不可用：请保持一个 Codex 桌面实例连接到共享服务");
                using var target = await Find(roots[0], shutdown.Token);
                await target.WriteAsync(header, shutdown.Token); sent = true;
                await target.WriteAsync(payload, shutdown.Token); await target.FlushAsync(shutdown.Token);
                using var ended = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                var up = caller.CopyToAsync(target, ended.Token); var down = target.CopyToAsync(caller, ended.Token);
                await Task.WhenAny(up, down); ended.Cancel();
                try { await Task.WhenAll(up, down); } catch (Exception error) when (error is IOException or OperationCanceledException) { }
            } catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException) {
                if (!sent && request?["id"] != null && caller.IsConnected) {
                    var response = Encoding.UTF8.GetBytes(Obj(("jsonrpc", "2.0"), ("id", request["id"]), ("error", Obj(("code", -32001), ("message", error is OperationCanceledException ? "桌面工具连接已关闭" : "Codex 桌面工具未就绪，本次调用未投递")))).ToJsonString());
                    var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, response.Length);
                    try { await caller.WriteAsync(header); await caller.WriteAsync(response); await caller.FlushAsync(); } catch (IOException) { }
                }
            }
        }
    }
    private static async Task<NamedPipeClientStream> Find(int root, CancellationToken ct) {
        foreach (var path in Directory.EnumerateFiles(@"\\.\pipe\", "codex-app-tools-*")) {
            var pipe = new NamedPipeClientStream(".", System.IO.Path.GetFileName(path), PipeDirection.InOut, PipeOptions.Asynchronous);
            try {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMilliseconds(300));
                await pipe.ConnectAsync(timeout.Token);
                if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) && CodexSharedDesktopPeer.Root((int)pid) == root) return pipe;
            } catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException) { }
            pipe.Dispose();
        }
        throw new IOException("Current desktop tool pipe is unavailable");
    }
    internal static string Resources() {
        if (!OperatingSystem.IsWindows()) return "";
        foreach (var process in Process.GetProcessesByName("ChatGPT")) using (process) {
            try {
                using var current = Process.GetCurrentProcess(); var path = process.MainModule?.FileName ?? "";
                if (!CodexDesktopSync.TrustedWindowsProcess(path, process.SessionId, current.SessionId)) continue;
                var resources = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, "resources");
                if (File.Exists(System.IO.Path.Combine(resources, "cua_node", "bin", "node_repl.exe"))) return resources;
            } catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return "";
    }
    public async ValueTask DisposeAsync() { shutdown.Cancel(); if (listening != null) await listening; shutdown.Dispose(); }
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint pid);
}
