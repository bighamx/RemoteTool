using RemoteTool.WebApi.Services;
using Microsoft.Extensions.Configuration;
using SQLite;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

var root = Path.Combine(Path.GetTempPath(), "chuckie-external-hermes-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var path = Path.Combine(root, "state.db");
const double now = 1791207000;
var count = 0;
void Check(bool valid, string message) { if (!valid) throw new Exception(message); count++; }
var settings = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(
    new Dictionary<string, string> { ["Hermes:KeyFile"] = Path.Combine(root, "credentials", "api-key.env") }).Build();
Check(new HermesSessionActivity(settings).DatabasePath == Path.Combine(RemoteToolPaths.HermesHome, "state.db"),
    "machine credential directory must not become the Hermes database directory");
settings["Hermes:HomeDirectory"] = root;
Check(new HermesSessionActivity(settings).DatabasePath == path, "explicit desktop Hermes directory wins");
JsonObject Read(string id, Func<string, double, bool> alive = null) => HermesSessionActivity.ReadDatabase(path, [id], true, now, alive ?? ((_, _) => true))[id];
SQLitePCL.Batteries_V2.Init();
using var db = new SQLiteConnection(path);
db.Execute("CREATE TABLE sessions(id TEXT PRIMARY KEY,parent_session_id TEXT,source TEXT,end_reason TEXT,model_config TEXT,last_activity_description TEXT,started_at REAL)");
db.Execute("CREATE TABLE session_turn_leases(conversation_id TEXT PRIMARY KEY,holder TEXT,acquired_at REAL,expires_at REAL)");
db.Execute("CREATE TABLE messages(id INTEGER PRIMARY KEY,session_id TEXT,role TEXT,timestamp REAL,tool_call_id TEXT,tool_calls TEXT,content TEXT,finish_reason TEXT,active INTEGER DEFAULT 1)");
db.Execute("INSERT INTO sessions VALUES('cli',NULL,'cli',NULL,'{}','Waiting for model',?)", now-100);
Check(!Read("cli")["running"].GetValue<bool>(), "open CLI session without a turn lease is idle");
db.Execute("INSERT INTO session_turn_leases VALUES('cli','pid=123:turn=t',?,?)", now-10, now+100);
var active = Read("cli");
Check(active["running"].GetValue<bool>() && active["started_at"].GetValue<long>() == (long)((now-10)*1000), "lease proves task and gives accurate start");
db.Execute("INSERT INTO sessions VALUES('bad',NULL,'cli',NULL,'{}','',?)", now-100);
db.Execute("INSERT INTO session_turn_leases VALUES('bad','bad-holder',?,?)", now-10, now+100);
foreach (var ids in new[] { new[] { "bad", "cli" }, new[] { "cli", "bad" } }) {
    var batch = HermesSessionActivity.ReadDatabase(path, ids, false, now, (holder, _) =>
        holder == "bad-holder" ? throw new InvalidOperationException("bad session fixture") : true);
    Check(!batch["bad"]["available"].GetValue<bool>() && batch["cli"]["running"].GetValue<bool>(),
        "one failed session cannot discard healthy activity before or after it");
}
Check(active["last_response_at"] == null, "no model response time is invented before first reply");
Check(!active.ToJsonString().Contains("pid=123"), "private lease holder is not exposed");
Check(!Read("cli", (_, _) => false)["running"].GetValue<bool>(), "dead or recycled process cannot keep a run active");
db.Execute("UPDATE session_turn_leases SET expires_at=? WHERE conversation_id='cli'", now-1);
Check(!Read("cli")["running"].GetValue<bool>(), "expired lease is idle even with a live process");
db.Execute("UPDATE session_turn_leases SET expires_at=? WHERE conversation_id='cli'", now+100);
db.Execute("INSERT INTO messages VALUES(1,'cli','assistant',?,NULL,?,NULL,'tool_calls',1)", now-100, "[{\"id\":\"old\",\"function\":{\"name\":\"old_tool\",\"arguments\":\"{}\"}}]");
db.Execute("INSERT INTO messages VALUES(2,'cli','assistant',?,NULL,?,NULL,'tool_calls',1)", now-9, "[{\"id\":\"a\",\"function\":{\"name\":\"terminal\",\"arguments\":\"{\\\"command\\\":\\\"echo hello\\\"}\"}},{\"id\":\"b\",\"function\":{\"name\":\"terminal\",\"arguments\":\"{}\"}}]");
db.Execute("INSERT INTO messages VALUES(3,'cli','tool',?,'a',NULL,'done',NULL,1)", now-8);
active = Read("cli");
var progress = active["progress"].AsArray();
Check(active["event_count"].GetValue<int>() == 2 && progress.Count == 2, "only current turn calls counted; simultaneous same-name tools retained");
Check(progress[0]["status"].ToString() == "completed" && progress[1]["status"].ToString() == "running", "call IDs pair completions without collapsing names");
Check(progress[0]["preview"].ToString() == "echo hello", "command preview excludes raw JSON wrapper");
Check(active["last_response_at"].GetValue<long>() == (long)((now-8)*1000), "tool result updates response clock");
var identity = active["activity_id"].ToString();
var duplicateArguments = """{"operations":[],"operations":[1],"command":"first","command":"last"}""";
db.Execute("UPDATE messages SET tool_calls=? WHERE id=2", new JsonArray(
    new JsonObject { ["id"] = "a", ["function"] = new JsonObject { ["name"] = "terminal", ["arguments"] = duplicateArguments } },
    new JsonObject { ["id"] = "b", ["function"] = new JsonObject { ["name"] = "terminal", ["arguments"] = "{}" } }
).ToJsonString());
Check(Read("cli")["progress"][0]["preview"].ToString() == "last", "duplicate model argument keys cannot break running activity or history");
db.Execute("INSERT INTO messages VALUES(4,'cli','tool',?,'b',NULL,'{\"error\":\"test error\"}',NULL,1)", now-7);
Check(Read("cli")["progress"][1]["status"].ToString() == "failed", "tool failures remain failures");
db.Execute("UPDATE session_turn_leases SET acquired_at=? WHERE conversation_id='cli'", now-2);
active = Read("cli");
Check(active["activity_id"].ToString() != identity && active["event_count"].GetValue<int>() == 0, "new turn has a different identity and excludes older tools");
db.Execute("UPDATE session_turn_leases SET acquired_at=? WHERE conversation_id='cli'", now-10);
for (var i=0; i<40; i++) db.Execute("INSERT INTO messages VALUES(?, 'cli','assistant',?,NULL,?,NULL,'tool_calls',1)", 10+i, now-6+i*0.01, "[{\"id\":\"c"+i+"\",\"function\":{\"name\":\"test\",\"arguments\":\"{}\"}}]");
active = Read("cli");
Check(active["event_count"].GetValue<int>() == 42 && active["progress"].AsArray().Count == 30, "total count survives compact display limit");
db.Execute("UPDATE sessions SET end_reason='compression' WHERE id='cli'");
db.Execute("INSERT INTO sessions VALUES('tip','cli','cli',NULL,'{}','Running tool',?)", now-5);
db.Execute("INSERT INTO sessions VALUES('branch','cli','cli',NULL,'{\"_branched_from\":\"cli\"}','',?)", now-1);
Check(Read("tip")["running"].GetValue<bool>() && Read("cli")["running"].GetValue<bool>(), "compression root and tip share the same active turn");
Check(!Read("branch")["running"].GetValue<bool>(), "independent branch never borrows parent's lease");
db.Execute("DELETE FROM session_turn_leases");
Check(!Read("cli")["running"].GetValue<bool>() && Read("cli")["progress"].AsArray().Count == 0, "lease release removes execution panel despite old calls");
byte[] HashDatabase() {
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    return SHA256.HashData(stream);
}
var before = HashDatabase();
Read("cli");
Check(before.SequenceEqual(HashDatabase()), "observation never writes the native database");
Check(Read("missing")["available"].GetValue<bool>() && !Read("missing")["running"].GetValue<bool>(), "missing session is not running and is not created");
var missing = Path.Combine(root, "missing.db");
Check(!HermesSessionActivity.ReadDatabase(missing, ["cli"], true)["cli"]["available"].GetValue<bool>() && !File.Exists(missing), "unavailable database is not created");
var realNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/1000.0;
db.Execute("INSERT INTO session_turn_leases VALUES('cli',?,?,?)", $"pid={Environment.ProcessId}:turn=kernel-check", realNow, realNow+120);
Check(HermesSessionActivity.ReadDatabase(path, ["cli"], true, realNow)["cli"]["running"].GetValue<bool>(), "real kernel process liveness proves active lease");
db.Execute("UPDATE session_turn_leases SET acquired_at=?", new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).ToUnixTimeSeconds()-10);
Check(!HermesSessionActivity.ReadDatabase(path, ["cli"], true, realNow)["cli"]["running"].GetValue<bool>(), "real newer process cannot adopt an older PID lease");
db.Execute("UPDATE session_turn_leases SET holder='pid=2147483647:turn=gone',acquired_at=?", realNow);
Check(!HermesSessionActivity.ReadDatabase(path, ["cli"], true, realNow)["cli"]["running"].GetValue<bool>(), "missing kernel process is idle");
db.Execute("UPDATE session_turn_leases SET holder='unverifiable-owner'");
Check(!HermesSessionActivity.ReadDatabase(path, ["cli"], true, realNow)["cli"]["available"].GetValue<bool>(), "unverifiable owner is unknown rather than guessed idle");
if (args.Length == 2 && args[0] == "--probe") {
    var actual = HermesSessionActivity.ReadDatabase(args[1], ["20261004_222746_dc3963"], true);
    var snapshot = actual.Values.First();
    Console.WriteLine("Native CLI snapshot: " + new JsonObject {
        ["available"] = snapshot["available"]?.DeepClone(), ["running"] = snapshot["running"]?.DeepClone(),
        ["source"] = snapshot["source"]?.DeepClone(), ["event_count"] = snapshot["event_count"]?.DeepClone(),
        ["started_at"] = snapshot["started_at"]?.DeepClone(), ["last_response_at"] = snapshot["last_response_at"]?.DeepClone(),
    }.ToJsonString());
}
var nativeRuns = Path.Combine(root, "runs_idempotency.db");
using (var runDb = new SQLiteConnection(nativeRuns)) {
    runDb.Execute("CREATE TABLE run_idempotency(run_id TEXT,status_json TEXT,updated_at REAL)");
    void Run(string id, string session, string status, double updated) => runDb.Execute(
        "INSERT INTO run_idempotency VALUES(?,?,?)", id,
        new JsonObject { ["session_id"] = session, ["status"] = status }.ToJsonString(), updated);
    Run("desktop-active", "desktop", "running", now);
    Run("desktop-stopping", "desktop", "stopping", now + 1);
    Run("desktop-ended", "desktop", "cancelled", now + 2);
    Run("other-active", "other", "running", now + 3);
    runDb.Execute("INSERT INTO run_idempotency VALUES('malformed','{',?)", now + 4);
    Check(HermesSessionActivity.ReadActiveRunCandidates(nativeRuns, "desktop").SequenceEqual(["desktop-stopping", "desktop-active"]),
        "desktop native runs absent from the mobile registry are discovered in newest order, excluding terminal/other/malformed rows");
    Check(HermesSessionActivity.ReadActiveRunCandidates(nativeRuns, "unknown").Count == 0,
        "another session cannot acquire the desktop run");
    Check(new HermesSessionActivity(settings).ActiveRunCandidates("desktop").Count == 2,
        "native runs use the configured Hermes directory, not the credentials directory");
}
var absentRuns = Path.Combine(root, "absent-runs.db");
using (var admissions = new SQLiteConnection(path)) {
    admissions.Execute("CREATE TABLE session_admissions(seq INTEGER,request_id TEXT,target_session_id TEXT,principal_id TEXT,status TEXT)");
    admissions.Execute("INSERT INTO session_admissions VALUES(1,'lost-run','desktop','api','unknown'),(2,'queued-run','desktop','api','queued'),(3,'foreign','desktop','other','unknown'),(4,'other-session','other','api','unknown')");
    var candidates = HermesSessionActivity.ReadUnknownRunCandidates(path, "desktop");
    Check(candidates.SequenceEqual(["lost-run"]), "native unknown blockers are discovered ahead of queued followers within the API session scope");
    var native = new JsonObject { ["run_id"] = "lost-run", ["session_id"] = "desktop", ["status"] = "unknown", ["admission_id"] = "old-admission", ["execution_generation"] = 5 };
    var checkedIds = new List<string>();
    var recovery = await HermesRunRecovery.FindAsync(candidates, "desktop", id => { checkedIds.Add(id); return Task.FromResult<JsonObject?>(native); });
    Check(recovery?["admission_id"]?.ToString() == "old-admission" && checkedIds.SequenceEqual(["lost-run"]), "candidate discovery is confirmed by the native authenticated run response");
    Check(HermesRunRecovery.Receipt(native, "other") == null, "another session cannot reuse a recovery receipt");
    native["execution_generation"] = null;
    Check(HermesRunRecovery.Receipt(native, "desktop") == null, "missing native generation cannot be guessed");
    native["execution_generation"] = 5; native["status"] = "terminal";
    Check(HermesRunRecovery.Receipt(native, "desktop") == null, "a settled turn is not offered for recovery");
}
Check(HermesSessionActivity.ReadUnknownRunCandidates(absentRuns, "desktop").Count == 0 && !File.Exists(absentRuns), "unknown-run discovery never creates a database");
var provenancePath = Path.Combine(root, "message-provenance.db");
using (var provenance = new SQLiteConnection(provenancePath)) {
    provenance.Execute("CREATE TABLE messages(id INTEGER PRIMARY KEY,role TEXT,display_kind TEXT,display_metadata TEXT)");
    provenance.Execute("INSERT INTO messages VALUES(1,'user','internal_notification',?)", "{\"gateway_input_owner\":\"private-owner\"}");
    provenance.Execute("INSERT INTO messages VALUES(2,'user','internal_notification','{}')");
    provenance.Execute("INSERT INTO messages VALUES(3,'user','internal_notification',?)", "{\"gateway_input_owner\":123}");
    provenance.Execute("INSERT INTO messages VALUES(4,'user',NULL,NULL)");
    var flags = HermesSessionActivity.ReadMessageEditability(provenancePath, [1,2,3,4,999]);
    Check(flags[1] && !flags[2] && !flags[3], "gateway input can be edited while synthetic and malformed notifications cannot");
    Check(!flags.ContainsKey(4) && !flags.ContainsKey(999), "provenance hints do not guess missing or ordinary message states");
    Check(!System.Text.Json.JsonSerializer.Serialize(flags).Contains("private-owner"), "history editability never exposes gateway ownership identifiers");
}
Check(HermesSessionActivity.ReadActiveRunCandidates(absentRuns, "desktop").Count == 0 && !File.Exists(absentRuns),
    "read-only discovery never creates a missing native run database");
Check(HermesSessionActivity.ReadActiveRunCandidates(nativeRuns, "../other").Count == 0,
    "invalid session identity cannot discover a run");
Console.WriteLine($"External Hermes activity checks: {count} passed; temporary fixture: {root}");
// sqlite-net's provider can retain handles until process exit; this is an isolated temp fixture.

// The running native HTTP server can omit message_uid even with the new schema.
// Exercise the actual read-only history annotation against an isolated native store.
var identityHome = Path.Combine(root, "uid-history");
Directory.CreateDirectory(identityHome);
var identityDb = Path.Combine(identityHome, "state.db");
using (var native = new SQLiteConnection(identityDb)) {
    native.Execute("CREATE TABLE messages(id INTEGER PRIMARY KEY,session_id TEXT,display_order INTEGER,active INTEGER,compacted INTEGER,timestamp REAL,message_uid TEXT,role TEXT,content TEXT)");
    native.Execute("INSERT INTO messages VALUES(1,'s',1,1,0,100,'uid-user','user','request')");
    native.Execute("INSERT INTO messages VALUES(2,'s',2,1,0,100,'uid-assistant','assistant','reply')");
    native.Execute("INSERT INTO messages VALUES(3,'s',3,0,1,100,'uid-compacted','assistant','archived reply')");
    native.Execute("INSERT INTO messages VALUES(4,'s',4,1,0,100,'uid-tool','tool','output')");
    native.Execute("INSERT INTO messages VALUES(5,'s',5,1,0,100,'uid-db','assistant','native uid wins')");
    native.Execute("INSERT INTO messages VALUES(6,'other',6,1,0,100,'uid-private','assistant','other session')");
}
var identitySettings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string> { ["Hermes:HomeDirectory"] = identityHome }).Build();
var projection = new JsonObject { ["data"] = new JsonArray(
    new JsonObject { ["id"] = 1, ["role"] = "user" },
    new JsonObject { ["id"] = 2, ["role"] = "assistant" },
    new JsonObject { ["id"] = 4, ["role"] = "tool" },
    new JsonObject { ["id"] = 5, ["role"] = "assistant", ["message_uid"] = "uid-upstream" },
    new JsonObject { ["id"] = 6, ["role"] = "assistant" }) };
var identityHash = SHA256.HashData(File.ReadAllBytes(identityDb));
new HermesSessionActivity(identitySettings).AnnotateHistory("s", projection);
var projected = projection["data"].AsArray();
Check(projected[0]["message_uid"].ToString() == "uid-user" && projected[1]["message_uid"].ToString() == "uid-assistant", "native user and assistant UID backfill");
Check(projected[2]["message_uid"].ToString() == "uid-compacted" && projected[3]["message_uid"].ToString() == "uid-tool", "compacted and tool rows retain native identity and order");
Check(projected[4]["message_uid"].ToString() == "uid-upstream" && projected[5]["message_uid"] == null, "upstream UID wins; another session is never exposed");
Check(identityHash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(identityDb))), "UID projection never writes the Hermes database");
Console.WriteLine("Hermes UID history annotation checks passed.");
