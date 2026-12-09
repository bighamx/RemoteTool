#nullable enable
using System.Text.Json;

namespace RemoteTool.Updates;

/// <summary>Bound old rollback payloads without removing job receipts or recovery state.</summary>
public static class UpdateJobRetention
{
    public const int BackupsToKeep = 2;
    public sealed record Plan(string[] Delete, string[] Keep, string? Skipped = null);
    public sealed record Result(int BackupsDeleted, long BytesDeleted, string[] Kept, string[] Errors, string? Skipped = null);
    private static bool Terminal(string phase) => phase is "completed" or "rolled_back" or "failed" or "cancelled" or "deferred";
    private static bool PlainDirectory(string path) => Directory.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    public static Plan Preview(string root)
    {
        root = Path.GetFullPath(root);
        var jobs = Path.Combine(root, "jobs");
        if (!PlainDirectory(root) || !PlainDirectory(jobs)) return new([], [], "missing_or_linked_root");
        if (File.Exists(Path.Combine(root, "transaction.json"))) return new([], [], "recovery_transaction");
        string? current = null;
        if (File.Exists(Path.Combine(root, "job.json")))
        {
            try
            {
                current = UpdateContract.Read<UpdateJob>(Path.Combine(root, "job.json"))?.Id;
                if (!Guid.TryParseExact(current, "N", out _)) return new([], [], "invalid_current_job");
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            { return new([], [], "unreadable_current_job"); }
        }
        var known = new List<(string Id, string Backup, string Phase, DateTime At)>();
        foreach (var directory in Directory.EnumerateDirectories(jobs))
        {
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out _) || !PlainDirectory(directory)) continue;
            var backup = Path.Combine(directory, "runtime-backup");
            if (!PlainDirectory(backup)) continue;
            try
            {
                var status = Path.Combine(directory, "status.json");
                var job = UpdateContract.Read<UpdateJob>(status);
                if (job != null && job.Id == id && Terminal(job.Phase)) known.Add((id, backup, job.Phase, File.GetLastWriteTimeUtc(status)));
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }
        var kept = known.Where(row => row.Phase is "completed" or "rolled_back")
            .OrderByDescending(row => row.At).ThenBy(row => row.Id, StringComparer.Ordinal)
            .Take(BackupsToKeep).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        // The current job can outlive its status file or be resumed by the worker.
        if (current != null) kept.Add(current);
        return new(known.Where(row => !kept.Contains(row.Id)).Select(row => row.Backup).ToArray(), kept.ToArray());
    }

    public static Result Cleanup(string root)
    {
        root = Path.GetFullPath(root);
        if (!PlainDirectory(root)) return new(0, 0, [], [], "missing_or_linked_root");
        FileStream held;
        try { held = new FileStream(Path.Combine(root, "retention.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(0, 0, [], [], "cleanup_busy_or_denied"); }
        using (held)
        {
            var plan = Preview(root);
            var deleted = 0;
            long bytes = 0;
            var errors = new List<string>();
            foreach (var backup in plan.Delete)
            {
                try
                {
                    // Refresh protection before each deletion: a new update may have started.
                    if (!Preview(root).Delete.Contains(backup, StringComparer.Ordinal)) continue;
                    bytes += RemoveBackup(root, backup);
                    deleted++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { errors.Add(Path.GetFileName(Path.GetDirectoryName(backup)) + ":" + e.GetType().Name); }
            }
            var result = new Result(deleted, bytes, plan.Keep, errors.ToArray(), plan.Skipped);
            UpdateContract.Write(Path.Combine(root, "cleanup.json"), new { at = DateTimeOffset.UtcNow, result });
            return result;
        }
    }

    private static long RemoveBackup(string root, string backup)
    {
        var parent = Path.GetDirectoryName(backup)!;
        var expected = Path.Combine(root, "jobs", Path.GetFileName(parent), "runtime-backup");
        if (Path.GetFullPath(backup) != expected || !Guid.TryParseExact(Path.GetFileName(parent), "N", out _) ||
            !PlainDirectory(root) || !PlainDirectory(Path.Combine(root, "jobs")) || !PlainDirectory(parent) || !PlainDirectory(backup))
            throw new IOException("Backup path changed");
        // Enumerate and validate the complete tree before deleting any of it; never follow links.
        var files = new List<(string Path, long Bytes)>();
        var directories = new List<string> { backup };
        for (var i = 0; i < directories.Count; i++)
            foreach (var entry in Directory.EnumerateFileSystemEntries(directories[i]))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked backup entry");
                if ((attributes & FileAttributes.Directory) != 0) directories.Add(entry);
                else files.Add((entry, new FileInfo(entry).Length));
            }
        long bytes = 0;
        foreach (var file in files)
        {
            var attributes = File.GetAttributes(file.Path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Backup entry changed");
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file.Path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(file.Path); bytes += file.Bytes;
        }
        for (var i = directories.Count - 1; i >= 0; i--)
        {
            if (!PlainDirectory(directories[i])) throw new IOException("Backup directory changed");
            Directory.Delete(directories[i]);
        }
        return bytes;
    }
}
