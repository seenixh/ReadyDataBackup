using ReadyDataBackup.Companion;

namespace ReadyDataBackup.Tests;

public static partial class Program
{
    private static Task CompanionOverlaps()
    {
        static BackupScope Scope(string name, string path, params string[] files) => new(name, path, files);
        static Overlap Find(BackupScope chosen, BackupScope[] backedUp, params BackupScope[] ticked) => Overlaps.Find(chosen, backedUp, ticked, "TSERV");
        var docs = Scope("Documents", @"C:\Users\Ann\Documents");
        var projects = Scope("Projects", @"C:\Users\Ann\Documents\Projects");
        var photos = Scope("Photos", @"D:\Photos");

        var r = Find(projects, [docs, photos]);
        Check(r.Covered && r.Warning == "Already backed up as part of \"Documents\". Tick it only if you want a second copy.", "a folder inside a backed-up one: " + r.Warning);
        r = Find(Scope("Files", @"c:\users\ann\documents\Letters", "a.txt", "b.txt"), [docs]);
        Check(r.Covered && r.Warning!.Contains("Tick them only"), "files in a folder inside it, whatever the case of the path: " + r.Warning);
        r = Find(Scope("Deep", @"C:\Users\Ann\Documents\Projects\Deep"), [docs, projects]);
        Check(r.Covered && r.Warning!.Contains("\"Projects\""), "names the closest one: " + r.Warning);

        r = Find(docs, [projects, photos]);
        Check(!r.Covered && r.Warning == "Contains \"Projects\", which already has its own backup, so it would be stored twice. Once this folder is backed up, " +
              "you can remove \"Projects\" from the list; its earlier backups stay on TSERV.", "a folder around a backed-up one: " + r.Warning);
        r = Find(docs, [projects, Scope("Taxes (files)", @"C:\Users\Ann\Documents\Taxes", "2025.pdf")]);
        Check(r.Warning!.StartsWith("Contains \"Projects\" and \"Taxes (files)\", which already have their own backups"), "two of them, one with only some files: " + r.Warning);
        r = Find(Scope("Drive D", @"D:\"), [.. Enumerable.Range(1, 5).Select(i => Scope("F" + i, @"D:\F" + i))]);
        Check(r.Warning!.StartsWith("Contains \"F1\", \"F2\" and 3 others,"), "a whole drive with many: " + r.Warning);

        Check(Find(Scope("Projects 2", @"C:\Users\Ann\Documents\Projects 2"), [projects]) == new Overlap(null, false), "a folder whose name only starts the same isn't inside it");
        Check(Find(docs, [docs, projects]).Warning == null && Find(projects, [docs, projects]).Warning == null, "a folder that has its own backup already: adding it again only updates it");
        Check(Find(Scope("Projects (files)", @"C:\Users\Ann\Documents", "note.txt"), [projects]).Warning == null, "single files next to a backed-up folder");
        Check(Find(projects, [Scope("Documents (files)", docs.Path, "note.txt")]).Warning == null, "a folder where only some files are backed up covers nothing else");

        r = Find(projects, [], docs, photos);
        Check(!r.Covered && r.Warning == "Also part of \"Documents\", which is ticked here too, so it would be stored twice.", "both ticked at once: " + r.Warning);
        Check(Find(docs, [], projects).Warning == null, "said at the inner one only");
        return Task.CompletedTask;
    }
}
