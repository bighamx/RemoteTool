using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

internal static class HermesSessionContinuationChecks
{
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }
    private sealed class Native : HttpMessageHandler
    {
        public bool Archived = true, FailRead, FailPatch;
        public string Session = "continued";
        public readonly List<string> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath != "/api/sessions/continued") throw new Exception("Wrong session route");
            if (request.Method == HttpMethod.Patch)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (body != "{\"archived\":false}" || request.Headers.Contains("Idempotency-Key"))
                    throw new Exception("Restore must only change archive metadata, never replay input");
                if (!FailPatch) Archived = false;
            }
            return new HttpResponseMessage((request.Method == HttpMethod.Get ? FailRead : FailPatch)
                ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { session = new { id = Session, archived = Archived } }), Encoding.UTF8, "application/json")
            };
        }
    }
    public static async Task Run(Assembly assembly)
    {
        var folder = Path.Combine(Path.GetTempPath(), "hermes-continue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var key = Path.Combine(folder, "fixture.env");
            await File.WriteAllTextAsync(key, "API_SERVER_KEY=isolated-fixture-key");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Hermes:KeyFile"] = key, ["Hermes:BaseUrl"] = "http://127.0.0.1:8642/"
            }).Build();
            var type = assembly.GetType("RemoteTool.WebApi.Services.HermesSessionContinuation", true)!;
            var method = type.GetMethod("RestoreAsync")!;
            var bridgeType = assembly.GetType("RemoteTool.WebApi.Services.HermesBridge", true)!;
            async Task<Native> Check(string receipt, bool archived = true, string session = "continued", bool failRead = false, bool failPatch = false)
            {
                var native = new Native { Archived = archived, Session = session, FailRead = failRead, FailPatch = failPatch };
                var bridge = Activator.CreateInstance(bridgeType, new Factory(native), config)!;
                await (Task)method.Invoke(null, [bridge, JsonSerializer.SerializeToElement(new { session_id = "continued" }), receipt, CancellationToken.None])!;
                return native;
            }
            const string accepted = "{\"run_id\":\"native-run\",\"status\":\"queued\"}";
            var restored = await Check(accepted);
            if (restored.Archived || restored.Calls.Count != 2) throw new Exception("Accepted continuation must restore archived session through native PATCH");
            var active = await Check(accepted, archived: false);
            if (active.Calls.Count != 1) throw new Exception("Ordinary conversation must not be patched");
            foreach (var receipt in new[] { "{}", "{\"run_id\":\"x\",\"delivery\":\"rejected\"}", "{\"run_id\":\"x\",\"delivery\":\"unknown\"}", "{\"run_id\":\"x\",\"status\":\"acceptance_unknown\"}", "{\"run_id\":\"x\",\"status\":\"unknown\"}" })
                if ((await Check(receipt)).Calls.Count != 0) throw new Exception("Uncertain or rejected input must not restore archive");
            if ((await Check(accepted, session: "other")).Calls.Count != 1) throw new Exception("Native session identity must be verified");
            if ((await Check(accepted, failRead: true)).Calls.Count != 1 ||
                !(await Check(accepted, failPatch: true)).Archived) throw new Exception("Metadata failures must preserve successful submission without replay");
            Console.WriteLine("PASS: Hermes continuation native restore; ordinary, rejected, uncertain, wrong-session and failed metadata paths (10 checks)");
        }
        finally { Directory.Delete(folder, true); }
    }
}
