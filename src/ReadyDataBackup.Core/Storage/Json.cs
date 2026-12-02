using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReadyDataBackup.Core.Storage;

public static class Json
{
    public static readonly JsonSerializerOptions Options = CreateOptions(indented: true);
    public static readonly JsonSerializerOptions Compact = CreateOptions(indented: false);

    private static JsonSerializerOptions CreateOptions(bool indented) => new()
    {
        WriteIndented = indented,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;

    /// <summary>Writes to a temp file then atomically replaces the target, so readers never see a half-written file.</summary>
    public static void WriteAtomic<T>(string path, T value, bool indented = true)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = path + $".{Environment.ProcessId}.tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, indented ? Options : Compact);
        File.WriteAllBytes(tmp, bytes);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 20)
            {
                Thread.Sleep(50 + attempt * 25);
            }
        }
    }

    public static T? Read<T>(string path) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<T>(fs, Options);
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(30 + attempt * 20);
            }
        }
    }

    public static T? TryRead<T>(string path) where T : class
    {
        try { return Read<T>(path); }
        catch { return null; }
    }

    public static string Serialize<T>(T value, bool indented = true) =>
        JsonSerializer.Serialize(value, indented ? Options : Compact);

    public static T? Deserialize<T>(string text) => JsonSerializer.Deserialize<T>(text, Options);

    public static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
}
