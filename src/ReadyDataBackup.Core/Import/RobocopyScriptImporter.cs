using System.Text;
using System.Text.RegularExpressions;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Import;

public sealed class ImportResult
{
    public List<BackupJob> Jobs { get; } = new();
    public List<string> Notes { get; } = new();
}

/// <summary>
/// Turns existing robocopy batch scripts into jobs: source/destination, IF EXIST marker files, exclusions and options.
/// Also repairs a classic mistake: single quotes are not quotes in cmd.exe, so 'system volume information'
/// was passed to robocopy as three separate (useless) exclusions.
/// </summary>
public static partial class RobocopyScriptImporter
{
    [GeneratedRegex(@"IF\s+EXIST\s+(""[^""]+""|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex IfExistRegex();

    public static ImportResult ImportFile(string path) => Import(File.ReadAllText(path), Path.GetFileNameWithoutExtension(path));

    public static ImportResult Import(string scriptText, string baseName)
    {
        var result = new ImportResult();
        var markers = IfExistRegex().Matches(scriptText)
            .Select(m => m.Groups[1].Value.Trim('"').Trim())
            .Where(p => p.Length > 3)
            .ToList();

        var lines = scriptText.Replace("^\r\n", " ").Replace("^\n", " ").Split('\n');
        var index = 0;
        foreach (var raw in lines)
        {
            var tokens = Tokenize(raw.Trim(), out var fixedQuotes);
            var at = tokens.FindIndex(t => t.Equals("robocopy", StringComparison.OrdinalIgnoreCase) ||
                                           t.EndsWith("\\robocopy.exe", StringComparison.OrdinalIgnoreCase) ||
                                           t.Equals("robocopy.exe", StringComparison.OrdinalIgnoreCase));
            if (at < 0 || tokens.Count < at + 3) continue;

            index++;
            var job = new BackupJob
            {
                Name = Humanize(baseName) + (index > 1 ? $" {index}" : ""),
                SourcePath = PathUtil.NormalizeDir(tokens[at + 1]),
                DestinationPath = PathUtil.NormalizeDir(tokens[at + 2]),
                Mode = BackupMode.Additive,
                ExcludeDirs = new(),
                ExcludeFiles = new(),
            };
            job.Copy.UseBackupMode = false;
            job.Copy.CopySecurity = false;
            job.Copy.SkipJunctions = false;
            job.Copy.Threads = 1;
            var purge = false;
            var unknown = new List<string>();

            List<string>? listTarget = null;
            for (var i = at + 3; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.StartsWith('/'))
                {
                    listTarget = null;
                    var sw = t.ToUpperInvariant();
                    var arg = sw.Contains(':') ? sw[(sw.IndexOf(':') + 1)..] : "";
                    switch (sw.Split(':')[0])
                    {
                        case "/MIR": job.Mode = BackupMode.Mirror; break;
                        case "/PURGE": purge = true; break;
                        case "/E": case "/S": break;
                        case "/B": case "/ZB": job.Copy.UseBackupMode = true; break;
                        case "/COPYALL": case "/SEC": job.Copy.CopySecurity = true; break;
                        case "/COPY": job.Copy.CopySecurity = arg.Contains('S'); break;
                        case "/MT": job.Copy.Threads = int.TryParse(arg, out var mt) ? mt : 8; break;
                        case "/R": if (int.TryParse(arg, out var r)) job.Copy.Retries = Math.Max(r, 1); break;
                        case "/W": if (int.TryParse(arg, out var w)) job.Copy.RetryWaitSeconds = w; break;
                        case "/XJ": case "/XJD": job.Copy.SkipJunctions = true; break;
                        case "/XD": listTarget = job.ExcludeDirs; break;
                        case "/XF": listTarget = job.ExcludeFiles; break;
                        case "/LOG": case "/LOG+": case "/UNILOG": case "/UNILOG+": case "/TEE": case "/NP": case "/NFL": case "/NDL":
                        case "/NJH": case "/NJS": case "/DCOPY": case "/FP": case "/BYTES": case "/V": case "/ETA": case "/Z":
                            break;
                        default: unknown.Add(t); break;
                    }
                    continue;
                }
                if (listTarget == null)
                {
                    unknown.Add(t);
                    continue;
                }
                if (t.EndsWith('/') || t.StartsWith('\\') && t.Length < 3)
                {
                    result.Notes.Add($"Dropped '{t}' from the exclusion list — looks like a typo of a switch (e.g. xf/ instead of /XF).");
                    continue;
                }
                if (markers.Any(m => string.Equals(Path.GetFileName(m), t, StringComparison.OrdinalIgnoreCase)))
                    continue; // marker files are excluded automatically
                if (!listTarget.Contains(t, StringComparer.OrdinalIgnoreCase)) listTarget.Add(t);
            }
            if (purge) job.Mode = BackupMode.Mirror;

            foreach (var d in new[] { "System Volume Information", "$RECYCLE.BIN" })
                if (!job.ExcludeDirs.Contains(d, StringComparer.OrdinalIgnoreCase)) job.ExcludeDirs.Add(d);

            foreach (var m in markers)
            {
                var dir = PathUtil.NormalizeDir(Path.GetDirectoryName(m) ?? m);
                var file = Path.GetFileName(m);
                if (PathUtil.SamePath(dir, job.SourcePath)) job.SourceMarker = file;
                else if (PathUtil.SamePath(dir, job.DestinationPath)) job.DestinationMarker = file;
            }

            foreach (var q in fixedQuotes)
                result.Notes.Add($"Fixed the exclusion {q}: single quotes aren't quotes in batch files, so the original script never excluded it.");
            if (unknown.Count > 0)
                result.Notes.Add($"{job.Name}: ignored unrecognised items {string.Join(" ", unknown)}.");
            if (job.SourceMarker == null || job.DestinationMarker == null)
                result.Notes.Add($"{job.Name}: no IF EXIST marker found for the {(job.SourceMarker == null ? "source" : "destination")} — consider creating one.");
            result.Jobs.Add(job);
        }

        if (result.Jobs.Count == 0) result.Notes.Add("No robocopy command was found in the script.");
        return result;
    }

    /// <summary>Splits a cmd line into tokens honouring double quotes, and (leniently) single quotes the way the author meant them.</summary>
    public static List<string> Tokenize(string line, out List<string> fixedSingleQuoted)
    {
        fixedSingleQuoted = new();
        var tokens = new List<string>();
        var sb = new StringBuilder();
        var i = 0;
        while (i < line.Length)
        {
            var c = line[i];
            if (char.IsWhiteSpace(c)) { Flush(); i++; continue; }
            if (c == '"')
            {
                var end = line.IndexOf('"', i + 1);
                if (end < 0) end = line.Length;
                sb.Append(line, i + 1, end - i - 1);
                i = end + 1;
                continue;
            }
            if (c == '\'' && sb.Length == 0)
            {
                var end = line.IndexOf('\'', i + 1);
                if (end > i)
                {
                    var inner = line.Substring(i + 1, end - i - 1);
                    if (inner.Contains(' ') || inner.Length > 0) fixedSingleQuoted.Add($"'{inner}'");
                    sb.Append(inner);
                    i = end + 1;
                    continue;
                }
            }
            if (c is '(' or ')' && sb.Length == 0) { i++; continue; }
            sb.Append(c);
            i++;
        }
        Flush();
        return tokens;

        void Flush()
        {
            if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
        }
    }

    private static string Humanize(string name)
    {
        var spaced = Regex.Replace(name, "(?<=[a-z])(?=[A-Z])", " ").Replace('_', ' ').Replace('-', ' ').Trim();
        return spaced.Length == 0 ? "Imported job" : spaced;
    }
}
