using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Monitoring;

public sealed class ValidationResult
{
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool IsValid => Errors.Count == 0;
}

public static class JobValidator
{
    public static ValidationResult Validate(BackupJob job, IEnumerable<BackupJob> allJobs)
    {
        var r = new ValidationResult();
        if (string.IsNullOrWhiteSpace(job.Name)) r.Errors.Add("Give the job a name.");
        else if (allJobs.Any(j => j.Id != job.Id && string.Equals(j.Name.Trim(), job.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            r.Errors.Add("Another job already uses this name.");

        var src = PathUtil.NormalizeDir(job.SourcePath);
        var dst = PathUtil.NormalizeDir(job.DestinationPath);
        if (string.IsNullOrWhiteSpace(src)) r.Errors.Add("Choose a source folder or drive.");
        else if (!Path.IsPathFullyQualified(src)) r.Errors.Add("The source must be a full path, e.g. E:\\ or E:\\Photos.");
        if (string.IsNullOrWhiteSpace(dst)) r.Errors.Add("Choose a destination folder or drive.");
        else if (!Path.IsPathFullyQualified(dst)) r.Errors.Add("The destination must be a full path, e.g. G:\\.");
        if (src.Length > 0 && dst.Length > 0 && PathUtil.Overlaps(src, dst))
            r.Errors.Add("Source and destination must not be the same folder or inside each other.");
        if (dst.Length > 0 && Path.IsPathFullyQualified(dst) &&
            allJobs.FirstOrDefault(o => o.Id != job.Id && o.Mode == BackupMode.Mirror && !string.IsNullOrWhiteSpace(o.DestinationPath) &&
                                        !PathUtil.SamePath(o.DestinationPath, dst) && PathUtil.IsWithin(dst, o.DestinationPath)) is { } mirror)
            r.Errors.Add($"The destination is inside {PathUtil.NormalizeDir(mirror.DestinationPath)}, which '{mirror.Name}' mirrors from " +
                         $"{PathUtil.NormalizeDir(mirror.SourcePath)}: that job would delete this backup. Choose a folder outside it.");
        else if (job.Mode == BackupMode.Mirror && dst.Length > 0 && Path.IsPathFullyQualified(dst) &&
                 allJobs.FirstOrDefault(o => o.Id != job.Id && !string.IsNullOrWhiteSpace(o.DestinationPath) &&
                                             !PathUtil.SamePath(o.DestinationPath, dst) && PathUtil.IsWithin(o.DestinationPath, dst)) is { } inner)
            r.Errors.Add($"'{inner.Name}' backs up into {PathUtil.NormalizeDir(inner.DestinationPath)}, inside this destination. Mirroring here would delete that backup. " +
                         "Use 'Only add and update' or choose another destination.");

        foreach (var (marker, label) in new[] { (job.SourceMarker, "source"), (job.DestinationMarker, "destination") })
        {
            if (string.IsNullOrWhiteSpace(marker)) continue;
            if (Path.IsPathRooted(marker) || marker.Contains(".."))
                r.Errors.Add($"The {label} marker must be a file name relative to the {label} folder, not a full path.");
        }
        if (job.IsNetworkSource)
        {
            if (string.IsNullOrWhiteSpace(job.Network!.Computer) || string.IsNullOrWhiteSpace(job.Network.ShareName))
                r.Errors.Add("This job's other PC is not set up. Add the folder again from Ready Data Backup Companion.");
            if (string.IsNullOrWhiteSpace(job.DestinationMarker))
                r.Warnings.Add("Without a destination marker, a different drive that gets the same letter could be written to. Use 'Create marker'.");
        }
        else if (string.IsNullOrWhiteSpace(job.SourceMarker) || string.IsNullOrWhiteSpace(job.DestinationMarker))
            r.Warnings.Add("Without marker files on both sides, a different drive that gets the same letter could be mirrored over. Use 'Create marker'.");

        foreach (var f in job.IncludeFiles)
            if (!Robocopy.RobocopyCommand.IsPlainFileName(f))
                r.Errors.Add($"'{f}' is not a plain file name. Listed files must be names in the source folder, without folders or wildcards.");

        if (job.Schedule.Enabled)
        {
            if (job.Schedule.Times.Count == 0) r.Errors.Add("Add at least one scheduled time, or turn the schedule off.");
            foreach (var t in job.Schedule.Times)
                if (TaskSchedulerService.ParseTime(t) == null) r.Errors.Add($"'{t}' is not a valid time (use 24-hour HH:mm, e.g. 05:30).");
            if (job.Schedule.Days.Count == 0) r.Errors.Add("Pick at least one day for the schedule.");
        }

        if (job.Copy.Threads is < 1 or > 128) r.Errors.Add("Copy threads must be between 1 and 128.");
        if (job.Copy.Retries is < 0 or > 1000) r.Errors.Add("Retries must be between 0 and 1000.");
        if (job.Copy.RetryWaitSeconds is < 0 or > 3600) r.Errors.Add("Retry wait must be between 0 and 3600 seconds.");
        if (job.Versioning.KeepDays < 1) r.Errors.Add("Keep versions for at least 1 day.");
        if (job.Versioning.MinimumKeepDays < 0 || job.Versioning.MinimumKeepDays > job.Versioning.KeepDays)
            r.Errors.Add("Protected days must be between 0 and the retention period.");
        if (job.Safety.MaxDeletePercent is < 0 or > 100 || job.Safety.MaxChangePercent is < 0 or > 100)
            r.Errors.Add("Safety percentages must be between 0 and 100.");
        if (!job.Versioning.Enabled && job.Mode == BackupMode.Mirror)
            r.Warnings.Add("Versioning is off: files deleted or changed on the source will be permanently lost from the backup on the next run.");
        if (!job.Safety.Enabled)
            r.Warnings.Add("The safety guard is off: mass deletions or ransomware-encrypted files will be mirrored without asking.");
        return r;
    }
}
