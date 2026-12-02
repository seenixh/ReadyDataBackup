using System.IO.Enumeration;
using System.Security.Cryptography;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Engine;

/// <summary>Compares SHA-256 hashes of source and destination files to catch bad copies and silent corruption.</summary>
public static class Verifier
{
    public static async Task<VerifyStats> VerifyAsync(string sourceRoot, string destRoot, IReadOnlyList<string> relPaths,
        long maxBytes, Action<int, int, string>? progress, CancellationToken ct)
    {
        var stats = new VerifyStats();
        var index = 0;
        foreach (var rel in relPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            index++;
            var src = new FileInfo(Path.Combine(sourceRoot, rel));
            var dst = new FileInfo(Path.Combine(destRoot, rel));
            try
            {
                if (!src.Exists || !dst.Exists) { stats.Skipped++; continue; }
                // Only compare files robocopy considers identical; anything else is changing or failed (and reported elsewhere).
                if (src.Length != dst.Length || Math.Abs((src.LastWriteTimeUtc - dst.LastWriteTimeUtc).TotalSeconds) > 2)
                {
                    stats.Skipped++;
                    continue;
                }
                if (stats.FilesChecked > 0 && stats.BytesChecked + src.Length > maxBytes) { stats.Skipped++; continue; }

                progress?.Invoke(index, relPaths.Count, rel);
                var before = src.LastWriteTimeUtc;
                var hashes = await Task.WhenAll(HashAsync(src.FullName, ct), HashAsync(dst.FullName, ct));
                stats.FilesChecked++;
                stats.BytesChecked += src.Length;
                if (!hashes[0].AsSpan().SequenceEqual(hashes[1]))
                {
                    src.Refresh();
                    if (src.LastWriteTimeUtc != before || src.Length != dst.Length) { stats.Skipped++; continue; }
                    stats.Mismatches++;
                    if (stats.MismatchPaths.Count < 100) stats.MismatchPaths.Add(rel);
                    EngineLog.Warn($"Verification mismatch: {rel}");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                stats.Skipped++;
                EngineLog.Warn($"Could not verify {rel}: {ex.Message}");
            }
        }
        return stats;
    }

    public static async Task<byte[]> HashAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return await SHA256.HashDataAsync(fs, ct);
    }

    /// <summary>
    /// Picks random existing files by random descent through the source tree (no full enumeration needed,
    /// which matters on drives with millions of files).
    /// </summary>
    public static List<string> PickRandomExisting(BackupJob job, string sourceRoot, int count, Random rng, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (count <= 0) return [];
        var listed = RobocopyCommand.CleanFileList(job.IncludeFiles);
        if (listed.Count > 0)
            return listed.Where(f => File.Exists(Path.Combine(sourceRoot, f))).OrderBy(_ => rng.Next()).Take(count).ToList();
        var cache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var excludeDirs = job.ExcludeDirs.Append(RobocopyCommand.AppFolderName).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var excludeFiles = job.ExcludeFiles.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var markers = new[] { job.SourceMarker, job.DestinationMarker }.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!.Trim()).ToList();

        for (var attempt = 0; attempt < count * 10 && result.Count < count; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var dir = sourceRoot;
            for (var depth = 0; depth < 48; depth++)
            {
                if (!cache.TryGetValue(dir, out var entries))
                {
                    try { entries = Directory.GetFileSystemEntries(dir); }
                    catch { entries = []; }
                    cache[dir] = entries;
                }
                if (entries.Length == 0) break;
                var pick = entries[rng.Next(entries.Length)];
                FileAttributes attr;
                try { attr = File.GetAttributes(pick); } catch { break; }
                if (attr.HasFlag(FileAttributes.ReparsePoint)) break;
                var name = Path.GetFileName(pick);
                if (attr.HasFlag(FileAttributes.Directory))
                {
                    if (excludeDirs.Any(x => Matches(name, pick, x))) break;
                    dir = pick;
                    continue;
                }
                if (excludeFiles.Any(x => Matches(name, pick, x))) break;
                var rel = PathUtil.Relative(sourceRoot, pick);
                if (rel == null || markers.Any(m => string.Equals(m, rel, StringComparison.OrdinalIgnoreCase))) break;
                result.Add(rel);
                break;
            }
        }
        return result.ToList();
    }

    private static bool Matches(string name, string fullPath, string pattern)
    {
        if (pattern.Contains('\\')) return string.Equals(fullPath.TrimEnd('\\'), pattern.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        return FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);
    }
}
