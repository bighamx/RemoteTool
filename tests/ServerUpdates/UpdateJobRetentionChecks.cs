using System.Text.Json;
using RemoteTool.Updates;

internal static class UpdateJobRetentionChecks
{
    public static string Seed(string root, int ageDays, string phase = "completed", string? id = null)
    {
        id ??= Guid.NewGuid().ToString("N");
        var folder = Path.Combine(root, "jobs", id);
        Directory.CreateDirectory(Path.Combine(folder, "runtime-backup"));
        File.WriteAllText(Path.Combine(folder, "runtime-backup", "WebApplication.dll"), "rollback fixture");
        File.WriteAllText(Path.Combine(folder, "runtime-backup", "appsettings.json"), "private configuration fixture");
        File.WriteAllText(Path.Combine(folder, "build.log"), "keep diagnostic receipt");
        UpdateContract.Write(Path.Combine(folder, "status.json"), new UpdateJob(id, phase, "fixture", 0, "test"));
        File.SetLastWriteTimeUtc(Path.Combine(folder, "status.json"), DateTime.UtcNow.AddDays(-ageDays));
        return id;
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "remotetool-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var latest = Seed(root, 1); var previous = Seed(root, 2); var old = Seed(root, 3);
            var failed = Seed(root, 4, "failed"); var waiting = Seed(root, 5, "waiting");
            var recovery = Seed(root, 6, "recovery_required"); var unknown = Seed(root, 7, "future_phase");
            var unreadable = Seed(root, 8);
            File.WriteAllText(Path.Combine(root, "jobs", unreadable, "status.json"), "not json");
            var current = Seed(root, 9, "failed");
            UpdateContract.Write(Path.Combine(root, "job.json"), new UpdateJob(current, "failed", "fixture", 0, "test"));
            var preview = UpdateJobRetention.Preview(root);
            Assert(preview.Delete.Length == 2 && Directory.Exists(Path.Combine(root, "jobs", old, "runtime-backup")), "Preview must not mutate backups");
            var result = UpdateJobRetention.Cleanup(root);
            Assert(result.BackupsDeleted == 2 && result.BytesDeleted > 0 && result.Errors.Length == 0, "Old terminal backups must be removed");
            foreach (var id in new[] { latest, previous, waiting, recovery, unknown, unreadable, current })
                Assert(File.Exists(Path.Combine(root, "jobs", id, "runtime-backup", "appsettings.json")), "Protected backup was touched: " + id);
            foreach (var id in new[] { old, failed })
                Assert(File.Exists(Path.Combine(root, "jobs", id, "status.json")) && File.Exists(Path.Combine(root, "jobs", id, "build.log")), "Receipts and logs must remain");
            Assert(UpdateJobRetention.Cleanup(root).BackupsDeleted == 0, "Repeated cleanup must be idempotent");
            using (var held = new FileStream(Path.Combine(root, "retention.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                Assert(UpdateJobRetention.Cleanup(root).Skipped == "cleanup_busy_or_denied", "Concurrent cleanup must not run");
            var older = Seed(root, 10);
            File.WriteAllText(Path.Combine(root, "transaction.json"), "{\"backup\":\"recovery pending\"}");
            Assert(UpdateJobRetention.Cleanup(root).Skipped == "recovery_transaction" && Directory.Exists(Path.Combine(root, "jobs", older, "runtime-backup")), "Outstanding transaction must fence all cleanup");
            File.Delete(Path.Combine(root, "transaction.json"));
            File.WriteAllText(Path.Combine(root, "job.json"), "null");
            Assert(UpdateJobRetention.Cleanup(root).Skipped == "invalid_current_job", "Invalid current receipt must fail closed");
            File.Delete(Path.Combine(root, "job.json"));
            File.WriteAllText(Path.Combine(root, "jobs", older, "status.json"), JsonSerializer.Serialize(new UpdateJob("wrong-id", "completed", "", 0, "test"), UpdateContract.Json));
            Assert(!UpdateJobRetention.Preview(root).Delete.Contains(Path.Combine(root, "jobs", older, "runtime-backup")), "Mismatched directory/receipt identity must be protected");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("Backup retention: latest two, live/current/unknown/recovery protection, malformed metadata, receipts, transaction fence, lock and idempotency passed");
        CheckLinkedBackup();
    }

    private static void CheckLinkedBackup()
    {
        var root = Path.Combine(Path.GetTempPath(), "remotetool-retention-links-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Path.GetTempPath(), "remotetool-retention-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root); Directory.CreateDirectory(outside);
        string? link = null;
        try
        {
            Seed(root, 1); Seed(root, 2); var old = Seed(root, 3);
            File.WriteAllText(Path.Combine(outside, "preserve.txt"), "outside fixture");
            link = Path.Combine(root, "jobs", old, "runtime-backup", "external");
            if (OperatingSystem.IsWindows())
            {
                var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.Arguments = $"/c mklink /J \"{link}\" \"{outside}\"";
                using var child = System.Diagnostics.Process.Start(start)!;
                child.WaitForExit();
                if (child.ExitCode != 0) throw new Exception("Could not create isolated junction fixture");
            }
            else Directory.CreateSymbolicLink(link, outside);
            var result = UpdateJobRetention.Cleanup(root);
            Assert(result.BackupsDeleted == 0 && result.Errors.Length == 1, "Linked payload must refuse deletion");
            Assert(File.ReadAllText(Path.Combine(outside, "preserve.txt")) == "outside fixture" &&
                File.Exists(Path.Combine(root, "jobs", old, "runtime-backup", "appsettings.json")), "All files must survive link refusal");
        }
        finally
        {
            if (link != null && Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(root, true); Directory.Delete(outside, true);
        }
        Console.WriteLine("Backup retention: junction/symlink payload is refused before deleting any files");
    }
}
