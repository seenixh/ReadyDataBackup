using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Engine;

public sealed class BackupException(string message) : Exception(message);

/// <summary>
/// One backup run: preflight (drive identity) → list-only scan → safety guard → free-space check →
/// versioning of everything about to be overwritten/removed → robocopy → hash verification → retention.
/// </summary>
public sealed class BackupRunner
{
    private readonly AppConfig _config;
    private readonly BackupJob _job;
    private readonly AppPaths _paths;
    private readonly HistoryStore _history;
    private readonly RunTrigger _trigger;
    private readonly Action<LiveStatus>? _onStatus;
    private readonly Random _rng = new();
    private RunRecord _run = null!;
    private LiveStatus _live = null!;
    private DateTime _lastStatusPush = DateTime.MinValue;
    private bool _ownsStatus;

    public BackupRunner(AppConfig config, BackupJob job, AppPaths paths, RunTrigger trigger, Action<LiveStatus>? onStatus = null)
    {
        _config = config;
        _job = job;
        _paths = paths;
        _history = new HistoryStore(paths);
        _trigger = trigger;
        _onStatus = onStatus;
    }

    public bool PreviewOnly => _trigger == RunTrigger.Preview;

    /// <summary>Set false in tests to avoid sending notifications.</summary>
    public bool SendNotifications { get; init; } = true;

    public async Task<RunRecord> RunAsync(CancellationToken externalCt = default)
    {
        var elevated = Elevation.IsElevated;
        var src = PathUtil.NormalizeDir(_job.SourcePath);
        var dst = PathUtil.NormalizeDir(_job.DestinationPath);
        _run = new RunRecord
        {
            RunId = HistoryStore.NewRunId(_job.Id),
            JobId = _job.Id,
            JobName = _job.Name,
            Trigger = _trigger,
            RunAs = Elevation.CurrentUser,
            SourcePath = src,
            DestinationPath = dst,
            StartedUtc = DateTime.UtcNow,
        };
        _live = new LiveStatus
        {
            JobId = _job.Id, RunId = _run.RunId, StartedUtc = _run.StartedUtc, PhaseStartedUtc = _run.StartedUtc,
            ProcessId = Environment.ProcessId, Phase = RunPhase.Queued, PhaseText = "Starting…",
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        using var stopWatcher = new CancellationTokenSource();
        var ct = cts.Token;
        FileLock? jobLock = null, ioLock = null;
        NetworkShare? share = null;
        var state = _history.LoadJobState(_job.Id);
        var skippedBusy = false;

        EngineLog.Info($"Run {_run.RunId} for '{_job.Name}' ({_trigger}) as {_run.RunAs}, elevated={elevated}");
        try
        {
            jobLock = FileLock.TryAcquire(_paths.JobLockFile(_job.Id));
            if (jobLock == null)
            {
                skippedBusy = true;
                _run.Outcome = RunOutcome.Skipped;
                _run.Summary = "Skipped: this job is already running.";
                return _run;
            }

            _ownsStatus = true;
            if (!PreviewOnly) ControlFiles.ClearCancel(_paths, _job.Id);
            _ = WatchForCancelAsync(cts, stopWatcher.Token);
            PushStatus(force: true);

            if (_config.General.RunJobsSequentially && !PreviewOnly)
                ioLock = await AcquireIoLockAsync(ct);

            if (_job.Network is { } network)
            {
                SetPhase(RunPhase.Preflight, $"Connecting to {network.Computer}…");
                share = ConnectNetworkSource(network);
                if (share == null) return _run;
                if (!string.Equals(share.Root, network.UncRoot, StringComparison.OrdinalIgnoreCase))
                {
                    src = PathUtil.NormalizeDir(share.Root);
                    _run.Notes.Add($"{network.Computer} was reached by its address: {share.Root}.");
                }
            }

            SetPhase(RunPhase.Preflight, "Checking drives…");
            if (!Preflight(src, dst)) return _run;

            var scan = await ScanAsync(src, dst, elevated, state, ct);

            SetPhase(RunPhase.Safety, "Evaluating changes…");
            var verdict = SafetyGuard.Evaluate(_job.Safety, _job.Mode, _run.Scan);
            if (PreviewOnly)
            {
                if (verdict.Hold) _run.Hold = BuildHold(verdict, scan);
                _run.Outcome = RunOutcome.Preview;
                _run.Summary = DescribeScan();
                return _run;
            }

            if (verdict.Hold)
            {
                var approval = ControlFiles.ReadApproval(_paths, _job.Id);
                if (approval != null && SafetyGuard.ApprovalCovers(approval, _run.Scan, TimeSpan.FromHours(48)))
                {
                    _run.Notes.Add($"Safety hold overridden by {approval.ApprovedBy}: {verdict.Reason}.");
                    ControlFiles.ClearApproval(_paths, _job.Id);
                }
                else
                {
                    _run.Outcome = RunOutcome.SafetyHold;
                    _run.Hold = BuildHold(verdict, scan);
                    _run.Summary = "Safety hold — nothing was changed. " + Capitalize(verdict.Reason) + ".";
                    return _run;
                }
            }

            if (!_run.Scan.HasChanges)
            {
                _run.Copy.ExitCode = 0;
                _run.Notes.Add("No differences found; copy step skipped.");
            }
            else
            {
                EnsureSpace(dst);
                CaptureVersions(scan, dst, ct);
                await CopyAsync(src, dst, elevated, state, ct);
            }

            await VerifyAsync(src, dst, scan, ct);
            PruneVersions(dst);

            _run.Outcome = _run.Errors.Count > 0 ? RunOutcome.Failed
                : _run.Warnings.Count > 0 ? RunOutcome.Warning
                : RunOutcome.Success;
            _run.Summary = DescribeResult();
        }
        catch (OperationCanceledException)
        {
            _run.Outcome = RunOutcome.Cancelled;
            // (A stopped robocopy has no exit code of its own: -1.)
            _run.Summary = "Cancelled by user." + (_run.CopyLogFile == null ? ""
                : _run.Copy.ExitCode < 0 ? " The files copied so far are kept; the next run copies the rest."
                : " The files were already copied.");
            EngineLog.Warn($"Run {_run.RunId} cancelled");
        }
        catch (BackupException ex)
        {
            _run.Outcome = RunOutcome.Failed;
            _run.Errors.Add(ex.Message);
            _run.Summary = ex.Message;
            EngineLog.Error($"Run {_run.RunId} failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            _run.Outcome = RunOutcome.Failed;
            _run.Errors.Add("Unexpected error: " + ex.Message);
            _run.Summary = "Unexpected error: " + ex.Message;
            EngineLog.Error($"Run {_run.RunId} crashed", ex);
        }
        finally
        {
            stopWatcher.Cancel();
            _run.EndedUtc = DateTime.UtcNow;
            if (Directory.Exists(dst) && PathUtil.GetDiskSpace(dst) is { } space)
            {
                _run.DestFreeBytes = space.free;
                _run.DestTotalBytes = space.total;
            }

            if (!PreviewOnly && !skippedBusy)
            {
                try
                {
                    _history.SaveRun(_run);
                    UpdateJobState(state);
                }
                catch (Exception ex) { EngineLog.Error("Could not save run history", ex); }

                if (SendNotifications)
                {
                    try { await NotifyAsync(); }
                    catch (Exception ex) { EngineLog.Error("Notification failed", ex); }
                }
                _history.Cleanup(_config.General);
            }
            if (_ownsStatus)
            {
                _live.Phase = RunPhase.Finished;
                _onStatus?.Invoke(_live);
                _history.ClearLiveStatus(_job.Id);
            }
            share?.Dispose();
            ioLock?.Dispose();
            jobLock?.Dispose();
            EngineLog.Info($"Run {_run.RunId} finished: {_run.Outcome} — {_run.Summary}");
        }
        return _run;
    }

    // ---- Steps ------------------------------------------------------------------------------

    /// <summary>Signs in to the other PC's share. Null when the run ends here (PC off = skipped, anything else = failed).</summary>
    private NetworkShare? ConnectNetworkSource(NetworkSource network)
    {
        var password = SecretProtector.Unprotect(network.ProtectedPassword);
        if (string.IsNullOrEmpty(password))
        {
            Fail($"The sign-in for {network.Computer} is missing or can't be read on this computer. Open Ready Data Backup Companion on {network.Computer} and add the folder again.");
            return null;
        }
        try
        {
            return NetworkShare.Connect(network.UncRoot, network.UserName, password, Companions.CompanionRegistry.AddressesFor(_paths, network.CompanionId));
        }
        catch (NetworkShare.ConnectException ex) when (ex.Problem == ShareProblem.Unreachable)
        {
            _run.Outcome = RunOutcome.Skipped;
            var seen = Companions.CompanionRegistry.Find(_paths, network.CompanionId)?.LastSeenUtc;
            _run.Summary = seen is { } t && DateTime.UtcNow - t < TimeSpan.FromMinutes(10)
                ? $"Skipped: {network.Computer} is on (its companion app checked in {Format.Relative(t)}), but its shared folders can't be reached from this computer. " +
                  $"File sharing may be blocked by the firewall or network type on {network.Computer} (it must be a Private network). Tries again within the hour."
                : $"Skipped: {ex.Message} It is backed up automatically the next time it is on.";
            return null;
        }
        catch (NetworkShare.ConnectException ex)
        {
            Fail(ex.Message);
            return null;
        }
    }

    private bool Preflight(string src, string dst)
    {
        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst))
            return Fail("The job has no source or destination folder.");
        if (PathUtil.Overlaps(src, dst))
            return Fail("Source and destination overlap; refusing to run.");

        if (!CheckLocation(src, "Source", _job.SourceMarker)) return false;
        if (!CheckLocation(dst, "Destination", _job.DestinationMarker)) return false;
        return true;

        bool CheckLocation(string path, string label, string? marker)
        {
            if (!Directory.Exists(path))
            {
                var root = Path.GetPathRoot(path);
                var driveMissing = !string.IsNullOrEmpty(root) && !Directory.Exists(root);
                return Fail(driveMissing
                        ? $"{label} drive {root} is not connected."
                        : $"{label} folder {path} does not exist.",
                    driveMissing);
            }
            if (!string.IsNullOrWhiteSpace(marker) && !File.Exists(Path.Combine(path, marker.Trim())))
            {
                var elsewhere = FindMarkerElsewhere(marker.Trim());
                var hint = elsewhere.Count > 0 ? $" The marker was found on {string.Join(", ", elsewhere)} — the drive letter may have changed." : "";
                return Fail($"{label} identity check failed: {marker} was not found in {path}. A different drive may be mounted there, so nothing was touched.{hint}");
            }
            return true;
        }
    }

    private bool Fail(string message, bool driveMissing = false)
    {
        if (driveMissing && !_job.Alerts.AlertWhenDriveMissing)
        {
            _run.Outcome = RunOutcome.Skipped;
            _run.Summary = message + " Skipped (alerts for missing drives are off for this job).";
        }
        else
        {
            _run.Outcome = RunOutcome.Failed;
            _run.Errors.Add(message);
            _run.Summary = message;
        }
        return false;
    }

    private static List<string> FindMarkerElsewhere(string marker)
    {
        var found = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && File.Exists(Path.Combine(d.RootDirectory.FullName, marker)))
                        found.Add(d.RootDirectory.FullName);
                }
                catch { }
            }
        }
        catch { }
        return found;
    }

    private async Task<RobocopyAccumulator> ScanAsync(string src, string dst, bool elevated, JobState state, CancellationToken ct)
    {
        SetPhase(RunPhase.Scanning, "Comparing source and backup…");
        var runDir = _history.RunDirFor(_run.RunId);
        Directory.CreateDirectory(runDir);
        var scanLog = Path.Combine(runDir, _run.RunId + ".scan.log");
        var changesPath = Path.Combine(runDir, _run.RunId + ".changes.txt");

        var warnings = new List<string>();
        var args = RobocopyCommand.Build(_job, src, dst, listOnly: true, scanLog, elevated, warnings);
        foreach (var w in warnings.Distinct()) _run.Warnings.Add(w);

        RobocopyAccumulator acc;
        RobocopyProcessResult res;
        await using (var changes = new StreamWriter(changesPath, false, Json.Utf8NoBom))
        {
            changes.WriteLine($"# Changes found by run {_run.RunId} ({DateTime.Now:g})");
            changes.WriteLine("# + new   ~ updated   - removed from source");
            acc = new RobocopyAccumulator(src, dst, collectLists: true, changes,
                _job.Verify.Enabled ? Math.Max(0, _job.Verify.NewFileSamples) : 0, _rng);
            var expected = state.LastScanSeconds;
            res = await RobocopyProcess.RunAsync(args, scanLog, line =>
            {
                acc.Feed(line);
                if ((DateTime.UtcNow - _lastStatusPush).TotalMilliseconds < 700) return;
                _live.CurrentItem = acc.LastItem;
                _live.FilesDone = acc.NewFiles + acc.ChangedFiles + acc.ExtraFiles;
                _live.PhaseText = $"Comparing… {acc.NewFiles + acc.ChangedFiles:N0} to copy, {acc.ExtraFiles:N0} removed from source";
                _live.Percent = expected is > 1 ? Math.Min(99, (DateTime.UtcNow - _live.PhaseStartedUtc).TotalSeconds / expected.Value * 100) : null;
                PushStatus();
            }, ct);
            acc.CompleteChanges();
        }

        _run.ScanLogFile = scanLog;
        _run.ChangesFile = changesPath;
        if (res.Cancelled) throw new OperationCanceledException();
        if (res.ExitCode >= 16 || acc.Files == null)
        {
            var why = acc.FatalErrors.FirstOrDefault() ?? acc.Errors.FirstOrDefault()?.ToString() ?? RobocopyCommand.DescribeExitCode(res.ExitCode);
            throw new BackupException("The comparison scan failed: " + why);
        }
        if (acc.UnknownClasses.Count > 0)
            _run.Warnings.Add("Robocopy reported entries Ready Data Backup did not recognise (" + string.Join(", ", acc.UnknownClasses.Take(5)) +
                              "). Versioning only understands English robocopy output.");
        if (acc.Errors.Count > 0)
        {
            _run.Warnings.Add($"{acc.Errors.Count:N0} items could not be read during the comparison (see errors).");
            _run.CopyErrors.AddRange(acc.Errors.Take(100));
        }

        var mirror = _job.Mode == BackupMode.Mirror;
        _run.Scan = new ScanStats
        {
            NewFiles = acc.NewFiles,
            NewBytes = acc.NewBytes,
            ChangedFiles = acc.ChangedFiles,
            ChangedBytes = acc.ChangedBytes,
            DeletedFiles = mirror ? acc.ExtraFiles : 0,
            DeletedBytes = mirror ? acc.ExtraBytes : 0,
            DeletedDirs = mirror ? acc.ExtraDirs : 0,
            SourceFiles = acc.Files?.Total ?? 0,
            SourceBytes = acc.Bytes?.Total ?? 0,
            SourceDirs = acc.Dirs?.Total ?? 0,
            Seconds = res.Elapsed.TotalSeconds,
        };
        EngineLog.Info($"Scan: {_run.Scan.NewFiles} new, {_run.Scan.ChangedFiles} changed, {_run.Scan.DeletedFiles} removed, {_run.Scan.SourceFiles} source files");
        return acc;
    }

    private HoldInfo BuildHold(SafetyVerdict v, RobocopyAccumulator scan) => new()
    {
        Reason = Capitalize(v.Reason),
        Deletes = _run.Scan.DeletedFiles,
        Changes = _run.Scan.ChangedFiles,
        DeletePercent = Math.Round(v.DeletePercent, 2),
        ChangePercent = Math.Round(v.ChangePercent, 2),
        SampleDeletes = _job.Mode == BackupMode.Mirror ? scan.ExtraFileList.Take(200).Select(x => x.Rel).ToList() : new(),
        SampleChanges = scan.Changed.Take(200).Select(x => x.Rel).ToList(),
        ChangesFile = _run.ChangesFile,
    };

    private void EnsureSpace(string dst)
    {
        var need = _run.Scan.BytesToCopy;
        if (need <= 0 || PathUtil.GetDiskSpace(dst) is not { } space) return;
        var reserve = Math.Min(2L * 1024 * 1024 * 1024, space.total / 100);
        if (space.free - need >= reserve) return;

        SetPhase(RunPhase.Pruning, "Freeing space by removing old versions…");
        var pr = new VersionStore(dst).Prune(_job.Versioning, need + reserve);
        _run.Versions.SnapshotsPruned += pr.Removed;
        _run.Versions.BytesPruned += pr.BytesRemoved;
        if (pr.Removed > 0) _run.Notes.Add($"Removed {pr.Removed} old version snapshot(s) ({Format.Bytes(pr.BytesRemoved)}) to make room.");

        if (PathUtil.GetDiskSpace(dst) is { } after && after.free - need < reserve)
            throw new BackupException($"Not enough free space on the destination: {Format.Bytes(need)} to copy but only {Format.Bytes(after.free)} free " +
                                      $"(versions newer than {_job.Versioning.MinimumKeepDays} days are protected).");
    }

    private void CaptureVersions(RobocopyAccumulator scan, string dst, CancellationToken ct)
    {
        if (!_job.Versioning.Enabled) return;
        var mirror = _job.Mode == BackupMode.Mirror;
        IReadOnlyList<(string, long)> extraFiles = mirror ? scan.ExtraFileList : [];
        IReadOnlyList<string> extraDirs = mirror ? scan.ExtraDirList : [];
        if (scan.Changed.Count + extraFiles.Count + extraDirs.Count == 0) return;

        SetPhase(RunPhase.Versioning, "Preserving previous versions…");
        var store = new VersionStore(dst);
        var failures = new List<string>();
        var name = store.NewSnapshotName(DateTime.Now);
        var manifest = store.Capture(name, _job.Id, _run.RunId, scan.Changed, extraFiles, extraDirs, failures,
            (done, total, item) =>
            {
                _live.FilesDone = done;
                _live.FilesTotal = total;
                _live.Percent = total > 0 ? done * 100.0 / total : null;
                _live.CurrentItem = item;
                PushStatus();
            }, ct);

        _run.Versions.Snapshot = manifest?.Snapshot;
        _run.Versions.ItemsVersioned = manifest?.ItemCount ?? 0;
        _run.Versions.BytesVersioned = manifest?.TotalBytes ?? 0;
        _run.Versions.Failures = failures.Count;
        if (failures.Count > 0)
        {
            foreach (var f in failures) EngineLog.Warn(f);
            _run.Warnings.Add($"{failures.Count:N0} items could not be preserved as versions before being replaced: " +
                              string.Join("; ", failures.Take(3)));
        }
    }

    private async Task CopyAsync(string src, string dst, bool elevated, JobState state, CancellationToken ct)
    {
        SetPhase(RunPhase.Copying, "Copying…");
        _live.FilesTotal = _run.Scan.FilesToCopy;
        _live.BytesTotal = _run.Scan.BytesToCopy;
        var copyLog = Path.Combine(_history.RunDirFor(_run.RunId), _run.RunId + ".copy.log");
        var args = RobocopyCommand.Build(_job, src, dst, listOnly: false, copyLog, elevated);
        var acc = new RobocopyAccumulator(src, dst, collectLists: false);

        var res = await RobocopyProcess.RunAsync(args, copyLog, line =>
        {
            acc.Feed(line);
            if ((DateTime.UtcNow - _lastStatusPush).TotalMilliseconds < 700) return;
            _live.FilesDone = acc.CopyEntriesSeen;
            _live.BytesDone = acc.CopyBytesSeen;
            _live.CurrentItem = acc.LastItem;
            _live.Percent = _live.BytesTotal > 0 ? Math.Min(100, acc.CopyBytesSeen * 100.0 / _live.BytesTotal)
                : _live.FilesTotal > 0 ? Math.Min(100, acc.CopyEntriesSeen * 100.0 / _live.FilesTotal) : null;
            _live.PhaseText = $"Copying {Math.Min(acc.CopyEntriesSeen, _live.FilesTotal):N0} of {_live.FilesTotal:N0} files";
            PushStatus();
        }, ct);

        _run.CopyLogFile = copyLog;
        _run.Copy = new CopyStats
        {
            ExitCode = res.ExitCode,
            FilesCopied = acc.Files?.Copied ?? acc.CopyEntriesSeen,
            BytesCopied = acc.Bytes?.Copied ?? acc.CopyBytesSeen,
            FilesFailed = acc.Files?.Failed ?? acc.Errors.Count,
            FilesRemoved = _job.Mode == BackupMode.Mirror ? acc.Files?.Extras ?? 0 : 0,
            DirsCopied = acc.Dirs?.Copied ?? 0,
            DirsFailed = acc.Dirs?.Failed ?? 0,
            Seconds = res.Elapsed.TotalSeconds,
        };
        foreach (var e in acc.Errors.Take(200)) _run.CopyErrors.Add(e);
        if (res.Cancelled) throw new OperationCanceledException();

        if (res.ExitCode >= 16)
            throw new BackupException("Robocopy stopped with a fatal error: " +
                                      (acc.FatalErrors.FirstOrDefault() ?? acc.Errors.FirstOrDefault()?.ToString() ?? "unknown error"));
        if ((res.ExitCode & 8) != 0 || _run.Copy.FilesFailed > 0)
        {
            var first = acc.Errors.FirstOrDefault();
            _run.Warnings.Add($"{_run.Copy.FilesFailed:N0} files and {_run.Copy.DirsFailed:N0} folders could not be copied" +
                              (first != null ? $" (e.g. {first.Path}: {first.Message})" : "") + ".");
        }
        if (_run.Copy.BytesCopied > 512L * 1024 * 1024 && res.Elapsed.TotalSeconds > 5)
            state.LastCopyBytesPerSecond = _run.Copy.BytesCopied / res.Elapsed.TotalSeconds;
    }

    private async Task VerifyAsync(string src, string dst, RobocopyAccumulator scan, CancellationToken ct)
    {
        if (!_job.Verify.Enabled) return;
        SetPhase(RunPhase.Verifying, "Verifying copies (SHA-256)…");
        var sample = new List<string>(scan.CopySample);
        sample.AddRange(Verifier.PickRandomExisting(_job, src, Math.Max(0, _job.Verify.ExistingFileSamples), _rng, ct));
        if (sample.Count == 0) return;
        var maxBytes = Math.Max(1, _job.Verify.MaxGBPerRun) * 1024L * 1024 * 1024;
        _run.Verify = await Verifier.VerifyAsync(src, dst, sample, maxBytes, (i, n, item) =>
        {
            _live.FilesDone = i;
            _live.FilesTotal = n;
            _live.Percent = n > 0 ? i * 100.0 / n : null;
            _live.CurrentItem = item;
            PushStatus();
        }, ct);
        if (_run.Verify.Mismatches > 0)
            _run.Warnings.Add($"{_run.Verify.Mismatches} file(s) differ between source and backup even though size and date match — " +
                              "possible silent corruption on one of the drives: " + string.Join(", ", _run.Verify.MismatchPaths.Take(3)));
    }

    private void PruneVersions(string dst)
    {
        SetPhase(RunPhase.Pruning, "Applying version retention…");
        try
        {
            var pr = new VersionStore(dst).Prune(_job.Versioning);
            _run.Versions.SnapshotsPruned += pr.Removed;
            _run.Versions.BytesPruned += pr.BytesRemoved;
            foreach (var e in pr.Errors.Take(3)) _run.Warnings.Add(e);
        }
        catch (Exception ex)
        {
            _run.Warnings.Add("Version retention failed: " + ex.Message);
        }
    }

    // ---- Bookkeeping -----------------------------------------------------------------------

    private void UpdateJobState(JobState state)
    {
        state.LastRunId = _run.RunId;
        state.LastOutcome = _run.Outcome;
        state.LastRunUtc = _run.StartedUtc;
        state.LastSummary = _run.Summary;
        switch (_run.Outcome)
        {
            case RunOutcome.Success:
            case RunOutcome.Warning:
                state.LastSuccessUtc = _run.EndedUtc;
                state.ConsecutiveFailures = 0;
                state.PendingHold = null;
                state.PendingHoldRunId = null;
                state.LastSourceFiles = _run.Scan.SourceFiles;
                state.LastSourceBytes = _run.Scan.SourceBytes;
                state.LastScanSeconds = _run.Scan.Seconds;
                break;
            case RunOutcome.Failed:
                state.ConsecutiveFailures++;
                break;
            case RunOutcome.SafetyHold:
                state.PendingHold = _run.Hold;
                state.PendingHoldRunId = _run.RunId;
                state.LastScanSeconds = _run.Scan.Seconds;
                break;
        }
        _history.SaveJobState(state);
    }

    private async Task NotifyAsync()
    {
        var (level, title) = _run.Outcome switch
        {
            RunOutcome.Success => (NotifyLevel.Success, $"{_job.Name}: backup completed"),
            RunOutcome.Warning => (NotifyLevel.Warning, $"{_job.Name}: completed with warnings"),
            RunOutcome.Failed => (NotifyLevel.Error, $"{_job.Name}: backup FAILED"),
            RunOutcome.SafetyHold => (NotifyLevel.Error, $"{_job.Name}: safety hold — review needed"),
            RunOutcome.Cancelled => (NotifyLevel.Info, $"{_job.Name}: cancelled"),
            _ => (NotifyLevel.Info, $"{_job.Name}: {_run.Outcome}"),
        };
        var ev = new AppEvent { Level = level, Title = title, Message = _run.Summary, JobId = _job.Id, RunId = _run.RunId };
        await new Notifier(_config, _history).PublishAsync(ev, RunReport.Build(_run));
    }

    private async Task<FileLock> AcquireIoLockAsync(CancellationToken ct)
    {
        var l = FileLock.TryAcquire(_paths.GlobalLockFile);
        if (l != null) return l;
        SetPhase(RunPhase.Queued, "Waiting for another backup job to finish…");
        var deadline = DateTime.UtcNow.AddHours(12);
        while (true)
        {
            await Task.Delay(5000, ct);
            l = FileLock.TryAcquire(_paths.GlobalLockFile);
            if (l != null) return l;
            if (DateTime.UtcNow > deadline)
                throw new BackupException("Gave up after waiting 12 hours for another backup job to finish.");
            PushStatus(force: true);
        }
    }

    private async Task WatchForCancelAsync(CancellationTokenSource runCts, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (ControlFiles.IsCancelRequested(_paths, _job.Id))
                {
                    ControlFiles.ClearCancel(_paths, _job.Id);
                    runCts.Cancel();
                    return;
                }
                await Task.Delay(1500, stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void SetPhase(RunPhase phase, string text)
    {
        _live.Phase = phase;
        _live.PhaseText = text;
        _live.PhaseStartedUtc = DateTime.UtcNow;
        _live.Percent = null;
        _live.CurrentItem = null;
        _live.FilesDone = 0;
        _live.BytesDone = 0;
        PushStatus(force: true);
    }

    private void PushStatus(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && (now - _lastStatusPush).TotalMilliseconds < 700) return;
        _lastStatusPush = now;
        _live.UpdatedUtc = now;
        if (!PreviewOnly) _history.WriteLiveStatus(_live);
        _onStatus?.Invoke(_live);
    }

    private string DescribeScan()
    {
        var s = _run.Scan;
        if (!s.HasChanges) return "Backup is up to date — no differences.";
        var parts = new List<string>();
        if (s.NewFiles > 0) parts.Add($"{s.NewFiles:N0} new");
        if (s.ChangedFiles > 0) parts.Add($"{s.ChangedFiles:N0} updated");
        if (s.DeletedFiles > 0) parts.Add($"{s.DeletedFiles:N0} removed");
        return string.Join(", ", parts) + $" · {Format.Bytes(s.BytesToCopy)} to copy";
    }

    private string DescribeResult()
    {
        var s = _run.Scan;
        var parts = new List<string>();
        if (!s.HasChanges) parts.Add("Up to date");
        else
        {
            var bits = new List<string>();
            if (s.NewFiles > 0) bits.Add($"{s.NewFiles:N0} new");
            if (s.ChangedFiles > 0) bits.Add($"{s.ChangedFiles:N0} updated");
            if (s.DeletedFiles > 0) bits.Add($"{s.DeletedFiles:N0} removed");
            parts.Add(string.Join(", ", bits) + (s.BytesToCopy > 0 ? $" ({Format.Bytes(_run.Copy.BytesCopied > 0 ? _run.Copy.BytesCopied : s.BytesToCopy)} copied)" : ""));
        }
        if (_run.Versions.ItemsVersioned > 0) parts.Add(Plural(_run.Versions.ItemsVersioned, "old version") + " kept");
        if (_run.Verify.FilesChecked > 0)
            parts.Add(_run.Verify.Mismatches > 0 ? Plural(_run.Verify.Mismatches, "verification MISMATCH", "verification MISMATCHES") : Plural(_run.Verify.FilesChecked, "file") + " verified");
        if (_run.Copy.FilesFailed > 0) parts.Add($"{_run.Copy.FilesFailed:N0} failed");
        parts.Add(Format.Duration(DateTime.UtcNow - _run.StartedUtc));
        return string.Join(" · ", parts);
    }

    private static string Plural(long n, string one, string? many = null) => $"{n:N0} {(n == 1 ? one : many ?? one + "s")}";

    private static string Capitalize(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

public static class RunReport
{
    public static string Build(RunRecord r)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Job:          {r.JobName}");
        sb.AppendLine($"Result:       {r.Outcome}");
        sb.AppendLine($"Summary:      {r.Summary}");
        sb.AppendLine($"Machine:      {r.Machine}");
        sb.AppendLine($"Source:       {r.SourcePath}");
        sb.AppendLine($"Destination:  {r.DestinationPath}");
        sb.AppendLine($"Started:      {r.StartedUtc.ToLocalTime():g}   Duration: {Format.Duration(r.Duration)}");
        sb.AppendLine();
        sb.AppendLine($"New files:    {r.Scan.NewFiles:N0}   Updated: {r.Scan.ChangedFiles:N0}   Removed: {r.Scan.DeletedFiles:N0}");
        sb.AppendLine($"Copied:       {r.Copy.FilesCopied:N0} files, {Format.Bytes(r.Copy.BytesCopied)}   Failed: {r.Copy.FilesFailed:N0}");
        sb.AppendLine($"Versioned:    {r.Versions.ItemsVersioned:N0} items ({Format.Bytes(r.Versions.BytesVersioned)}) in snapshot {r.Versions.Snapshot ?? "—"}");
        sb.AppendLine($"Verified:     {r.Verify.FilesChecked:N0} files, mismatches: {r.Verify.Mismatches}");
        if (r.DestFreeBytes.HasValue) sb.AppendLine($"Dest. free:   {Format.Bytes(r.DestFreeBytes)} of {Format.Bytes(r.DestTotalBytes)}");
        if (r.Hold != null)
        {
            sb.AppendLine();
            sb.AppendLine("SAFETY HOLD: " + r.Hold.Reason);
            sb.AppendLine("Open Ready Data Backup to review the pending changes and approve or dismiss them.");
            foreach (var d in r.Hold.SampleDeletes.Take(15)) sb.AppendLine("  - " + d);
        }
        if (r.Errors.Count > 0) { sb.AppendLine(); sb.AppendLine("Errors:"); foreach (var e in r.Errors) sb.AppendLine("  • " + e); }
        if (r.Warnings.Count > 0) { sb.AppendLine(); sb.AppendLine("Warnings:"); foreach (var w in r.Warnings) sb.AppendLine("  • " + w); }
        if (r.CopyErrors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("File errors:");
            foreach (var e in r.CopyErrors.Take(20)) sb.AppendLine("  • " + e);
        }
        return sb.ToString();
    }
}
