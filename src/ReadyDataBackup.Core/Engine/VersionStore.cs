using System.Globalization;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Engine;

public sealed class SnapshotInfo
{
    public string Name { get; init; } = "";
    public string Folder { get; init; } = "";
    public DateTime CreatedLocal { get; init; }
    public long TotalBytes { get; set; }
    public int ItemCount { get; set; }
    public string? RunId { get; init; }
    public bool HasManifest { get; init; }
}

public sealed class PruneResult
{
    public int Removed { get; set; }
    public long BytesRemoved { get; set; }
    public List<string> Errors { get; } = new();
}

public enum RestoreConflict { KeepBoth, Overwrite, Skip }

public sealed class RestoreResult
{
    public int Restored { get; set; }
    public int Skipped { get; set; }
    public List<string> Errors { get; } = new();
}

/// <summary>
/// Previous versions of files live inside the destination at &lt;dest&gt;\.readydatabackup\versions\&lt;yyyy-MM-dd_HHmmss&gt;\...
/// Being on the same volume, versioning is a rename: instant and needs no extra space at that moment.
/// </summary>
public sealed class VersionStore
{
    private const string NameFormat = "yyyy-MM-dd_HHmmss";

    public VersionStore(string destinationRoot)
    {
        DestRoot = destinationRoot;
    }

    public string DestRoot { get; }
    public string AppFolder => Path.Combine(DestRoot, RobocopyCommand.AppFolderName);
    public string VersionsRoot => Path.Combine(AppFolder, "versions");

    public string SnapshotFolder(string name) => Path.Combine(VersionsRoot, name);
    private string ManifestFile(string name) => Path.Combine(VersionsRoot, name + ".json");

    public string NewSnapshotName(DateTime local)
    {
        var name = local.ToString(NameFormat, CultureInfo.InvariantCulture);
        var candidate = name;
        for (var i = 2; Directory.Exists(SnapshotFolder(candidate)) || File.Exists(ManifestFile(candidate)); i++)
            candidate = $"{name}_{i}";
        return candidate;
    }

    /// <summary>
    /// Moves every destination item that the coming copy would overwrite or delete into a new snapshot.
    /// Returns null when there was nothing to preserve.
    /// </summary>
    public SnapshotManifest? Capture(string snapshot, string jobId, string runId,
        IReadOnlyList<(string Rel, long Size)> changed,
        IReadOnlyList<(string Rel, long Size)> extraFiles,
        IReadOnlyList<string> extraDirs,
        List<string> failures, Action<long, long, string>? progress, CancellationToken ct)
    {
        if (changed.Count == 0 && extraFiles.Count == 0 && extraDirs.Count == 0) return null;

        var snapDir = SnapshotFolder(snapshot);
        Directory.CreateDirectory(snapDir);
        EnsureAppFolderHidden();

        var manifest = new SnapshotManifest { Snapshot = snapshot, JobId = jobId, RunId = runId, CreatedUtc = DateTime.UtcNow };
        var movedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = changed.Count + extraFiles.Count + extraDirs.Count, done = 0;

        // 1) Whole directories that disappeared from the source: move top-most ones in one rename each.
        foreach (var dir in extraDirs.OrderBy(d => d.Length))
        {
            ct.ThrowIfCancellationRequested();
            done++;
            if (IsUnderMoved(dir, movedDirs)) continue;
            var from = Path.Combine(DestRoot, dir);
            var to = Path.Combine(snapDir, dir);
            try
            {
                if (!Directory.Exists(from)) continue;
                var info = new DirectoryInfo(from);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Directory.Move(from, to);
                movedDirs.Add(dir);
                manifest.Items.Add(new SnapshotItem { Path = dir, Kind = SnapshotItemKind.Deleted, IsDir = true, LastWriteUtc = info.LastWriteTimeUtc });
            }
            catch (Exception ex)
            {
                // Fall back to moving its files one by one (they are in extraFiles too).
                failures.Add($"Could not version folder {dir}: {ex.Message}");
            }
            progress?.Invoke(done, total, dir);
        }

        // 2) Files that disappeared from the source.
        foreach (var (rel, size) in extraFiles)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            if (IsUnderMoved(rel, movedDirs))
            {
                manifest.Items.Add(new SnapshotItem { Path = rel, Kind = SnapshotItemKind.Deleted, Size = Math.Max(0, size) });
                manifest.TotalBytes += Math.Max(0, size);
                continue;
            }
            MoveFile(rel, SnapshotItemKind.Deleted);
            if (done % 200 == 0) progress?.Invoke(done, total, rel);
        }

        // 3) Files that are about to be overwritten by a different version from the source.
        foreach (var (rel, _) in changed)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            MoveFile(rel, SnapshotItemKind.Changed);
            if (done % 200 == 0) progress?.Invoke(done, total, rel);
        }

        manifest.ItemCount = manifest.Items.Count(i => !i.IsDir);
        if (manifest.Items.Count == 0)
        {
            TryDeleteDirectory(snapDir);
            return null;
        }
        Json.WriteAtomic(ManifestFile(snapshot), manifest, indented: false);
        return manifest;

        void MoveFile(string rel, SnapshotItemKind kind)
        {
            var from = Path.Combine(DestRoot, rel);
            var to = Path.Combine(snapDir, rel);
            try
            {
                var fi = new FileInfo(from);
                if (!fi.Exists) return;
                var item = new SnapshotItem { Path = rel, Kind = kind, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc };
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
                manifest.Items.Add(item);
                manifest.TotalBytes += item.Size;
            }
            catch (Exception ex)
            {
                failures.Add($"Could not version {rel}: {ex.Message}");
            }
        }
    }

    private static bool IsUnderMoved(string rel, HashSet<string> movedDirs)
    {
        if (movedDirs.Count == 0) return false;
        for (var p = Path.GetDirectoryName(rel); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            if (movedDirs.Contains(p)) return true;
        return movedDirs.Contains(rel);
    }

    private void EnsureAppFolderHidden()
    {
        try
        {
            var di = new DirectoryInfo(AppFolder);
            if (di.Exists && !di.Attributes.HasFlag(FileAttributes.Hidden))
                di.Attributes |= FileAttributes.Hidden;
        }
        catch { /* cosmetic */ }
    }

    // ---- Listing ----------------------------------------------------------------------------

    public List<SnapshotInfo> ListSnapshots()
    {
        var list = new List<SnapshotInfo>();
        if (!Directory.Exists(VersionsRoot)) return list;
        foreach (var dir in Directory.EnumerateDirectories(VersionsRoot))
        {
            var name = Path.GetFileName(dir);
            if (!TryParseName(name, out var created)) continue;
            var manifest = Json.TryRead<SnapshotManifest>(ManifestFile(name));
            list.Add(new SnapshotInfo
            {
                Name = name,
                Folder = dir,
                CreatedLocal = created,
                TotalBytes = manifest?.TotalBytes ?? -1,
                ItemCount = manifest?.ItemCount ?? -1,
                RunId = manifest?.RunId,
                HasManifest = manifest != null,
            });
        }
        return list.OrderBy(s => s.CreatedLocal).ToList();
    }

    public SnapshotManifest LoadManifest(string snapshot)
    {
        var m = Json.TryRead<SnapshotManifest>(ManifestFile(snapshot));
        if (m != null) return m;

        // No manifest (e.g. created by hand or damaged): rebuild one from the folder contents.
        m = new SnapshotManifest { Snapshot = snapshot };
        var root = SnapshotFolder(snapshot);
        if (Directory.Exists(root))
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                var fi = new FileInfo(f);
                m.Items.Add(new SnapshotItem { Path = PathUtil.Relative(root, f) ?? f, Kind = SnapshotItemKind.Changed, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc });
                m.TotalBytes += fi.Length;
            }
        }
        m.ItemCount = m.Items.Count;
        return m;
    }

    public static bool TryParseName(string name, out DateTime created)
    {
        var core = name.Length >= NameFormat.Length ? name[..NameFormat.Length] : name;
        return DateTime.TryParseExact(core, NameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out created);
    }

    public long MeasureSnapshot(SnapshotInfo s)
    {
        if (s.TotalBytes >= 0) return s.TotalBytes;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(s.Folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                try { total += new FileInfo(f).Length; } catch { }
        }
        catch { }
        s.TotalBytes = total;
        return total;
    }

    // ---- Retention --------------------------------------------------------------------------

    /// <summary>
    /// Applies retention. Snapshots younger than MinimumKeepDays are never removed, which keeps good copies around
    /// even if something (ransomware, a failing source) pushes lots of churn through the backup.
    /// </summary>
    public PruneResult Prune(VersioningOptions options, long extraBytesNeeded = 0, DateTime? nowLocal = null)
    {
        var result = new PruneResult();
        var now = nowLocal ?? DateTime.Now;
        var snapshots = ListSnapshots(); // oldest first
        var protectedAfter = now.AddDays(-Math.Max(0, options.MinimumKeepDays));
        var expireBefore = now.AddDays(-Math.Max(options.KeepDays, options.MinimumKeepDays));

        foreach (var s in snapshots.Where(s => s.CreatedLocal < expireBefore).ToList())
        {
            Remove(s);
            snapshots.Remove(s);
        }

        if (options.MaxSizeGB > 0)
        {
            var limit = (long)options.MaxSizeGB * 1024 * 1024 * 1024;
            var total = snapshots.Sum(MeasureSnapshot);
            while (total > limit && snapshots.Count > 0 && snapshots[0].CreatedLocal < protectedAfter)
            {
                total -= MeasureSnapshot(snapshots[0]);
                Remove(snapshots[0]);
                snapshots.RemoveAt(0);
            }
        }

        if (options.MinFreeSpacePercent > 0 || extraBytesNeeded > 0)
        {
            while (snapshots.Count > 0 && snapshots[0].CreatedLocal < protectedAfter)
            {
                var space = PathUtil.GetDiskSpace(DestRoot);
                if (space == null) break;
                var (free, totalBytes) = space.Value;
                var minFree = (long)(totalBytes * (options.MinFreeSpacePercent / 100.0));
                if (free - extraBytesNeeded >= minFree) break;
                Remove(snapshots[0]);
                snapshots.RemoveAt(0);
            }
        }
        return result;

        void Remove(SnapshotInfo s)
        {
            var size = MeasureSnapshot(s);
            if (TryDeleteDirectory(s.Folder, result.Errors))
            {
                try { File.Delete(ManifestFile(s.Name)); } catch { }
                result.Removed++;
                result.BytesRemoved += Math.Max(0, size);
                EngineLog.Info($"Pruned snapshot {s.Name} ({Format.Bytes(size)}) from {DestRoot}");
            }
        }
    }

    public static bool TryDeleteDirectory(string dir, List<string>? errors = null)
    {
        if (!Directory.Exists(dir)) return true;
        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception) when (Directory.Exists(dir))
        {
            // Usually read-only files: clear attributes and retry.
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories))
                    try { File.SetAttributes(entry, FileAttributes.Normal); } catch { }
                Directory.Delete(dir, recursive: true);
                return true;
            }
            catch (Exception ex2)
            {
                errors?.Add($"Could not remove {dir}: {ex2.Message}");
                return false;
            }
        }
    }

    // ---- Restore ----------------------------------------------------------------------------

    public RestoreResult Restore(string snapshot, IEnumerable<string> relPaths, string targetRoot, RestoreConflict conflict,
        CancellationToken ct = default)
    {
        var result = new RestoreResult();
        var snapDir = SnapshotFolder(snapshot);
        var stamp = VersionStore.TryParseName(snapshot, out var created) ? created.ToString("yyyy-MM-dd HHmm") : snapshot;

        foreach (var rel in relPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var from = Path.Combine(snapDir, rel);
            var to = Path.Combine(targetRoot, rel);
            try
            {
                if (Directory.Exists(from))
                {
                    foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                        RestoreFile(f, Path.Combine(to, PathUtil.Relative(from, f)!));
                }
                else if (File.Exists(from))
                {
                    RestoreFile(from, to);
                }
                else
                {
                    result.Errors.Add($"{rel}: not found in snapshot {snapshot}");
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{rel}: {ex.Message}");
            }
        }
        return result;

        void RestoreFile(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (File.Exists(to))
            {
                switch (conflict)
                {
                    case RestoreConflict.Skip:
                        result.Skipped++;
                        return;
                    case RestoreConflict.KeepBoth:
                        to = Path.Combine(Path.GetDirectoryName(to)!,
                            $"{Path.GetFileNameWithoutExtension(to)} (restored {stamp}){Path.GetExtension(to)}");
                        break;
                }
            }
            File.Copy(from, to, overwrite: true);
            result.Restored++;
        }
    }
}
