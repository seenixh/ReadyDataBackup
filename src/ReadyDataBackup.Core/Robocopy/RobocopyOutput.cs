using System.Text.RegularExpressions;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Robocopy;

public enum RoboEntryKind { NewFile, ChangedFile, ExtraFile, ExtraDir, NewDir, Dir, Mismatch, Other }

public readonly record struct RoboEntry(RoboEntryKind Kind, string Class, long Size, string Path, bool IsDir);

public sealed class RoboTotals
{
    public long Total { get; set; }
    public long Copied { get; set; }
    public long Skipped { get; set; }
    public long Mismatch { get; set; }
    public long Failed { get; set; }
    public long Extras { get; set; }
}

/// <summary>Parses robocopy log lines produced with /FP /BYTES /NP /NDL (English robocopy).</summary>
public static partial class RobocopyLineParser
{
    [GeneratedRegex(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2} ERROR (\d+) \(0x[0-9A-Fa-f]+\) (.*)$")]
    private static partial Regex ErrorLineRegex();

    [GeneratedRegex(@"^\s*([^:\d][^:]*?)\s*:\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s+(-?\d+)\s*$")]
    private static partial Regex SummaryRegex();

    [GeneratedRegex(@"(\s*Waiting \d+ seconds\.\.\.(\s*Retrying\.\.\.)?|\s+Retrying\.\.\.)$")]
    private static partial Regex RetrySuffixRegex();

    [GeneratedRegex(@"^(.*?)\s*(-?\d+)$")]
    private static partial Regex DirMetaRegex();

    [GeneratedRegex(@"^\s*(Source|Dest)\s*:\s*(.+?)\s*$")]
    private static partial Regex HeaderPathRegex();

    // Error actions robocopy prints, longest first, so the path can be split off reliably.
    private static readonly string[] KnownActions =
    [
        "Accessing Destination Directory", "Accessing Source Directory", "Creating Destination Directory",
        "Copying NTFS Security to Destination Directory", "Copying NTFS Security to Destination File",
        "Copying Directory Attributes", "Changing File Attributes", "Deleting Extra Directory", "Deleting Extra File",
        "Scanning Destination Directory", "Scanning Source Directory", "Opening Log File", "Copying File",
        "Copying Directory", "Changing Directory Attributes", "Restoring Directory Times", "Copying Directory Times",
        "Setting File Times",
    ];

    public static bool TryParseEntry(string line, out RoboEntry entry)
    {
        entry = default;
        if (line.Length < 4 || line[0] != '\t') return false;
        var parts = line.Split('\t');
        var pi = parts.Length - 1;
        while (pi > 0 && parts[pi].Trim().Length == 0) pi--;
        if (pi < 2) return false;

        var path = RetrySuffixRegex().Replace(parts[pi].TrimEnd('\r', ' '), "");
        if (!LooksLikePath(path)) return false;

        var meta = new List<string>();
        for (var i = 1; i < pi; i++)
        {
            var t = parts[i].Trim();
            if (t.Length > 0) meta.Add(t);
        }

        var isDir = path.EndsWith('\\');
        string cls;
        long size = 0;
        if (isDir)
        {
            var m = meta.Count > 0 ? DirMetaRegex().Match(meta[0]) : Match.Empty;
            if (m.Success) { cls = m.Groups[1].Value.Trim(); long.TryParse(m.Groups[2].Value, out size); }
            else cls = meta.Count > 0 ? meta[0] : "";
        }
        else
        {
            if (meta.Count == 0) return false;
            if (!long.TryParse(meta[^1].Replace(",", ""), out size)) return false;
            cls = meta.Count >= 2 ? meta[0] : "";
        }

        entry = new RoboEntry(Classify(cls, isDir), cls, size, path, isDir);
        return true;
    }

    private static bool LooksLikePath(string p) =>
        p.Length >= 3 && ((char.IsLetter(p[0]) && p[1] == ':' && p[2] == '\\') || p.StartsWith(@"\\", StringComparison.Ordinal));

    public static RoboEntryKind Classify(string cls, bool isDir)
    {
        if (cls.Length == 0) return isDir ? RoboEntryKind.Dir : RoboEntryKind.Other;
        if (cls.StartsWith("*EXTRA", StringComparison.OrdinalIgnoreCase)) return isDir ? RoboEntryKind.ExtraDir : RoboEntryKind.ExtraFile;
        if (cls.Contains("Mismatch", StringComparison.OrdinalIgnoreCase)) return RoboEntryKind.Mismatch;
        if (isDir) return cls.Equals("New Dir", StringComparison.OrdinalIgnoreCase) ? RoboEntryKind.NewDir : RoboEntryKind.Dir;
        if (cls.Equals("New File", StringComparison.OrdinalIgnoreCase)) return RoboEntryKind.NewFile;
        switch (cls.ToLowerInvariant())
        {
            case "newer":
            case "older":
            case "changed":
            case "tweaked":
            case "modified":
                return RoboEntryKind.ChangedFile;
            default:
                return RoboEntryKind.Other;
        }
    }

    public static bool TryParseError(string line, out int code, out string action, out string path)
    {
        code = 0; action = ""; path = "";
        var m = ErrorLineRegex().Match(line.TrimEnd());
        if (!m.Success) return false;
        code = int.Parse(m.Groups[1].Value);
        var rest = m.Groups[2].Value;
        foreach (var a in KnownActions)
        {
            if (rest.StartsWith(a + " ", StringComparison.OrdinalIgnoreCase))
            {
                action = a;
                path = rest[(a.Length + 1)..].Trim();
                return true;
            }
        }
        // Unknown action: split at the first thing that looks like a path.
        var idx = Regex.Match(rest, @"([A-Za-z]:\\|\\\\)").Index;
        if (idx > 0) { action = rest[..idx].Trim(); path = rest[idx..].Trim(); }
        else action = rest;
        return true;
    }

    public static bool TryParseSummary(string line, out RoboTotals totals)
    {
        totals = new RoboTotals();
        var m = SummaryRegex().Match(line);
        if (!m.Success) return false;
        totals.Total = long.Parse(m.Groups[2].Value);
        totals.Copied = long.Parse(m.Groups[3].Value);
        totals.Skipped = long.Parse(m.Groups[4].Value);
        totals.Mismatch = long.Parse(m.Groups[5].Value);
        totals.Failed = long.Parse(m.Groups[6].Value);
        totals.Extras = long.Parse(m.Groups[7].Value);
        return true;
    }

    public static bool TryParseHeaderPath(string line, out string which, out string path)
    {
        which = ""; path = "";
        var m = HeaderPathRegex().Match(line);
        if (!m.Success || !LooksLikePath(m.Groups[2].Value)) return false;
        which = m.Groups[1].Value;
        path = m.Groups[2].Value;
        return true;
    }
}

/// <summary>
/// Consumes robocopy log lines and accumulates statistics. In scan mode it also keeps the exact list of
/// destination items that would be overwritten or removed, so they can be versioned before the real copy.
/// </summary>
public sealed class RobocopyAccumulator
{
    private readonly bool _collect;
    private readonly TextWriter? _changes;
    private readonly int _sampleSize;
    private readonly Random _rng;
    private readonly int _changesCap;
    private string _sourceRoot;
    private string _destRoot;
    private RobocopyError? _pendingError;
    private int _summaryIndex;
    private long _changesWritten, _changesOmitted;

    public RobocopyAccumulator(string sourceRoot, string destRoot, bool collectLists, TextWriter? changesWriter = null,
        int sampleSize = 0, Random? rng = null, int changesCap = 250_000)
    {
        _sourceRoot = PathUtil.WithSlash(sourceRoot);
        _destRoot = PathUtil.WithSlash(destRoot);
        _collect = collectLists;
        _changes = changesWriter;
        _sampleSize = sampleSize;
        _rng = rng ?? new Random();
        _changesCap = changesCap;
    }

    public long NewFiles, NewBytes, ChangedFiles, ChangedBytes, ExtraFiles, ExtraBytes, ExtraDirs, NewDirs, MismatchItems;
    public long LinesSeen, CopyEntriesSeen, CopyBytesSeen;

    /// <summary>Destination-relative paths of files that would be overwritten.</summary>
    public List<(string Rel, long Size)> Changed { get; } = new();
    /// <summary>Destination-relative paths of files that would be removed.</summary>
    public List<(string Rel, long Size)> ExtraFileList { get; } = new();
    /// <summary>Destination-relative paths of directories that would be removed (no trailing slash).</summary>
    public List<string> ExtraDirList { get; } = new();
    /// <summary>Random sample of source-relative paths that will be copied (for verification).</summary>
    public List<string> CopySample { get; } = new();

    public List<RobocopyError> Errors { get; } = new();
    public List<string> FatalErrors { get; } = new();
    public HashSet<string> UnknownClasses { get; } = new(StringComparer.OrdinalIgnoreCase);
    public RoboTotals? Dirs { get; private set; }
    public RoboTotals? Files { get; private set; }
    public RoboTotals? Bytes { get; private set; }
    public string? LastItem { get; private set; }

    public void Feed(string rawLine)
    {
        LinesSeen++;
        var line = rawLine.TrimEnd('\r');
        if (line.Length == 0) return;

        if (_pendingError != null)
        {
            // The line after an ERROR line is the Windows error description.
            if (!line.StartsWith('\t') && !line.StartsWith("ERROR", StringComparison.Ordinal) && !char.IsDigit(line[0]))
            {
                _pendingError.Message = line.Trim();
                _pendingError = null;
                return;
            }
            _pendingError = null;
        }

        if (line[0] == '\t')
        {
            if (RobocopyLineParser.TryParseEntry(line, out var e)) OnEntry(e);
            return;
        }

        if (RobocopyLineParser.TryParseError(line, out var code, out var action, out var path))
        {
            // Retries repeat the same error; keep one record per path/action.
            var existing = Errors.FirstOrDefault(x => x.Code == code && x.Path == path && x.Action == action);
            if (existing == null)
            {
                _pendingError = new RobocopyError { Code = code, Action = action, Path = path };
                if (Errors.Count < 500) Errors.Add(_pendingError);
            }
            return;
        }

        if (line.StartsWith("ERROR :", StringComparison.Ordinal) || line.StartsWith("ERROR:", StringComparison.Ordinal) && !line.Contains("RETRY LIMIT", StringComparison.Ordinal))
        {
            if (FatalErrors.Count < 20) FatalErrors.Add(line.Trim());
            return;
        }

        if (RobocopyLineParser.TryParseHeaderPath(line, out var which, out var headerPath))
        {
            if (which == "Source") _sourceRoot = PathUtil.WithSlash(headerPath);
            else _destRoot = PathUtil.WithSlash(headerPath);
            return;
        }

        if (RobocopyLineParser.TryParseSummary(line, out var totals))
        {
            switch (_summaryIndex++)
            {
                case 0: Dirs = totals; break;
                case 1: Files = totals; break;
                case 2: Bytes = totals; break;
            }
        }
    }

    private void OnEntry(RoboEntry e)
    {
        LastItem = e.Path;
        switch (e.Kind)
        {
            case RoboEntryKind.NewFile:
                NewFiles++; NewBytes += e.Size; CopyEntriesSeen++; CopyBytesSeen += e.Size;
                Sample(e.Path);
                WriteChange('+', e.Path, _sourceRoot);
                break;
            case RoboEntryKind.ChangedFile:
                ChangedFiles++; ChangedBytes += e.Size; CopyEntriesSeen++; CopyBytesSeen += e.Size;
                Sample(e.Path);
                if (_collect && Rel(_sourceRoot, e.Path) is { } crel) Changed.Add((crel, e.Size));
                WriteChange('~', e.Path, _sourceRoot);
                break;
            case RoboEntryKind.ExtraFile:
                ExtraFiles++; ExtraBytes += Math.Max(0, e.Size);
                if (_collect && Rel(_destRoot, e.Path) is { } xrel) ExtraFileList.Add((xrel, e.Size));
                WriteChange('-', e.Path, _destRoot);
                break;
            case RoboEntryKind.ExtraDir:
                ExtraDirs++;
                if (_collect && Rel(_destRoot, e.Path) is { } drel && drel.Length > 0) ExtraDirList.Add(drel.TrimEnd('\\'));
                WriteChange('-', e.Path, _destRoot);
                break;
            case RoboEntryKind.NewDir:
                NewDirs++;
                break;
            case RoboEntryKind.Mismatch:
                MismatchItems++;
                break;
            case RoboEntryKind.Other when !e.IsDir && e.Class.Length > 0 && !e.Class.Equals("Same", StringComparison.OrdinalIgnoreCase):
                UnknownClasses.Add(e.Class);
                break;
        }
    }

    private void Sample(string fullSourcePath)
    {
        if (_sampleSize <= 0) return;
        var rel = Rel(_sourceRoot, fullSourcePath);
        if (rel == null) return;
        var n = NewFiles + ChangedFiles; // 1-based index of this item
        if (CopySample.Count < _sampleSize) CopySample.Add(rel);
        else
        {
            var j = _rng.NextInt64(n);
            if (j < _sampleSize) CopySample[(int)j] = rel;
        }
    }

    private void WriteChange(char kind, string fullPath, string root)
    {
        if (_changes == null) return;
        if (_changesWritten >= _changesCap) { _changesOmitted++; return; }
        _changesWritten++;
        _changes.Write(kind);
        _changes.Write(' ');
        _changes.WriteLine(Rel(root, fullPath) ?? fullPath);
    }

    public void CompleteChanges()
    {
        if (_changes != null && _changesOmitted > 0)
            _changes.WriteLine($"… {_changesOmitted:N0} more entries not listed");
    }

    private static string? Rel(string root, string full) => PathUtil.Relative(root, full);
}
