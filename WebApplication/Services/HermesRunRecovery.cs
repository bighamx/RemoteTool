using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RemoteTool.WebApi.Services;

/// <summary>Only native authenticated receipts can authorize an unknown-execution recovery.</summary>
public static class HermesRunRecovery
{
    public static JsonObject? Receipt(JsonObject run, string session) {
        if (run["status"]?.ToString() != "unknown" || run["session_id"]?.ToString() != session) return null;
        foreach (var field in new[] { "run_id", "admission_id" })
            if (!Regex.IsMatch(run[field]?.ToString() ?? "", "^[a-zA-Z0-9_-]{1,160}$")) return null;
        if (run["execution_generation"] is not JsonValue value) return null;
        if (!value.TryGetValue<long>(out var generation)) {
            if (!value.TryGetValue<int>(out var integer)) return null;
            generation = integer;
        }
        if (generation <= 0) return null;
        return new JsonObject { ["status"] = "unknown", ["session_id"] = session,
            ["run_id"] = run["run_id"]!.DeepClone(), ["admission_id"] = run["admission_id"]!.DeepClone(), ["execution_generation"] = generation };
    }

    public static async Task<JsonObject?> FindAsync(IEnumerable<string> candidates, string session, Func<string, Task<JsonObject?>> read) {
        foreach (var id in candidates) {
            var run = await read(id);
            if (run != null && run["run_id"]?.ToString() == id && Receipt(run, session) is { } receipt) return receipt;
        }
        return null;
    }
}
