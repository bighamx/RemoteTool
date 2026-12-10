using RemoteTool.WebApi.Services;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.AccessControl;
using System.Security.Principal;

await HermesNativeChecks.Run();

var fixture = Path.Combine(Path.GetTempPath(), "chuckie-attachment-check-" + Guid.NewGuid().ToString("N"));
var count = 0;
void Check(bool valid, string name) { if (!valid) throw new Exception(name); count++; }
JsonElement Body(string session, string[] ids = null) => JsonSerializer.SerializeToElement(new { session_id = session, input = "测试", attachment_ids = ids ?? [] });
try {
    var simplified = ToolHistoryCache.HermesTools(new JsonNode[] {
        new JsonObject { ["id"] = 1, ["role"] = "assistant", ["tool_calls"] = new JsonArray(
            new JsonObject { ["id"] = "patch", ["function"] = new JsonObject { ["name"] = "apply_patch", ["arguments"] = "*** Begin Patch\n*** Update File: app.kt\nsecret patch body\n*** End Patch" } },
            new JsonObject { ["id"] = "shell", ["function"] = new JsonObject { ["name"] = "terminal", ["arguments"] = "{\"command\":\"build\"}" } }) },
        new JsonObject { ["id"] = 2, ["role"] = "tool", ["tool_call_id"] = "shell", ["content"] = "{\"exit_code\":1}" }
    }, false);
    Check(simplified[0]["category"].ToString() == "file_change" && simplified[0]["description"].ToString() == "app.kt", "patch details contain paths but no patch body");
    Check(simplified[0]["status"].ToString() == "unknown" && simplified[1]["status"].ToString() == "failed", "missing output stays unknown and nonzero exit is failure");
    var toolSummary = ToolHistoryCache.Summary("fixture", simplified, null);
    Check(toolSummary["tools"].GetValue<int>() == 1 && toolSummary["file_changes"].GetValue<int>() == 1, "separate tool and file modification counts");
    var many = new JsonArray(Enumerable.Range(0, 61).Select(index => (JsonNode)ToolHistoryCache.Tool(index.ToString(), "terminal", JsonValue.Create("build"), "completed")).ToArray());
    ToolHistoryCache.Save("hermes", "cache-check", "1", many, false, "v1");
    Check(ToolHistoryCache.Read("hermes", "cache-check", "1", 0, true, "v1")["data"].AsArray().Count == 50, "tool details are paged without raw output");
    Check(ToolHistoryCache.Read("hermes", "cache-check", "1", 50, true, "v1")["data"].AsArray().Count == 11, "tool detail second page remains accessible");
    Check(ToolHistoryCache.Read("hermes", "cache-check", "1", 0, true, "v2") == null, "source revision invalidates cached details");
    Check(ToolHistoryCache.Read("hermes", "other-session", "1", 0, true, "v1") == null, "cache cannot leak across sessions");
    ToolHistoryCache.Keep("hermes", "cache-check", new());
    Check(ToolHistoryCache.Read("hermes", "cache-check", "1", 0, true, "v1") == null, "removed turns are purged after rewind");
    Directory.CreateDirectory(fixture);
    if (OperatingSystem.IsWindows()) {
        var permissionRoot = Path.Combine(fixture, "upload-permissions");
        Directory.CreateDirectory(permissionRoot);
        var user = WindowsIdentity.GetCurrent().User!;
        var original = new DirectoryInfo(permissionRoot).GetAccessControl();
        var limited = new DirectorySecurity();
        limited.SetAccessRuleProtection(true, false);
        limited.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ReadAndExecute | FileSystemRights.ReadPermissions,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        try {
            new DirectoryInfo(permissionRoot).SetAccessControl(limited);
            RemoteTool.WebApi.Services.Codex.CodexAttachmentAccess.Ensure(permissionRoot, user.Value);
            File.WriteAllText(Path.Combine(permissionRoot, "upload.txt"), "readable upload");
            Check(File.ReadAllText(Path.Combine(permissionRoot, "upload.txt")) == "readable upload", "interactive worker can read and write after ACL repair");
            var repaired = new DirectoryInfo(permissionRoot).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            RemoteTool.WebApi.Services.Codex.CodexAttachmentAccess.Ensure(permissionRoot, user.Value);
            Check(repaired == new DirectoryInfo(permissionRoot).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access), "valid attachment ACL is not rewritten");
        } finally { new DirectoryInfo(permissionRoot).SetAccessControl(original); }
    }
    var sourceVersion = Path.Combine(fixture, "source-version.txt"); File.WriteAllText(sourceVersion, "old");
    ToolHistoryCache.Save("codex", "cache-check", "1", many, false, path: sourceVersion);
    Check(ToolHistoryCache.Read("codex", "cache-check", "1", 0, true) != null, "unchanged source returns cached data");
    File.WriteAllText(sourceVersion, "new longer source");
    Check(ToolHistoryCache.Read("codex", "cache-check", "1", 0, true) == null, "source rewrite invalidates cached detail even without a message read");
    JsonNode ToolFixture() => new JsonObject { ["data"] = new JsonArray(
        new JsonObject { ["id"] = 1, ["role"] = "user", ["content"] = "first", ["timestamp"] = 1 },
        new JsonObject { ["id"] = 2, ["role"] = "assistant", ["content"] = "", ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "call-a" }) },
        new JsonObject { ["id"] = 3, ["role"] = "tool", ["tool_call_id"] = "call-a", ["content"] = "large result" },
        new JsonObject { ["id"] = 4, ["role"] = "assistant", ["content"] = "done", ["timestamp"] = 2 },
        new JsonObject { ["id"] = 5, ["role"] = "user", ["content"] = "second", ["timestamp"] = 3 },
        new JsonObject { ["id"] = 6, ["role"] = "assistant", ["content"] = "", ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "call-b" }) },
        new JsonObject { ["id"] = 7, ["role"] = "tool", ["tool_call_id"] = "call-b", ["content"] = "live result", ["timestamp"] = 4 }) };
    var finished = CompletedToolHistory.Reduce(ToolFixture(), false)["data"].AsArray();
    Check(finished.All(row => row["role"].ToString() != "tool" && row["tool_calls"] == null), "completed history sends no tool details");
    Check(finished.Count(row => row["type"]?.ToString() == "toolSummary") == 2 && finished.Where(row => row["type"]?.ToString() == "toolSummary").All(row => row["tool_count"].GetValue<int>() == 1), "completed calls counted once despite matching results");
    var activeTools = CompletedToolHistory.Reduce(ToolFixture(), true, 3000, "active-tool-fixture")["data"].AsArray();
    Check(activeTools.All(row => row["id"]?.ToString() != "7"), "raw tool output is excluded from chat bubbles");
    Check(ToolHistoryCache.Read("hermes", "active-tool-fixture", "active", 0, true)["data"][0]["status"].ToString() == "completed", "active tool results remain available through progress details");
    Check(activeTools.Any(row => row["id"]?.ToString() == "6" && row["tool_calls"] != null), "active turn keeps tool arguments");
    Check(activeTools.Count(row => row["type"]?.ToString() == "toolSummary") == 1, "only completed turn gets tool summary");
    var raw = new JsonArray();
    for (var index = 1; index <= 120; index++) {
        raw.Add(new JsonObject { ["id"] = index * 10, ["role"] = "user", ["content"] = "message " + index });
        for (var tool = 1; tool <= 4; tool++) raw.Add(new JsonObject { ["id"] = index * 10 + tool, ["role"] = "tool", ["content"] = "hidden" });
    }
    JsonNode Window(string from = null, string older = null) => AgentHistoryWindow.Select(new JsonObject { ["data"] = raw.DeepClone() }, 100, from, older);
    var recent = Window();
    Check(recent["data"].AsArray().Count(AgentHistoryWindow.Visible) == 100, "100 visible messages exclude tool rows");
    Check(recent["oldest_id"].ToString() == "210" && recent["has_more"].GetValue<bool>(), "stable native cursor points to first included message");
    var expanded = Window(older: "210");
    Check(expanded["data"].AsArray().Count(AgentHistoryWindow.Visible) == 120 && !expanded["has_more"].GetValue<bool>(), "older page expands a canonical window to the start");
    Check(Window(from: "10")["data"].AsArray().Count == raw.Count, "refresh retains the expanded canonical range");
    Check(Window(from: "removed")["oldest_id"].ToString() == "210", "removed rewind anchor falls back to current history");
    Check(expanded["data"].AsArray().Select(row => row["id"].ToString()).SequenceEqual(raw.Select(row => row["id"].ToString())), "native order remains unchanged");
    foreach (var agent in new[] { "codex", "hermes" }) {
        var root = Path.Combine(fixture, agent);
        var store = new HermesAttachments(agent, root);
        var session = "test-session";
        var folder = store.Folder(session);
        Check(!Directory.Exists(root), agent + " path calculation is read-only");
        Check(store.List(session).Length == 0 && !Directory.Exists(root), agent + " list absent session returns empty without creating it");
        var history = store.AddMessageAttachments(session, "{\"data\":[{\"id\":1,\"content\":\"test\"}]}");
        Check(history["data"].AsArray().Count == 1 && !Directory.Exists(root), agent + " history creates no directories");
        try { store.Resolve(session, "missing"); throw new Exception("missing attachment accepted"); }
        catch (FileNotFoundException) { Check(!Directory.Exists(root), agent + " missing file lookup creates no directories"); }
        store.Bind(session, "1", []);
        Check(!Directory.Exists(root), agent + " empty binding creates no metadata directories");
        var key = "request-key-test-0001";
        var codex = store.PrepareCodexRun(Body(session), key);
        var hermes = store.PrepareRun(Body(session), key);
        store.PrepareHermesSteer(Body(session), session, key);
        Check(codex.GetProperty("outbox").GetString() == Path.Combine(folder, "outbox", key), agent + " stable output path retained");
        Check(!Directory.Exists(root), agent + " text-only run and steer create no directories");
        Check(hermes.GetProperty("instructions").GetString().Contains("实际写入文件时"), agent + " writer instructed to create output lazily");

        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("uploaded file"));
        var upload = new FormFile(input, 0, input.Length, "file", "hello.txt");
        var meta = JsonSerializer.SerializeToNode(await store.Upload(session, upload, default));
        var id = meta["id"].GetValue<string>();
        Check(Directory.Exists(folder) && !Directory.Exists(Path.Combine(folder, "outbox")), agent + " real upload creates session only");
        Check(File.ReadAllText(store.Resolve(session, id)) == "uploaded file", agent + " upload content resolves unchanged");
        var beforeUrl = meta["url"].GetValue<string>();
        store.Bind(session, "1", [id]);
        Check(File.Exists(Path.Combine(folder, ".chuckie-message-attachments.json")), agent + " real attachment binding persists");
        Check(store.List(session).Length == 1, agent + " internal binding file not listed as attachment");
        var forkMap = new JsonObject { ["1"] = "501" };
        store.Inherit(session, "fork", forkMap);
        var forkAttachment = store.AddMessageAttachments("fork", "{\"data\":[{\"id\":501,\"role\":\"user\",\"content\":\"file\"}]}")["data"][0]["attachments"][0];
        var inheritedId = forkAttachment["id"].GetValue<string>();
        Check(forkAttachment["url"].GetValue<string>() == beforeUrl, agent + " fork preserves source preview link");
        Check(store.Resolve("fork", inheritedId) == store.Resolve(session, id), agent + " fork reuses original file without copying it");
        Check(store.List("fork").Length == 1, agent + " fork lists inherited attachments");
        store.Bind("fork", "502", [inheritedId]);
        Check(store.AddMessageAttachments("fork", "{\"data\":[{\"id\":502}]}")["data"][0]["attachments"][0]["url"].GetValue<string>() == beforeUrl,
            agent + " edited fork can resend the inherited attachment");
        store.Inherit("fork", "fork-again", new JsonObject { ["501"] = "601" });
        Check(store.List("fork-again").Length == 1 && store.Resolve("fork-again", inheritedId) == store.Resolve(session, id), agent + " nested fork retains original file reference");
        store.Inherit(session, "empty-fork", new JsonObject { ["999"] = "999" });
        Check(!Directory.Exists(store.Folder("empty-fork")), agent + " attachment-free fork creates no file directory");
        var attached = store.AddMessageAttachments(session, "{\"data\":[{\"id\":1}]}");
        Check(attached["data"][0]["attachments"][0]["url"].GetValue<string>() == beforeUrl, agent + " attachment id and URL stable after history binding");
        if (agent == "codex") {
            var uploadedPath = store.Resolve(session, id);
            string NativeHistory(string sid, string role, string text) => store.AddMessageAttachments(sid,
                new JsonObject { ["data"] = new JsonArray(new JsonObject { ["id"] = role == "user" ? 2 : 3, ["role"] = role, ["content"] = text,
                    ["attachment_ids"] = new JsonArray(id), ["client_request_id"] = key }) }.ToJsonString()).ToJsonString();
            var nativeText = "请查看附件";
            var recovered = JsonNode.Parse(NativeHistory(session, "user", nativeText));
            Check(recovered["data"][0]["attachments"][0]["url"].GetValue<string>() == beforeUrl,
                "native queued history uses structured attachments without a phone message binding");
            var rebound = store.AddMessageAttachments(session,"{\"data\":[{\"id\":2,\"role\":\"user\",\"content\":\"请查看附件\"}]}");
            Check(rebound["data"][0]["attachments"][0]["id"].ToString() == id, "native request attachment mapping persists after journal metadata is gone");
            Check(JsonNode.Parse(NativeHistory(session, "user", nativeText.Replace("\n", "\r\n")))["data"][0]["attachments"][0]["id"].GetValue<string>() == id,
                "structured attachment IDs do not depend on text formatting");
            Check(JsonNode.Parse(NativeHistory("other-session", "user", nativeText))["data"][0]["attachments"].AsArray().Count == 0,
                "structured IDs cannot access files from another session");
            Check(JsonNode.Parse(NativeHistory(session, "assistant", nativeText))["data"][0]["attachments"] == null,
                "assistant quotes are not treated as uploaded user attachments");
            Check(JsonNode.Parse(NativeHistory(session, "user", "quoted path: \"" + uploadedPath + "\""))["data"][0]["attachments"].AsArray().Count == 1,
                "attachment association uses IDs, not matching user text");
            store.Bind(session, "2", []);
            Check(JsonNode.Parse(NativeHistory(session, "user", nativeText))["data"][0]["attachments"].AsArray().Count == 0,
                "an explicit empty binding remains authoritative over native inference");
        }
        store.PrepareRun(Body(session, [id]), key);
        if (agent == "hermes") {
            var uploadedPath = store.Resolve(session, id);
            var uploadInput = Body(session, [id]);
            var prepared = JsonNode.Parse(store.PrepareRun(uploadInput, key).GetRawText());
            var text = prepared["input"] is JsonValue ? prepared["input"].ToString() : prepared["input"][0]["content"][0]["text"].ToString();
            JsonNode Recover(string sid, string content) => store.AddMessageAttachments(sid, new JsonObject {
                ["data"] = new JsonArray(new JsonObject { ["id"] = 99, ["role"] = "user", ["content"] = content }) }.ToJsonString())["data"][0];
            Check(text.StartsWith("测试") && text.Split('\n').Select(HermesNativeAttachments.ReferencePath).Contains(uploadedPath), "Hermes persists ordinary file references in its conversation");
            store.Bind(session,"99",[id]);
            Check(Recover(session, text)["attachments"][0]["id"].ToString() == id, "Hermes resolves attachments through confirmed message binding");
            var steer = store.PrepareHermesSteer(uploadInput, session, key).GetProperty("input").GetString();
            Check(steer.Split('\n').Select(HermesNativeAttachments.ReferencePath).Contains(uploadedPath) && steer.Contains("vision_analyze") && !steer.Contains("[ChuckieHelper"), "text-only Hermes steering retains native file references and reading guidance");
            Check(Recover("other-hermes", text)["attachments"] == null, "Hermes cannot recover another session's uploaded files");
        }
        store.PrepareCodexRun(Body(session, [id]), key);
        store.PrepareHermesSteer(Body(session, [id]), session, key);
        var bridged = store.PrepareCodexRun(Body(session,[id]),key);
        Check(bridged.GetProperty("attachment_ids")[0].GetString() == id, "Codex bridge retains structured IDs for durable run history");
        using (var imageStream = new MemoryStream(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII="))) {
            var imageUpload = new FormFile(imageStream,0,imageStream.Length,"file","pixel.png");
            var image = JsonSerializer.SerializeToNode(await store.Upload(session,imageUpload,default));
            var native = JsonNode.Parse(store.PrepareRun(Body(session,[image["id"].ToString()]),key).GetRawText());
            Check(native["input"][0]["content"][0]["text"].ToString() == "测试", "Hermes inline image input keeps one native image without a duplicate path hint");
            Check(native["input"][0]["content"][1]["type"].ToString() == "image_url", "Hermes uses native multimodal image input");
            Check(native["attachment_ids"] == null, "Hermes API does not receive bridge attachment IDs");
            var imageId=image["id"].ToString();
            store.Bind(session,"100",[imageId]);
            var reloaded=new HermesAttachments(agent,root).AddMessageAttachments(session,
                "{\"data\":[{\"id\":100,\"role\":\"user\",\"content\":\"插话图片\"}]}");
            Check(reloaded["data"][0]["attachments"][0]["id"].ToString()==imageId,
                agent+" interjection image card survives server metadata reload without any text marker");
        }
        Check(!Directory.Exists(Path.Combine(folder, "outbox")), agent + " using uploads still creates no speculative output folders");

        var output = Path.Combine(folder, "outbox", key, "generated.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(output)); File.WriteAllText(output, "generated content");
        var outputMeta = JsonSerializer.SerializeToNode(store.Metadata(session, output));
        Check(outputMeta["outgoing"].GetValue<bool>() && outputMeta["messageKey"].GetValue<string>() == key, agent + " lazily generated output metadata retained");
        Check(store.List(session).Length == 3 && store.Resolve(session, outputMeta["id"].GetValue<string>()) == output, agent + " generated files discoverable and downloadable");
        using var failing = new FailingStream();
        try { await store.Upload("failed-upload", new FormFile(failing, 0, 10, "file", "fail.txt"), default); throw new Exception("failed upload accepted"); }
        catch (IOException) { Check(!Directory.Exists(store.Folder("failed-upload")), agent + " aborted upload leaves no file or empty session folder"); }
        try { store.PrepareCodexRun(Body("invalid-attachment", ["missing"]), key); throw new Exception("invalid attachment accepted"); }
        catch (FileNotFoundException) { Check(!Directory.Exists(store.Folder("invalid-attachment")), agent + " rejected run leaves no folders"); }
        var source = Path.Combine(fixture, "project-" + agent, "音效 one.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(source)); File.WriteAllText(source, "audio snapshot");
        JsonNode Media(string role, string text) => store.AddMessageAttachments("media-test", new JsonObject {
            ["data"] = new JsonArray(new JsonObject { ["id"] = 100, ["role"] = role, ["content"] = text }) }.ToJsonString())["data"][0];
        Check(Media("user", "MEDIA:" + source)["attachments"] == null, agent + " user examples never import files");
        Check(Media("assistant", "```text\nMEDIA:" + source + "\n```")["attachments"] == null, agent + " fenced examples never import files");
        Check(!Directory.Exists(store.Folder("media-test")), agent + " examples create no folders");
        Check(Media("assistant", "已生成\nMEDIA:" + source)["attachments"] == null, agent + " project paths remain references outside managed delivery storage");
        Check(Media("assistant", "[项目文件](<" + source + ">)")["attachments"] == null, agent + " Markdown project paths never become managed attachments");
        Check(!Directory.Exists(store.Folder("media-test")), agent + " unrelated paths create no attachment snapshots");
        var managed = Path.Combine(store.Folder("media-test"), "outbox", "request", "音效 one.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(managed)); File.WriteAllText(managed, "generated audio");
        var imported = Media("assistant", "[音效](<" + managed + ">)")["attachments"][0];
        Check(imported["name"].ToString() == "音效 one.mp3" && imported["mediaPath"].ToString() == managed.Replace('\\', '/'), agent + " managed Markdown delivery keeps its exact path");
        Check(imported["deliveryRoot"].ToString() == store.Folder("media-test").Replace('\\', '/'), agent + " metadata identifies the verified session root");
        Check(store.Resolve("media-test", imported["id"].ToString()) == managed, agent + " managed output is served directly");
        Check(Media("assistant", "MEDIA:" + managed)["attachments"][0]["id"].ToString() == imported["id"].ToString(), agent + " legacy markers share the managed file identity");
        Check(store.List("media-test").Length == 1, agent + " repeated refresh creates no duplicate snapshots");
        File.WriteAllText(managed, "updated generated audio");
        Check(Media("assistant", "MEDIA:" + managed)["attachments"][0]["id"].ToString() == imported["id"].ToString(), agent + " managed identity stays stable when generated content changes");
        Check(File.ReadAllText(store.Resolve("media-test", imported["id"].ToString())) == "updated generated audio", agent + " reads current managed bytes");
        var other = Path.Combine(store.Folder("other-media-session"), "result.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(other)); File.WriteAllText(other, "another session");
        Check(Media("assistant", "[文件](<" + other + ">)")["attachments"] == null, agent + " a different session's files cannot become deliveries");

        var bulkSession = "bulk-output";
        var bulkFolder = Path.Combine(store.Folder(bulkSession), "outbox", "run");
        Directory.CreateDirectory(bulkFolder);
        var bulkPaths = Enumerable.Range(1, 31).Select(i => Path.Combine(bulkFolder, $"result-{i}.txt")).ToArray();
        foreach (var file in bulkPaths) File.WriteAllText(file, "generated result");
        var bulkIds = bulkPaths.Select(file => JsonSerializer.SerializeToNode(store.Metadata(bulkSession, file))["id"].ToString()).ToArray();
        var delivered = new[] { 1, 10, 30 };
        var finalText = string.Join("\n", delivered.Select(i => $"[Result](<{bulkPaths[i]}>)"));
        store.BindGenerated(bulkSession, "70", bulkIds, finalText);
        var bulkHistory = store.AddMessageAttachments(bulkSession, new JsonObject { ["data"] = new JsonArray(
            new JsonObject { ["id"] = 70, ["role"] = "assistant", ["content"] = finalText }) }.ToJsonString());
        Check(bulkHistory["data"][0]["attachments"].AsArray().Select(x => x["id"].ToString()).SequenceEqual(delivered.Select(i => bulkIds[i])),
            agent + " legacy 31-file outbox receipt binds only three explicit deliveries");
        var savedBulk = JsonNode.Parse(File.ReadAllText(Path.Combine(store.Folder(bulkSession), ".chuckie-message-attachments.json")));
        Check(savedBulk["70"].AsArray().Count == 3, agent + " intermediate files are excluded from persisted bindings and forks");
        var nine = bulkIds.Take(9).ToArray();
        var nineText = string.Join("\n", bulkPaths.Take(9).Select(file => $"MEDIA:{file}"));
        store.BindGenerated(bulkSession, "71", nine, nineText);
        Check(store.AddMessageAttachments(bulkSession, "{\"data\":[{\"id\":71,\"role\":\"assistant\",\"content\":\"generated\"}]}")["data"][0]["attachments"].AsArray().Count == 9,
            agent + " generated reply bindings have an independent bounded capacity");
        foreach (var inputKind in new[] { "bind", "codex", "hermes" }) {
            try {
                if (inputKind == "bind") store.Bind(bulkSession, "72", nine);
                else if (inputKind == "codex") store.PrepareCodexRun(Body(bulkSession, nine), "request");
                else store.PrepareRun(Body(bulkSession, nine), "request");
                throw new Exception("input upload limit was expanded");
            } catch (ArgumentException) { Check(true, agent + " user input remains limited to eight: " + inputKind); }
        }
        try {
            store.BindGenerated(bulkSession, "73", Enumerable.Repeat(bulkIds[0], HermesAttachments.MaxGeneratedAttachments + 1).ToArray(), finalText);
            throw new Exception("unbounded generated receipt accepted");
        } catch (ArgumentException) { Check(true, agent + " generated binding rejects oversized receipts before file lookups"); }
        try {
            store.BindGenerated("other-bulk", "74", bulkIds, finalText);
            throw new Exception("cross-session receipt accepted");
        } catch (FileNotFoundException) { Check(!Directory.Exists(store.Folder("other-bulk")), agent + " generated binding retains session isolation without side effects"); }

    }
} finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
Console.WriteLine($"Attachment storage checks: {count} passed");

sealed class FailingStream : MemoryStream {
    public FailingStream() : base(new byte[10]) { }
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => throw new IOException("Upload interrupted");
    public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Upload interrupted");
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("Upload interrupted");
}
