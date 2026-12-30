using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace ReadyDataBackup.Companion;

/// <summary>Something that could be backed up, offered in the "Back up with Ready Data Backup" window.</summary>
public sealed class Candidate : System.ComponentModel.INotifyPropertyChanged
{
    private bool _selected;
    private string _name = "";
    private string? _warning;

    public string Path { get; init; } = "";
    public List<string> Files { get; init; } = new();
    public string Kind { get; init; } = "";
    public string? Note { get; set; }
    public string? Problem { get; init; }
    /// <summary>It would be stored twice (see <see cref="Overlaps"/>).</summary>
    public string? Warning { get => _warning; set { if (_warning == value) return; _warning = value; PropertyChanged?.Invoke(this, new(nameof(Warning))); } }
    /// <summary>It is already backed up as part of another folder.</summary>
    public bool Covered { get; set; }
    public bool CanSelect => Problem == null;
    public bool Selected { get => _selected && CanSelect; set { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
    public string Name { get => _name; set { _name = value; PropertyChanged?.Invoke(this, new(nameof(Name))); } }
    public string What => Files.Count == 0 ? Path
        : Files.Count <= 3 ? $"{string.Join(", ", Files)} in {Path}"
        : $"{Files.Count} files in {Path}";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public BackupScope Scope => new(string.IsNullOrWhiteSpace(Name) ? Candidates.FolderName(Path) : Name.Trim(), Path, Files);

    public AddSpec ToSpec() => new() { Name = Name.Trim(), Path = Path, Files = Files.ToList() };
}

/// <summary>Turns what was right-clicked into things to back up: folders, files (grouped per folder) and apps (their data folders).</summary>
public static class Candidates
{
    private static readonly string[] GenericNames =
    [
        "microsoft", "microsoft corporation", "windows", "program files", "programs", "bin", "x64", "x86", "app", "application",
        "common files", "packages", "temp", "cache", "google", "google llc", "mozilla corporation", "apps", "launcher", "update",
    ];

    public static List<Candidate> From(IEnumerable<string> paths)
    {
        var result = new List<Candidate>();
        var looseFiles = new List<string>();
        foreach (var raw in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(CleanArgument).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(raw)) { result.Add(Folder(raw)); continue; }
            if (!File.Exists(raw)) continue;
            var ext = System.IO.Path.GetExtension(raw).ToLowerInvariant();
            if (ext == ".lnk")
            {
                var target = ResolveShortcut(raw);
                var label = System.IO.Path.GetFileNameWithoutExtension(raw);
                if (target != null && Directory.Exists(target)) result.Add(Folder(target));
                else if (target != null && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(target)) result.AddRange(ForApp(target, label));
                else if (target != null && File.Exists(target)) looseFiles.Add(target);
                else result.AddRange(ForApp(null, label));
                continue;
            }
            if (ext == ".exe") { result.AddRange(ForApp(raw, null)); continue; }
            looseFiles.Add(raw);
        }
        foreach (var group in looseFiles.GroupBy(f => System.IO.Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase))
        {
            var folder = group.Key;
            var names = group.Select(f => System.IO.Path.GetFileName(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            result.Add(new Candidate
            {
                Path = folder, Files = names, Kind = names.Count == 1 ? "File" : "Files",
                Name = names.Count == 1 ? System.IO.Path.GetFileNameWithoutExtension(names[0]) : $"{FolderName(folder)} (files)",
                Selected = true, Problem = Sharing.CannotShare(folder),
                Note = "Only these files. To back up everything in the folder, right-click the folder instead.",
            });
        }
        // The same folder offered twice (e.g. two shortcuts of one app): keep the first.
        return result.GroupBy(c => c.Path.TrimEnd('\\') + "|" + string.Join("|", c.Files), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }

    /// <summary>
    /// A path from Explorer's command line. A drive arrives as "D:\" which Windows' argument rules turn into D:" (the
    /// backslash escapes the quote), and a bare "D:" would mean the current folder on D:, so both become D:\.
    /// </summary>
    public static string CleanArgument(string arg)
    {
        var p = arg.Trim().Trim('"').Trim();
        if (p.Length == 2 && p[1] == ':' && char.IsLetter(p[0])) p += "\\";
        return p;
    }

    private static Candidate Folder(string path,string kind = "Folder", bool selected = true, string? note = null, string? name = null) => new()
    {
        Path = System.IO.Path.GetFullPath(path).TrimEnd('\\') is var p && p.Length == 2 ? p + "\\" : System.IO.Path.GetFullPath(path).TrimEnd('\\'),
        Kind = kind, Name = name ?? FolderName(path), Selected = selected, Note = note, Problem = Sharing.CannotShare(path),
    };

    public static string FolderName(string path)
    {
        var trimmed = path.TrimEnd('\\');
        var name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? $"Drive {trimmed.TrimEnd(':')}" : name;
    }

    /// <summary>
    /// An app's settings and data usually live in AppData or Documents under its product or company name; the program
    /// folder itself can normally be reinstalled. Offers what exists, data folders first.
    /// </summary>
    public static List<Candidate> ForApp(string? exePath, string? shortcutName)
    {
        var list = new List<Candidate>();
        string? product = null, description = null, company = null, exeName = null, programFolder = null;
        if (exePath != null)
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(exePath);
                product = vi.ProductName;
                description = vi.FileDescription;
                company = vi.CompanyName;
            }
            catch { /* no version info */ }
            exeName = System.IO.Path.GetFileNameWithoutExtension(exePath);
            programFolder = System.IO.Path.GetDirectoryName(exePath);
        }
        // The shortcut's name is what the user clicked ("Excel"); a suite's product name ("Microsoft Office") is too broad.
        var appLabel = Clean(shortcutName) ?? Clean(description) ?? Clean(product) ?? Clean(exeName) ?? "App";
        var names = new[] { product, shortcutName, description, exeName, programFolder != null ? System.IO.Path.GetFileName(programFolder) : null }
            .Select(Clean).Where(n => n != null).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Apps keep data under the company's folder too: %AppData%\Microsoft\Excel, %AppData%\Canneverbe Limited\CDBurnerXP.
        var companies = new[] { Tidy(company), CompanyStem(company) }
            .Where(c => c is { Length: >= 2 }).Select(c => c!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var bases = new (Environment.SpecialFolder Folder, string Label)[]
        {
            (Environment.SpecialFolder.ApplicationData, "settings (AppData\\Roaming)"),
            (Environment.SpecialFolder.LocalApplicationData, "data (AppData\\Local)"),
            (Environment.SpecialFolder.MyDocuments, "files in Documents"),
            (Environment.SpecialFolder.CommonApplicationData, "shared data (ProgramData)"),
        };
        foreach (var (folder, label) in bases)
        {
            var root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root)) continue;
            foreach (var n in names)
            {
                var candidates = companies.Select(c => System.IO.Path.Combine(root, c, n)).ToList();
                candidates.Add(System.IO.Path.Combine(root, n));
                foreach (var c in candidates)
                {
                    if (!Directory.Exists(c) || IsProgramFolder(c, programFolder)) continue;
                    if (folder == Environment.SpecialFolder.LocalApplicationData && IsMostlyCache(c)) continue;
                    list.Add(Folder(c, "App data", selected: list.Count == 0 || folder == Environment.SpecialFolder.ApplicationData,
                        note: $"{appLabel} {label}", name: $"{appLabel}{(folder == Environment.SpecialFolder.ApplicationData ? "" : " " + label.Split(' ')[0])}"));
                    break;
                }
            }
        }
        // Not for Windows' own programs (Notepad lives in C:\Windows, which can't be shared).
        if (programFolder != null && Directory.Exists(programFolder) && Sharing.CannotShare(programFolder) == null)
            list.Add(Folder(programFolder, "Program", selected: list.Count == 0 && !IsUnderProgramFiles(programFolder),
                note: IsUnderProgramFiles(programFolder) ? "The program itself. It can usually be reinstalled, so this is rarely needed." : "The program folder (a portable app keeps its settings here).",
                name: appLabel + " program"));
        if (list.Count == 0)
            list.Add(new Candidate
            {
                Path = exePath ?? shortcutName ?? "", Kind = "App", Name = appLabel,
                Problem = $"No data folder was found for {appLabel}. Open its settings to see where it keeps its files, then right-click that folder instead.",
            });
        return list.GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }

    private static string? Clean(string? name)
    {
        var n = Tidy(name);
        if (string.IsNullOrEmpty(n) || n.Length < 3) return null;
        if (GenericNames.Contains(n.ToLowerInvariant()) || n.Contains("Operating System", StringComparison.OrdinalIgnoreCase)) return null;
        return n;
    }

    /// <summary>Without ® ™ ©, extra spaces or characters a folder name can't have.</summary>
    private static string? Tidy(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = System.Text.RegularExpressions.Regex.Replace(name.Replace("®", "").Replace("™", "").Replace("©", ""), @"\s+", " ").Trim().Trim('.');
        return n.Length == 0 || n.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ? null : n;
    }

    /// <summary>"Microsoft Corporation" → "Microsoft", "Adobe Inc." → "Adobe".</summary>
    private static string? CompanyStem(string? company)
    {
        var n = Tidy(company);
        if (n == null) return null;
        var stem = System.Text.RegularExpressions.Regex.Replace(n,
            @"[,\s]+(Corporation|Corp|Incorporated|Inc|LLC|L\.L\.C|Ltd|Limited|GmbH|AG|S\.A|SA|B\.V|BV|Co|Company|Software|Technologies|Pty)\.?$", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        return stem.Length >= 2 ? stem : null;
    }

    private static bool IsProgramFolder(string candidate, string? programFolder) =>
        programFolder != null && (string.Equals(candidate.TrimEnd('\\'), programFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                                  programFolder.StartsWith(candidate.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    private static bool IsUnderProgramFiles(string path) =>
        new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(p => p.Length > 0)
            .Any(p => path.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>Browser-style Local folders that are only caches (Cache, Code Cache, GPUCache, ...).</summary>
    private static bool IsMostlyCache(string folder)
    {
        try
        {
            var subs = Directory.GetDirectories(folder).Select(d => System.IO.Path.GetFileName(d).ToLowerInvariant()).ToList();
            return subs.Count > 0 && subs.All(s => s.Contains("cache") || s is "logs" or "temp" or "crashpad" or "crash reports");
        }
        catch { return false; }
    }

    // ---- Shortcuts ----

    public static string? ResolveShortcut(string lnk)
    {
        try
        {
            var link = (IShellLinkW)new CShellLink();
            ((IPersistFile)link).Load(lnk, 0);
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var target = Environment.ExpandEnvironmentVariables(sb.ToString());
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (Exception ex)
        {
            Log.Write($"Could not read the shortcut {lnk}: {ex.Message}");
            return null;
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr findData, uint flags);
    }
}
