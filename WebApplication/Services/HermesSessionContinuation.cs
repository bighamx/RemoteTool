using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RemoteTool.WebApi.Services;

/// <summary>Resuming an archived conversation must also restore its native sidebar flag.</summary>
internal static class HermesSessionContinuation
{
    public static async Task RestoreAsync(HermesBridge bridge, JsonElement request, string receipt, CancellationToken ct)
    {
        // Never turn a failed metadata update into an uncertain message submission or replay.
        try
        {
            if (!request.TryGetProperty("session_id", out var value) || value.ValueKind != JsonValueKind.String) return;
            var id = value.GetString();
            if (id == null || !Regex.IsMatch(id, "^[a-zA-Z0-9_-]{1,160}$")) return;
            var run = JsonNode.Parse(receipt) as JsonObject;
            if (string.IsNullOrEmpty(run?["run_id"]?.ToString()) ||
                run["delivery"]?.ToString() is "unknown" or "rejected" ||
                run["status"]?.ToString() is "unknown" or "acceptance_unknown") return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var current = await bridge.SendAsync(HttpMethod.Get, $"api/sessions/{id}", null, null, timeout.Token);
            current.EnsureSuccessStatusCode();
            var session = JsonNode.Parse(await current.Content.ReadAsStringAsync(timeout.Token))?["session"];
            if (session?["id"]?.ToString() != id || session["archived"]?.ToString() != "true") return;
            using var restored = await bridge.SendAsync(HttpMethod.Patch, $"api/sessions/{id}",
                JsonSerializer.SerializeToElement(new { archived = false }), null, timeout.Token);
            restored.EnsureSuccessStatusCode();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            Trace.TraceWarning("Hermes accepted message; session archive restoration needs retry: {0}", error.GetType().Name);
        }
    }
}
