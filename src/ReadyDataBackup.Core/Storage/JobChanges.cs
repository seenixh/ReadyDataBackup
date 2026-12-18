using ReadyDataBackup.Core.Models;

namespace ReadyDataBackup.Core.Storage;

/// <summary>Describes what changed in the list of jobs, for the log: jobs added, changed and deleted.</summary>
public static class JobChanges
{
    public static List<string> Describe(IReadOnlyList<BackupJob> before, IReadOnlyList<BackupJob> after)
    {
        var lines = new List<string>();
        foreach (var job in after)
        {
            var old = before.FirstOrDefault(b => b.Id == job.Id);
            if (old == null)
            {
                lines.Add($"Job added: '{job.Name}' ({Summary(job)})");
                continue;
            }
            var changes = Differences(old, job);
            if (changes.Count > 0) lines.Add($"Job changed: '{job.Name}': {string.Join("; ", changes)}");
        }
        foreach (var old in before.Where(b => after.All(a => a.Id != b.Id)))
            lines.Add($"Job deleted: '{old.Name}' ({old.SourceDisplay} → {Show(old.DestinationPath)})");
        return lines;
    }

    public static string Summary(BackupJob job) =>
        $"{job.SourceDisplay} → {Show(job.DestinationPath)}, {ModeText(job.Mode)}, {ScheduleText(job)}" + (job.Enabled ? "" : ", turned off");

    public static string ScheduleText(BackupJob job)
    {
        var s = job.Schedule;
        if (!s.Enabled) return "run by hand";
        var days = s.Days.Distinct().ToList();
        var when = days.Count is 0 or 7 ? "daily" : "on " + string.Join(", ", days.OrderBy(d => ((int)d + 6) % 7).Select(d => d.ToString()[..3]));
        return s.Times.Count == 0 ? when + " (no time set)" : $"{when} at {string.Join(", ", s.Times)}";
    }

    private static string ModeText(BackupMode mode) => mode == BackupMode.Mirror ? "mirror" : "only add and update";

    private static string Show(string? value) => string.IsNullOrWhiteSpace(value) ? "(none)" : value;

    private static List<string> Differences(BackupJob a, BackupJob b)
    {
        var d = new List<string>();
        if (a.Name != b.Name) d.Add($"renamed from '{a.Name}'");
        if (a.Enabled != b.Enabled) d.Add(b.Enabled ? "turned on" : "turned off");
        if (!Util.PathUtil.SamePath(a.SourcePath, b.SourcePath)) d.Add($"source {Show(a.SourcePath)} → {Show(b.SourcePath)}");
        if (!Util.PathUtil.SamePath(a.DestinationPath, b.DestinationPath)) d.Add($"destination {Show(a.DestinationPath)} → {Show(b.DestinationPath)}");
        if (a.Mode != b.Mode) d.Add($"{ModeText(a.Mode)} → {ModeText(b.Mode)}");
        if (ScheduleText(a) != ScheduleText(b)) d.Add($"schedule {ScheduleText(a)} → {ScheduleText(b)}");
        if (!string.Equals(a.SourceMarker, b.SourceMarker, StringComparison.OrdinalIgnoreCase))
            d.Add($"source marker {Show(a.SourceMarker)} → {Show(b.SourceMarker)}");
        if (!string.Equals(a.DestinationMarker, b.DestinationMarker, StringComparison.OrdinalIgnoreCase))
            d.Add($"destination marker {Show(a.DestinationMarker)} → {Show(b.DestinationMarker)}");

        var other = new List<string>();
        if (!Same(a.ExcludeDirs, b.ExcludeDirs) || !Same(a.ExcludeFiles, b.ExcludeFiles)) other.Add("exclusions");
        if (!Same(a.IncludeFiles, b.IncludeFiles)) other.Add("files to copy");
        if (!Same(a.Copy, b.Copy)) other.Add("copy options");
        if (!Same(a.Versioning, b.Versioning)) other.Add("versions");
        if (!Same(a.Safety, b.Safety)) other.Add("safety guard");
        if (!Same(a.Verify, b.Verify)) other.Add("checks");
        if (!Same(a.Alerts, b.Alerts)) other.Add("alerts");
        if (a.Schedule.WakeComputer != b.Schedule.WakeComputer || a.Schedule.RunMissedOnStartup != b.Schedule.RunMissedOnStartup)
            other.Add("schedule options");
        // The companion renews the share's password now and then; that isn't worth a line.
        if (Share(a) != Share(b)) other.Add("the other PC's share");
        if (other.Count > 0) d.Add(string.Join(", ", other) + " changed");
        return d;
    }

    private static string Share(BackupJob j) => j.Network is { } n ? $"{n.Computer}|{n.ShareName}|{n.LocalPath}|{n.UserName}" : "";

    private static bool Same<T>(T a, T b) => Json.Serialize(a, indented: false) == Json.Serialize(b, indented: false);
}
