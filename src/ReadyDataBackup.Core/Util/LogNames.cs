using System.Text.Json.Nodes;

namespace ReadyDataBackup.Core.Util;

/// <summary>
/// Tells <see cref="PrivacyMask"/> the names this program knows of other PCs and accounts (paired PCs, network shares,
/// their accounts, the e-mail account) and the disks' serial numbers, so log lines about them don't show the names. Reads the files directly:
/// it runs inside logging and must not log or fail.
/// </summary>
public static class LogNames
{
    public static void Learn(string dataRoot)
    {
        try
        {
            var companions = Read(Path.Combine(dataRoot, "state", "companions.json"));
            foreach (var pc in Items(companions, "Pcs"))
            {
                PrivacyMask.AddComputer(Text(pc, "Computer"));
                PrivacyMask.AddAccount(Text(pc, "WindowsUser"));
            }

            var config = Read(Path.Combine(dataRoot, "config.json"));
            foreach (var job in Items(config, "Jobs"))
            {
                var network = Get(job, "Network");
                PrivacyMask.AddComputer(Text(network, "Computer"));
                PrivacyMask.AddAccount(Text(network, "UserName"));
                foreach (var key in new[] { "SourcePath", "DestinationPath" })
                    if (Text(job, key) is { } p && p.StartsWith(@"\\", StringComparison.Ordinal))
                        PrivacyMask.AddComputer(p[2..].Split('\\', '/')[0]);
            }
            PrivacyMask.AddAccount(Text(Get(Get(config, "Notifications"), "Email"), "Username"));

            foreach (var disk in Items(Get(Read(Path.Combine(dataRoot, "state", "monitor.json")), "Drives"), "disks"))
                PrivacyMask.AddSerial(Text(disk, "serial"));

            var moved = Read(Path.Combine(dataRoot, "state", "moved-to.json"));
            if (Text(moved, "Url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u)) PrivacyMask.AddComputer(u.Host);
        }
        catch { /* logging must never fail */ }
    }

    private static JsonNode? Read(string file)
    {
        try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) : null; }
        catch { return null; }
    }

    private static JsonNode? Get(JsonNode? node, string name) =>
        node is JsonObject o ? o.FirstOrDefault(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : null;

    private static string? Text(JsonNode? node, string name) =>
        Get(node, name) is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static IEnumerable<JsonNode?> Items(JsonNode? node, string name) =>
        Get(node, name) is JsonArray a ? a : [];
}
