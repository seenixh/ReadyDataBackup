using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Companion;

/// <summary>
/// "Save logs": the companion's log, its version and the Windows version in one text file, with personal details masked
/// (<see cref="PrivacyMask"/>, shared with the app).
/// </summary>
public static partial class CompanionLogs
{
    public const string Program = "Ready Data Backup Companion";

    public static string SuggestedFileName => $"ReadyDataBackupCompanion-logs-{DateTime.Now:yyyy-MM-dd-HHmm}.txt";

    /// <summary>The backup server's names, so log lines about it are masked too.</summary>
    public static void LearnNames()
    {
        try
        {
            if (!File.Exists(CompanionPaths.PairingFile)) return;
            if (JsonNode.Parse(File.ReadAllText(CompanionPaths.PairingFile)) is not JsonObject o) return;
            string? Text(string name) =>
                o.FirstOrDefault(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            PrivacyMask.AddComputer(Text("ServerName"));
            if (Text("ServerUrl") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u)) PrivacyMask.AddComputer(u.Host);
        }
        catch { /* logging must never fail */ }
    }

    public static void Save(string file, CompanionModel? model)
    {
        LearnNames();
        var sb = new StringBuilder();
        sb.AppendLine(Program + " logs");
        sb.AppendLine(new string('=', Program.Length + 5));
        sb.AppendLine($"Saved:     {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"Program:   {Program} {SystemInfo.ProgramVersion(typeof(CompanionLogs).Assembly)}");
        sb.AppendLine($"Windows:   {SystemInfo.Windows}");
        sb.AppendLine($".NET:      {Environment.Version}");
        sb.AppendLine($"Saved by:  {(SystemInfo.IsAdministrator ? "an administrator" : "a user without administrator rights")}");
        if (model != null)
        {
            sb.AppendLine($"Server:    {(model.IsPaired ? model.ConnectionText : "not connected to a backup server")}");
            if (model.IsPaired)
                sb.AppendLine("Backed up: " + model.Items.Count switch
                {
                    0 => "nothing chosen yet",
                    1 => "1 folder or file",
                    var n => $"{n} folders or files",
                });
        }
        sb.AppendLine();

        var log = ReadLog();
        var problems = log.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => ProblemRegex().IsMatch(l)).TakeLast(40).ToList();
        sb.AppendLine($"Recent problems ({(problems.Count == 0 ? "none in the log" : "newest last")})");
        sb.AppendLine("---------------");
        foreach (var line in problems) sb.AppendLine(line);
        sb.AppendLine();
        sb.AppendLine("Log");
        sb.AppendLine("---");
        sb.AppendLine(log.Length == 0 ? "(the log is empty)" : log);
        sb.AppendLine();
        sb.AppendLine("Personal details are masked: e-mail and IP addresses, user and account names and IDs, the names of this PC and the");
        sb.AppendLine("backup server, and home folders (C:\\Users\\<user>) are replaced by tags such as <user> or <pc-1a2b>.");
        sb.AppendLine("The same name always gets the same tag. There are no passwords or backed-up files in here.");

        var tmp = file + ".tmp";
        File.WriteAllText(tmp, PrivacyMask.Mask(sb.ToString()), new UTF8Encoding(false));
        File.Move(tmp, file, overwrite: true);
        Log.Write($"Logs saved ({new FileInfo(file).Length / 1024} KB)");
    }

    private static string ReadLog()
    {
        var sb = new StringBuilder();
        foreach (var f in new[] { CompanionPaths.LogFile + ".old", CompanionPaths.LogFile })
        {
            try
            {
                if (!File.Exists(f)) continue;
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                sb.Append(reader.ReadToEnd());
            }
            catch (Exception ex) { sb.AppendLine($"({Path.GetFileName(f)} could not be read: {ex.Message})"); }
        }
        return sb.ToString().TrimEnd();
    }

    [GeneratedRegex(@"error|fail|unhandled|exception|could not|couldn't|can't|cannot|rejected|denied|timed out", RegexOptions.IgnoreCase)]
    private static partial Regex ProblemRegex();
}
