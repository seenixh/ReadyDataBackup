namespace ReadyDataBackup.Core.Models;

public enum RunOutcome { Running, Success, Warning, Failed, SafetyHold, Skipped, Cancelled, Preview }

public enum RunTrigger { Scheduled, Manual, Approved, Preview }

public enum RunPhase { Queued, Preflight, Scanning, Safety, Versioning, Copying, Verifying, Pruning, Finished }

public sealed class RunRecord
{
    public string RunId { get; set; } = "";
    public string JobId { get; set; } = "";
    public string JobName { get; set; } = "";
    public RunTrigger Trigger { get; set; }
    public string Machine { get; set; } = Environment.MachineName;
    public string RunAs { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string DestinationPath { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public RunOutcome Outcome { get; set; } = RunOutcome.Running;
    public string Summary { get; set; } = "";
    public List<string> Warnings { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public ScanStats Scan { get; set; } = new();
    public CopyStats Copy { get; set; } = new();
    public VersionStats Versions { get; set; } = new();
    public VerifyStats Verify { get; set; } = new();
    public List<RobocopyError> CopyErrors { get; set; } = new();
    public HoldInfo? Hold { get; set; }
    public string? ScanLogFile { get; set; }
    public string? CopyLogFile { get; set; }
    public string? ChangesFile { get; set; }
    public long? DestFreeBytes { get; set; }
    public long? DestTotalBytes { get; set; }

    public TimeSpan Duration => (EndedUtc ?? DateTime.UtcNow) - StartedUtc;
}

public sealed class ScanStats
{
    public long NewFiles { get; set; }
    public long NewBytes { get; set; }
    public long ChangedFiles { get; set; }
    public long ChangedBytes { get; set; }
    public long DeletedFiles { get; set; }
    public long DeletedBytes { get; set; }
    public long DeletedDirs { get; set; }
    public long SourceFiles { get; set; }
    public long SourceBytes { get; set; }
    public long SourceDirs { get; set; }
    public double Seconds { get; set; }

    public long FilesToCopy => NewFiles + ChangedFiles;
    public long BytesToCopy => NewBytes + ChangedBytes;
    public bool HasChanges => NewFiles + ChangedFiles + DeletedFiles + DeletedDirs > 0;
}

public sealed class CopyStats
{
    public int ExitCode { get; set; } = -1;
    public long FilesCopied { get; set; }
    public long BytesCopied { get; set; }
    public long FilesFailed { get; set; }
    public long FilesRemoved { get; set; }
    public long DirsCopied { get; set; }
    public long DirsFailed { get; set; }
    public double Seconds { get; set; }
}

public sealed class VersionStats
{
    public string? Snapshot { get; set; }
    public long ItemsVersioned { get; set; }
    public long BytesVersioned { get; set; }
    public long Failures { get; set; }
    public int SnapshotsPruned { get; set; }
    public long BytesPruned { get; set; }
}

public sealed class VerifyStats
{
    public int FilesChecked { get; set; }
    public long BytesChecked { get; set; }
    public int Mismatches { get; set; }
    public int Skipped { get; set; }
    public List<string> MismatchPaths { get; set; } = new();
}

public sealed class RobocopyError
{
    public int Code { get; set; }
    public string Action { get; set; } = "";
    public string Path { get; set; } = "";
    public string Message { get; set; } = "";

    public override string ToString() => $"Error {Code}: {Action} {Path} — {Message}";
}

public sealed class HoldInfo
{
    public string Reason { get; set; } = "";
    public long Deletes { get; set; }
    public long Changes { get; set; }
    public double DeletePercent { get; set; }
    public double ChangePercent { get; set; }
    public List<string> SampleDeletes { get; set; } = new();
    public List<string> SampleChanges { get; set; } = new();
    public string? ChangesFile { get; set; }
}

/// <summary>Durable per-job summary used by the dashboard and the monitor.</summary>
public sealed class JobState
{
    public string JobId { get; set; } = "";
    public string? LastRunId { get; set; }
    public RunOutcome? LastOutcome { get; set; }
    public DateTime? LastRunUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public string? LastSummary { get; set; }
    public int ConsecutiveFailures { get; set; }
    public long? LastSourceFiles { get; set; }
    public long? LastSourceBytes { get; set; }
    public double? LastScanSeconds { get; set; }
    public double? LastCopyBytesPerSecond { get; set; }
    public string? PendingHoldRunId { get; set; }
    public HoldInfo? PendingHold { get; set; }
}

/// <summary>Live progress of a run in progress, written by the engine roughly once per second.</summary>
public sealed class LiveStatus
{
    public string JobId { get; set; } = "";
    public string RunId { get; set; } = "";
    public RunPhase Phase { get; set; }
    public string PhaseText { get; set; } = "";
    public double? Percent { get; set; }
    public long FilesDone { get; set; }
    public long FilesTotal { get; set; }
    public long BytesDone { get; set; }
    public long BytesTotal { get; set; }
    public string? CurrentItem { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime PhaseStartedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public int ProcessId { get; set; }
}

public sealed class AppEvent
{
    public DateTime TimeUtc { get; set; } = DateTime.UtcNow;
    public NotifyLevel Level { get; set; }
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public string? JobId { get; set; }
    public string? RunId { get; set; }
}

public sealed class Approval
{
    public DateTime ApprovedUtc { get; set; } = DateTime.UtcNow;
    public long MaxDeletes { get; set; }
    public long MaxChanges { get; set; }
    public string? HoldRunId { get; set; }
    public string ApprovedBy { get; set; } = Environment.UserName;
}

public sealed class SnapshotManifest
{
    public string Snapshot { get; set; } = "";
    public string JobId { get; set; } = "";
    public string RunId { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public long TotalBytes { get; set; }
    public int ItemCount { get; set; }
    public List<SnapshotItem> Items { get; set; } = new();
}

public enum SnapshotItemKind { Changed, Deleted }

public sealed class SnapshotItem
{
    public string Path { get; set; } = "";
    public SnapshotItemKind Kind { get; set; }
    public bool IsDir { get; set; }
    public long Size { get; set; }
    public DateTime? LastWriteUtc { get; set; }
}
