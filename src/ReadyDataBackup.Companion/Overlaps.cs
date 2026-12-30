namespace ReadyDataBackup.Companion;

/// <summary>Something that is backed up, or ticked to be: a whole folder, or only some files of it.</summary>
public sealed record BackupScope(string Name, string Path, IReadOnlyList<string> Files);

/// <summary>What the "Back up with Ready Data Backup" window says about a choice that would store something twice.</summary>
/// <param name="Warning">Null when there is nothing to say.</param>
/// <param name="Covered">All of it is backed up already, as part of another folder.</param>
public sealed record Overlap(string? Warning, bool Covered);

/// <summary>
/// Finds folders inside, or around, one that is already backed up. (The very same folder isn't an overlap: adding it
/// again updates its backup.) Uses only the base library, so the tests can include it.
/// </summary>
public static class Overlaps
{
    /// <param name="chosen">What would be added.</param>
    /// <param name="backedUp">This PC's backups that are turned on.</param>
    /// <param name="alsoTicked">The other ticked items in the window.</param>
    public static Overlap Find(BackupScope chosen, IEnumerable<BackupScope> backedUp, IEnumerable<BackupScope> alsoTicked, string serverName)
    {
        var existing = backedUp.ToList();
        // It has its own backup already: adding it again only updates that one.
        if (existing.Any(b => WithSlash(b.Path).Equals(WithSlash(chosen.Path), StringComparison.OrdinalIgnoreCase) && (b.Files.Count == 0 || chosen.Files.Count > 0)))
            return new(null, false);
        var several = chosen.Files.Count > 1;

        // Inside a folder that is backed up as a whole: the closest one.
        var outer = existing.Where(b => b.Files.Count == 0 && IsInside(chosen.Path, b.Path)).MaxBy(b => b.Path.Length);
        if (outer != null)
            return new($"Already backed up as part of \"{outer.Name}\". Tick {(several ? "them" : "it")} only if you want a second copy.", true);

        var warnings = new List<string>();
        var inner = chosen.Files.Count > 0 ? [] : existing.Where(b => IsInside(b.Path, chosen.Path)).ToList();
        if (inner.Count == 1)
            warnings.Add($"Contains \"{inner[0].Name}\", which already has its own backup, so it would be stored twice. " +
                         $"Once this folder is backed up, you can remove \"{inner[0].Name}\" from the list; its earlier backups stay on {serverName}.");
        else if (inner.Count > 1)
            warnings.Add($"Contains {Names(inner)}, which already have their own backups, so they would be stored twice. " +
                         $"Once this folder is backed up, you can remove them from the list; their earlier backups stay on {serverName}.");

        var outerTicked = alsoTicked.Where(b => b.Files.Count == 0 && IsInside(chosen.Path, b.Path)).MaxBy(b => b.Path.Length);
        if (outerTicked != null)
            warnings.Add($"Also part of \"{outerTicked.Name}\", which is ticked here too, so {(several ? "they" : "it")} would be stored twice.");
        return new(warnings.Count == 0 ? null : string.Join(" ", warnings), false);
    }

    /// <summary>True when the path is somewhere below the folder (not the folder itself).</summary>
    public static bool IsInside(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder)) return false;
        var (p, f) = (WithSlash(path), WithSlash(folder));
        return p.Length > f.Length && p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    private static string WithSlash(string path) => path.Trim().Replace('/', '\\').TrimEnd('\\') + "\\";

    private static string Names(List<BackupScope> scopes)
    {
        var names = scopes.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).Select(s => $"\"{s.Name}\"").ToList();
        if (names.Count > 3) return $"{names[0]}, {names[1]} and {names.Count - 2} others";
        return string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
    }
}
