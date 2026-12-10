using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using RemoteTool.WebApi.Services.RemoteControl;

namespace RemoteTool.WebApi.Services;

/// <summary>The native gateway authenticates Windows control clients as its desktop user.</summary>
internal static class HermesInteractiveAction
{
    public static async Task<JsonElement> Invoke(string python, string script, string source, string home,
        string action, JsonElement? body, CancellationToken ct)
    {
        var folder = Path.Combine(RemoteToolPaths.ProgramData, "hermes-actions", Guid.NewGuid().ToString("N"));
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { InteractiveProcessLauncher.GetInteractiveUserSid(), WindowsIdentity.GetCurrent().User!.Value, "S-1-5-18" }.Distinct())
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).Create(acl);
        var request = Path.Combine(folder, "request.json");
        var response = Path.Combine(folder, "result.json");
        var launched = false;
        try
        {
            await File.WriteAllTextAsync(request, JsonSerializer.Serialize(new { source, home, request = new { action, body } }), ct);
            if (new[] { python, script, source, request }.Any(path => path.Contains('"') || !Path.IsPathFullyQualified(path)))
                throw new InvalidOperationException("Hermes 管理组件路径无效");
            var result = InteractiveProcessLauncher.LaunchInInteractiveSession($"\"{python}\" \"{script}\" --request-file \"{request}\"", source);
            if (!result.Success) throw new InvalidOperationException("无法连接桌面用户的 Hermes，请确认用户已登录");
            launched = true;
            while (!File.Exists(response)) await Task.Delay(100, ct);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(response, ct));
            return document.RootElement.Clone();
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException("撤回结果尚未确认，请刷新会话核对；不会自动重发", error);
        }
        finally
        {
            // If the receipt is still uncertain, leave the private handoff for diagnosis.
            // Never terminate the gateway or retry a mutation to obtain a new receipt.
            if (!launched || File.Exists(response))
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
