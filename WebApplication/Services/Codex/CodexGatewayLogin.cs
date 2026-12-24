using System.Text.Json.Nodes;
using static RemoteTool.WebApi.Services.Codex.CodexJson;

namespace RemoteTool.WebApi.Services.Codex;

/** Read-only integration with the active Codex++ credential owner. */
internal static class CodexGatewayLogin
{
    internal static bool Owned(JsonObject auth) => auth.B("codex_plus_gateway") && !auth.B("codex_plus_native_owned");
    internal static JsonObject Read(string home, JsonObject saved) {
        try {
            var config = File.ReadAllText(Path.Combine(home, "config.toml"));
            if (!config.Contains("codex-plus-gateway.json", StringComparison.OrdinalIgnoreCase)) return null;
            var gateway = Path.Combine(Directory.GetParent(Path.GetFullPath(home))!.FullName, ".codex-session-delete", "gateway.json");
            if (!File.Exists(gateway)) return null;
            var identity = CodexAccountStore.Identity(saved);
            var previous = saved.ToJsonString();
            JsonObject newest = null;
            long newestExpiry = 0;
            foreach (var provider in CodexJson.Read(gateway).A("providers")) {
                if (provider?["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var active) && !active) continue;
                var raw = provider["relay"].S("authContents");
                if (raw.Length == 0) continue;
                JsonObject auth;
                try { auth = JsonNode.Parse(raw) as JsonObject; } catch (System.Text.Json.JsonException) { continue; }
                if (auth == null || !Owned(auth)) continue;
                JsonObject candidate;
                try { candidate = CodexAccountStore.Identity(auth); } catch (CodexError) { continue; }
                if (candidate.S("subject") != identity.S("subject") || candidate.S("email") != identity.S("email") ||
                    candidate.S("workspace_id") != identity.S("workspace_id")) continue;
                var expiry = AccessExpiry(auth);
                if (expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60 || expiry <= newestExpiry) continue;
                newest = auth; newestExpiry = expiry;
            }
            if (newest == null || newest.ToJsonString() == previous || newestExpiry < AccessExpiry(saved)) return null;
            return newest.DeepClone().AsObject();
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException or CodexError or InvalidOperationException) { return null; }
    }
    internal static long AccessExpiry(JsonObject auth) {
        try {
            var parts = auth["tokens"].S("access_token").Split('.');
            if (parts.Length != 3) return 0;
            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            return JsonNode.Parse(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='))).L("exp");
        } catch (Exception error) when (error is FormatException or System.Text.Json.JsonException) { return 0; }
    }
}
