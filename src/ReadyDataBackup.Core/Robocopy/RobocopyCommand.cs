using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Robocopy;

public static class RobocopyCommand
{
    public const string AppFolderName = ".readydatabackup";

    public static string ExePath => Path.Combine(Environment.SystemDirectory, "robocopy.exe");

    /// <summary>Builds the robocopy argument list for a job. The same options are used for the list-only scan and the real copy,
    /// so the scan is an exact preview of what the copy will do.</summary>
    public static List<string> Build(BackupJob job, string source, string destination, bool listOnly, string? unicodeLog,
        bool elevated, ICollection<string>? warnings = null)
    {
        var args = new List<string> { source, destination };
        var files = CleanFileList(job.IncludeFiles);
        // Only the listed files, in the top folder. Robocopy applies the same names to /MIR's clean-up, so other files in
        // the backup folder are left alone.
        args.AddRange(files);
        args.Add(job.Mode == BackupMode.Mirror ? "/MIR" : "/E");
        if (files.Count > 0) args.Add("/LEV:1");
        if (listOnly) args.Add("/L");

        var network = job.IsNetworkSource;
        // Backup mode (/B) is a privilege of this computer; it means nothing on another PC's share.
        if (job.Copy.UseBackupMode && !network)
        {
            if (elevated) args.Add("/B");
            else warnings?.Add("Not running elevated: backup mode (/B) was skipped, so files you lack permission to read may fail.");
        }

        // Permissions of another PC's local accounts can't be applied here, so network sources copy data, attributes and times.
        if (network) args.Add("/COPY:DAT");
        else if (job.Copy.CopySecurity)
        {
            if (elevated) args.Add("/COPYALL");
            else
            {
                args.Add("/COPY:DAT");
                warnings?.Add("Not running elevated: NTFS permissions were not copied (/COPY:DAT instead of /COPYALL).");
            }
        }
        else args.Add("/COPY:DAT");

        args.Add("/DCOPY:DAT");
        args.Add($"/R:{Math.Clamp(job.Copy.Retries, 0, 1000)}");
        args.Add($"/W:{Math.Clamp(job.Copy.RetryWaitSeconds, 0, 3600)}");
        var threads = Math.Clamp(job.Copy.Threads, 1, 128);
        if (threads > 1) args.Add($"/MT:{threads}");
        if (job.Copy.SkipJunctions) args.Add("/XJ");

        // Excluded directories. The app folder (versions) is always excluded, which also protects it from /MIR purges.
        args.Add("/XD");
        foreach (var d in job.ExcludeDirs.Where(d => !string.IsNullOrWhiteSpace(d))) args.Add(d.Trim());
        args.Add(AppFolderName);

        var excludeFiles = job.ExcludeFiles.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToList();
        if (!string.IsNullOrWhiteSpace(job.SourceMarker)) excludeFiles.Add(Path.Combine(source, job.SourceMarker.Trim()));
        if (!string.IsNullOrWhiteSpace(job.DestinationMarker)) excludeFiles.Add(Path.Combine(destination, job.DestinationMarker.Trim()));
        if (excludeFiles.Count > 0)
        {
            args.Add("/XF");
            args.AddRange(excludeFiles);
        }

        // Output format the parser relies on: full paths, exact byte sizes, no progress, no unchanged-directory lines.
        args.AddRange(["/FP", "/BYTES", "/NP", "/NDL"]);
        if (unicodeLog != null) args.Add($"/UNILOG:{unicodeLog}");

        foreach (var extra in SplitArguments(job.Copy.ExtraArguments))
        {
            // Never allow extra arguments to change what the parser depends on or where output goes.
            var upper = extra.ToUpperInvariant();
            if (upper.StartsWith("/LOG") || upper.StartsWith("/UNILOG") || upper is "/TEE" or "/NFL" or "/NJS" or "/NC" or "/NS" or "/L")
            {
                warnings?.Add($"Ignored extra robocopy argument {extra} (managed by Ready Data Backup).");
                continue;
            }
            args.Add(extra);
        }
        return args;
    }

    /// <summary>The job's file list as robocopy file arguments: plain names only (no folders, no wildcards).</summary>
    public static List<string> CleanFileList(IEnumerable<string>? names) =>
        (names ?? []).Where(IsPlainFileName).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static bool IsPlainFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim() is var n && n != "." && n != ".." &&
        n.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) < 0;

    /// <summary>A copy-pasteable command line for display purposes.</summary>
    public static string ToDisplayString(IEnumerable<string> args) =>
        "robocopy " + string.Join(" ", args.Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a));

    public static IEnumerable<string> SplitArguments(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var c in text)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    /// <summary>Robocopy exit codes are a bit field: 1 copied, 2 extras, 4 mismatches, 8 failures, 16 fatal.</summary>
    public static string DescribeExitCode(int code)
    {
        if (code < 0) return "not run";
        if (code >= 16) return "fatal error — nothing was copied";
        var parts = new List<string>();
        if ((code & 1) != 0) parts.Add("files copied");
        if ((code & 2) != 0) parts.Add("extra files detected");
        if ((code & 4) != 0) parts.Add("mismatched items");
        if ((code & 8) != 0) parts.Add("some copies failed");
        return parts.Count == 0 ? "no changes" : string.Join(", ", parts);
    }
}
