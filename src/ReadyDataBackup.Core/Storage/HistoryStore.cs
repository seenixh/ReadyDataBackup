using System.Text;
using System.Text.Json;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Storage;

/// <summary>Run history, per-job state, live status and the event feed. All plain JSON files.</summary>
public sealed class HistoryStore
{
    private readonly AppPaths _paths;
    private static readonly object EventLock = new();

    public HistoryStore(AppPaths paths) => _paths = paths;

    public AppPaths Paths => _paths;

    public static string NewRunId(string jobId) =>
        $"{DateTime.Now:yyyyMMdd-HHmmss}-{jobId[..Math.Min(6, jobId.Length)]}";

    public string RunDirFor(string runId) => Path.Combine(_paths.RunsDir, runId[..6]);

    public string RunFile(string runId) => Path.Combine(RunDirFor(runId), runId + ".json");

    // ---- Runs --------------------------------------------------------------------------------

    public void SaveRun(RunRecord run) => Json.WriteAtomic(RunFile(run.RunId), run);

    public RunRecord? LoadRun(string runId) => Json.TryRead<RunRecord>(RunFile(runId));

    public IReadOnlyList<RunRecord> LoadRecentRuns(int max, string? jobId = null)
    {
        var result = new List<RunRecord>();
        if (!Directory.Exists(_paths.RunsDir)) return result;
        foreach (var month in Directory.EnumerateDirectories(_paths.RunsDir).OrderByDescending(d => d, StringComparer.Ordinal))
        {
            var files = Directory.EnumerateFiles(month, "*.json")
                .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal);
            foreach (var f in files)
            {
                if (jobId != null && !Path.GetFileNameWithoutExtension(f).EndsWith("-" + jobId[..Math.Min(6, jobId.Length)], StringComparison.OrdinalIgnoreCase))
                    continue;
                var run = Json.TryRead<RunRecord>(f);
                if (run == null) continue;
                if (jobId != null && run.JobId != jobId) continue;
                result.Add(run);
                if (result.Count >= max) return result;
            }
        }
        return result;
    }

    // ---- Job state ---------------------------------------------------------------------------

    public JobState LoadJobState(string jobId) =>
        Json.TryRead<JobState>(_paths.JobStateFile(jobId)) ?? new JobState { JobId = jobId };

    public void SaveJobState(JobState state) => Json.WriteAtomic(_paths.JobStateFile(state.JobId), state);

    // ---- Live status -------------------------------------------------------------------------

    public LiveStatus? ReadLiveStatus(string jobId) => Json.TryRead<LiveStatus>(_paths.LiveStatusFile(jobId));

    public void WriteLiveStatus(LiveStatus status)
    {
        try { Json.WriteAtomic(_paths.LiveStatusFile(status.JobId), status, indented: false); }
        catch (Exception ex) { EngineLog.Warn("Could not write live status: " + ex.Message); }
    }

    public void ClearLiveStatus(string jobId)
    {
        try { File.Delete(_paths.LiveStatusFile(jobId)); } catch { /* ignore */ }
    }

    /// <summary>A live status is only trusted while the owning process is alive and recently updated.</summary>
    public LiveStatus? ReadActiveStatus(string jobId)
    {
        var s = ReadLiveStatus(jobId);
        if (s == null) return null;
        if (DateTime.UtcNow - s.UpdatedUtc > TimeSpan.FromMinutes(3) && !ProcessAlive(s.ProcessId)) return null;
        if (!ProcessAlive(s.ProcessId)) return null;
        return s;
    }

    private static bool ProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; } // exists, but no access (e.g. SYSTEM process)
    }

    // ---- Events ------------------------------------------------------------------------------

    public void AppendEvent(AppEvent ev)
    {
        var line = JsonSerializer.Serialize(ev, Json.Compact) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        lock (EventLock)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(_paths.Root);
                    using var fs = new FileStream(_paths.EventsFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    fs.Write(bytes);
                    return;
                }
                catch (IOException) { Thread.Sleep(25 * (attempt + 1)); }
            }
        }
    }

    public IReadOnlyList<AppEvent> ReadEvents(int max)
    {
        var lines = ReadEventLines();
        var result = new List<AppEvent>();
        for (var i = lines.Count - 1; i >= 0 && result.Count < max; i--)
        {
            try
            {
                var ev = JsonSerializer.Deserialize<AppEvent>(lines[i], Json.Compact);
                if (ev != null) result.Add(ev);
            }
            catch (JsonException) { /* skip torn line */ }
        }
        return result;
    }

    /// <summary>Reads events appended after <paramref name="position"/> (a byte offset); returns the new offset.</summary>
    public long ReadEventsSince(long position, List<AppEvent> into)
    {
        try
        {
            if (!File.Exists(_paths.EventsFile)) return 0;
            using var fs = new FileStream(_paths.EventsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (position > fs.Length) position = 0; // file was trimmed
            fs.Seek(position, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var text = sr.ReadToEnd();
            var lastNewline = text.LastIndexOf('\n');
            if (lastNewline < 0) return position;
            foreach (var line in text[..lastNewline].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var ev = JsonSerializer.Deserialize<AppEvent>(line, Json.Compact);
                    if (ev != null) into.Add(ev);
                }
                catch (JsonException) { }
            }
            return position + Encoding.UTF8.GetByteCount(text[..(lastNewline + 1)]);
        }
        catch (IOException) { return position; }
    }

    public long EventsFileLength()
    {
        try { return File.Exists(_paths.EventsFile) ? new FileInfo(_paths.EventsFile).Length : 0; }
        catch { return 0; }
    }

    private List<string> ReadEventLines()
    {
        try
        {
            if (!File.Exists(_paths.EventsFile)) return new();
            using var fs = new FileStream(_paths.EventsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var lines = new List<string>();
            while (sr.ReadLine() is { } l) if (l.Length > 0) lines.Add(l);
            return lines;
        }
        catch (IOException) { return new(); }
    }

    // ---- Housekeeping ------------------------------------------------------------------------

    public void Cleanup(GeneralSettings settings)
    {
        try
        {
            var now = DateTime.Now;
            if (Directory.Exists(_paths.RunsDir))
            {
                foreach (var file in Directory.EnumerateFiles(_paths.RunsDir, "*", SearchOption.AllDirectories))
                {
                    var age = now - File.GetLastWriteTime(file);
                    var isRecord = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                    var limit = isRecord ? settings.HistoryRetentionDays : settings.DetailedLogRetentionDays;
                    if (limit > 0 && age.TotalDays > limit)
                    {
                        try { File.Delete(file); } catch { /* ignore */ }
                    }
                }
                foreach (var dir in Directory.EnumerateDirectories(_paths.RunsDir))
                {
                    try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
                }
            }

            // Keep the event feed bounded.
            if (File.Exists(_paths.EventsFile) && new FileInfo(_paths.EventsFile).Length > 2_000_000)
            {
                lock (EventLock)
                {
                    var keep = ReadEventLines().TakeLast(2000).ToList();
                    File.WriteAllText(_paths.EventsFile, string.Join("\n", keep) + "\n", Json.Utf8NoBom);
                }
            }

            if (Directory.Exists(_paths.LogsDir))
            {
                foreach (var file in Directory.EnumerateFiles(_paths.LogsDir))
                    if ((now - File.GetLastWriteTime(file)).TotalDays > Math.Max(90, settings.DetailedLogRetentionDays))
                        try { File.Delete(file); } catch { }
            }
        }
        catch (Exception ex)
        {
            EngineLog.Warn("History cleanup failed: " + ex.Message);
        }
    }
}
