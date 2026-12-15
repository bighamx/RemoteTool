using System.Reflection;
using System.Text.Json.Nodes;

internal static class HermesContextCacheChecks
{
    public static void Run(Assembly assembly) {
        var type = assembly.GetType("RemoteTool.WebApi.Controllers.HermesController", true)!;
        var fresh = type.GetMethod("ContextFresh", BindingFlags.NonPublic | BindingFlags.Static)!;
        var remember = type.GetMethod("RememberContext", BindingFlags.NonPublic | BindingFlags.Static)!;
        var field = type.GetField("ContextCache", BindingFlags.NonPublic | BindingFlags.Static)!;
        var now = DateTime.UtcNow;
        JsonObject State(long revision, bool running) => new() { ["revision"] = revision, ["running"] = running };
        bool Fresh(DateTime at, string stamp, JsonObject? state) => (bool)fresh.Invoke(null, [(at, 20000L, 1000000L, stamp), state, now])!;
        if (!Fresh(now.AddMinutes(-5), "1:false", State(1, false)) || Fresh(now, "1:false", State(2, false)) ||
            Fresh(now, "1:false", State(1, true)) || Fresh(now.AddSeconds(-31), "1:true", State(1, true)) ||
            Fresh(now.AddSeconds(-31), "", null)) throw new Exception("Context cache must track transcript/state and bound active or unknown snapshots");
        var id = "isolated-context-" + Guid.NewGuid().ToString("N");
        remember.Invoke(null, [id, now, 40000L, 1000000L, State(2, false)]);
        remember.Invoke(null, [id, now.AddSeconds(-1), 10000L, 1000000L, State(1, false)]);
        var cache = field.GetValue(null)!;
        var entries = (System.Collections.IEnumerable)cache;
        var found = false;
        foreach (var entry in entries) {
            var key = entry.GetType().GetProperty("Key")!.GetValue(entry)!.ToString()!;
            if (!key.EndsWith(id, StringComparison.Ordinal)) continue;
            var value = ((DateTime At, long Tokens, long Limit, string Revision))entry.GetType().GetProperty("Value")!.GetValue(entry)!;
            if (value.Tokens != 40000 || value.Revision != "2:false") throw new Exception("Older queued reads must not replace the latest detail snapshot");
            found = true;
        }
        if (!found) throw new Exception("Detail snapshot was not shared with list context cache");
        Console.WriteLine("PASS: Hermes context cache revision/state invalidation, active TTL and out-of-order detail/list updates");
    }
}
