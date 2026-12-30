using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Health;

public enum HealthLevel { Good, Info, Warning, Critical }

public sealed class DiskHealth
{
    [JsonPropertyName("number")] public int Number { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("serial")] public string? Serial { get; set; }
    [JsonPropertyName("mediaType")] public string? MediaType { get; set; }
    [JsonPropertyName("busType")] public string? BusType { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("health")] public string? Health { get; set; }
    [JsonPropertyName("operational")] public string? Operational { get; set; }
    [JsonPropertyName("temperature")] public int? Temperature { get; set; }
    [JsonPropertyName("temperatureMax")] public int? TemperatureMax { get; set; }
    [JsonPropertyName("powerOnHours")] public long? PowerOnHours { get; set; }
    [JsonPropertyName("wear")] public int? Wear { get; set; }
    [JsonPropertyName("readErrorsUncorrected")] public long? ReadErrorsUncorrected { get; set; }
    [JsonPropertyName("writeErrorsUncorrected")] public long? WriteErrorsUncorrected { get; set; }
    [JsonPropertyName("readErrorsTotal")] public long? ReadErrorsTotal { get; set; }
    [JsonPropertyName("writeErrorsTotal")] public long? WriteErrorsTotal { get; set; }
    [JsonPropertyName("startStopCycles")] public long? StartStopCycles { get; set; }
    [JsonPropertyName("loadUnloadCycles")] public long? LoadUnloadCycles { get; set; }
    [JsonPropertyName("reallocated")] public long? ReallocatedSectors { get; set; }
    [JsonPropertyName("pending")] public long? PendingSectors { get; set; }
    [JsonPropertyName("offlineUncorrectable")] public long? OfflineUncorrectable { get; set; }
    [JsonPropertyName("smartTemp")] public int? SmartTemperature { get; set; }
    [JsonPropertyName("letters")] public List<string> Letters { get; set; } = new();

    [JsonIgnore] public HealthLevel Level { get; set; }
    [JsonIgnore] public List<string> Issues { get; set; } = new();
    /// <summary>Short names of the problems in <see cref="Issues"/> (e.g. hot), so a turned-off warning can tell them apart.</summary>
    [JsonIgnore] public List<string> IssueKinds { get; set; } = new();
    [JsonIgnore] public int? EffectiveTemperature => Temperature is > 0 ? Temperature : SmartTemperature is > 0 ? SmartTemperature : null;
    [JsonIgnore] public bool HasSmartDetail => ReallocatedSectors.HasValue || PendingSectors.HasValue || PowerOnHours.HasValue || EffectiveTemperature.HasValue;
}

public sealed class VolumeHealth
{
    [JsonPropertyName("letter")] public string Letter { get; set; } = "";
    [JsonPropertyName("label")] public string? Label { get; set; }
    [JsonPropertyName("fs")] public string? FileSystem { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("free")] public long Free { get; set; }
    [JsonPropertyName("health")] public string? Health { get; set; }
    [JsonPropertyName("driveType")] public string? DriveType { get; set; }

    [JsonIgnore] public int? DiskNumber { get; set; }
    [JsonIgnore] public double FreePercent => Size > 0 ? Free * 100.0 / Size : 0;
    [JsonIgnore] public double UsedPercent => Size > 0 ? 100 - FreePercent : 0;
}

public sealed class DriveHealthReport
{
    [JsonPropertyName("disks")] public List<DiskHealth> Disks { get; set; } = new();
    [JsonPropertyName("volumes")] public List<VolumeHealth> Volumes { get; set; } = new();
    [JsonPropertyName("elevated")] public bool Elevated { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public string? Error { get; set; }

    public VolumeHealth? VolumeFor(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':') return null;
        return Volumes.FirstOrDefault(v => string.Equals(v.Letter, root[..1], StringComparison.OrdinalIgnoreCase));
    }

    public DiskHealth? DiskFor(string path)
    {
        var v = VolumeFor(path);
        return v?.DiskNumber is { } n ? Disks.FirstOrDefault(d => d.Number == n) : null;
    }
}

public static class DriveHealthService
{
    /// <summary>For screenshots/demo mode: when set, returned instead of querying the system.</summary>
    public static DriveHealthReport? Override { get; set; }

    public static async Task<DriveHealthReport> CollectAsync(MonitorSettings settings, CancellationToken ct = default)
    {
        DriveHealthReport report;
        if (Override != null)
        {
            report = HealthJson.CloneReport(Override);
        }
        else
        {
            try
            {
                var json = await RunPowerShellAsync(Script, TimeSpan.FromSeconds(90), ct);
                report = JsonSerializer.Deserialize<DriveHealthReport>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                         ?? new DriveHealthReport { Error = "No data returned." };
                foreach (var d in report.Disks) PrivacyMask.AddSerial(d.Serial);
            }
            catch (Exception ex)
            {
                EngineLog.Warn("Drive health collection failed: " + ex.Message);
                report = new DriveHealthReport { Error = ex.Message };
            }
        }
        report.CollectedUtc = DateTime.UtcNow;
        foreach (var d in report.Disks)
            foreach (var l in d.Letters)
                foreach (var v in report.Volumes.Where(v => string.Equals(v.Letter, l, StringComparison.OrdinalIgnoreCase)))
                    v.DiskNumber = d.Number;
        foreach (var d in report.Disks) Assess(d, settings);
        return report;
    }

    public static void Assess(DiskHealth d, MonitorSettings s)
    {
        d.Issues.Clear();
        d.IssueKinds.Clear();
        var level = HealthLevel.Good;
        void Raise(HealthLevel l, string kind, string msg) { d.Issues.Add(msg); d.IssueKinds.Add(kind); if (l > level) level = l; }

        if (!string.IsNullOrEmpty(d.Health) && !d.Health.Equals("Healthy", StringComparison.OrdinalIgnoreCase))
            Raise(HealthLevel.Critical, "status", $"Windows reports this disk as {d.Health}.");
        if (d.PendingSectors is > 0)
            Raise(HealthLevel.Critical, "pending", $"{d.PendingSectors} sectors are pending reallocation — the disk is struggling to read data.");
        if (d.OfflineUncorrectable is > 0)
            Raise(HealthLevel.Critical, "uncorrectable", $"{d.OfflineUncorrectable} uncorrectable sectors found.");
        if (d.ReallocatedSectors is > 0)
            Raise(d.ReallocatedSectors > 50 ? HealthLevel.Critical : HealthLevel.Warning, "reallocated", $"{d.ReallocatedSectors} reallocated sectors.");
        if (d.ReadErrorsUncorrected is > 0 || d.WriteErrorsUncorrected is > 0)
            Raise(HealthLevel.Warning, "errors", $"Uncorrected errors: {d.ReadErrorsUncorrected ?? 0} read, {d.WriteErrorsUncorrected ?? 0} write.");
        if (d.EffectiveTemperature is { } t && t >= s.DiskTemperatureWarnC)
            Raise(HealthLevel.Warning, "hot", $"Running hot: {t} °C (warning at {s.DiskTemperatureWarnC} °C).");
        if (d.Wear is >= 90)
            Raise(HealthLevel.Warning, "wear", $"SSD wear at {d.Wear}%.");
        if (!string.IsNullOrEmpty(d.Operational) && !d.Operational.Contains("OK", StringComparison.OrdinalIgnoreCase))
            Raise(HealthLevel.Warning, "operational", $"Operational status: {d.Operational}.");
        if (level == HealthLevel.Good && !d.HasSmartDetail)
        {
            d.Issues.Add("Detailed SMART data isn't available (common with USB enclosures or without admin rights).");
            level = HealthLevel.Info;
        }
        d.Level = level;
    }

    private static async Task<string> RunPowerShellAsync(string script, TimeSpan timeout, CancellationToken ct)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PowerShell.");
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(timeoutCts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("Drive health query timed out.");
        }
        var output = await outTask;
        var start = output.IndexOf('{');
        if (start < 0) throw new InvalidOperationException("Drive health query returned no data. " + (await errTask).Trim());
        return output[start..];
    }

    private const string Script = """
        $ErrorActionPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        $smart = @{}
        try {
          $dd = @(Get-CimInstance Win32_DiskDrive)
          $sd = @(Get-CimInstance -Namespace root\wmi -ClassName MSStorageDriver_ATAPISmartData -ErrorAction Stop)
          foreach ($s in $sd) {
            $match = $dd | Where-Object { $_.PNPDeviceID -and $s.InstanceName -like ($_.PNPDeviceID + '*') } | Select-Object -First 1
            if (-not $match) { continue }
            $v = $s.VendorSpecific
            $attrs = @{}
            for ($i = 2; $i + 11 -lt $v.Length; $i += 12) {
              $id = [int]$v[$i]
              if ($id -eq 0) { continue }
              $raw = [long]$v[$i+5] + ([long]$v[$i+6] -shl 8) + ([long]$v[$i+7] -shl 16) + ([long]$v[$i+8] -shl 24)
              $attrs["$id"] = $raw
            }
            $smart["$($match.Index)"] = $attrs
          }
        } catch {}
        $disks = @()
        foreach ($d in @(Get-PhysicalDisk)) {
          $r = $null
          try { $r = $d | Get-StorageReliabilityCounter -ErrorAction Stop } catch {}
          $num = [int]$d.DeviceId
          $letters = @(Get-Partition -DiskNumber $num -ErrorAction SilentlyContinue | Where-Object { $_.DriveLetter -and $_.DriveLetter -ne [char]0 } | ForEach-Object { [string]$_.DriveLetter })
          $a = $smart["$num"]
          $disks += [pscustomobject]@{
            number = $num
            name = [string]$d.FriendlyName
            serial = ([string]$d.SerialNumber).Trim()
            mediaType = [string]$d.MediaType
            busType = [string]$d.BusType
            size = [int64]$d.Size
            health = [string]$d.HealthStatus
            operational = ((@($d.OperationalStatus) | ForEach-Object { [string]$_ }) -join ', ')
            temperature = $(if ($r) { $r.Temperature } else { $null })
            temperatureMax = $(if ($r) { $r.TemperatureMax } else { $null })
            powerOnHours = $(if ($r) { $r.PowerOnHours } else { $null })
            wear = $(if ($r) { $r.Wear } else { $null })
            readErrorsUncorrected = $(if ($r) { $r.ReadErrorsUncorrected } else { $null })
            writeErrorsUncorrected = $(if ($r) { $r.WriteErrorsUncorrected } else { $null })
            readErrorsTotal = $(if ($r) { $r.ReadErrorsTotal } else { $null })
            writeErrorsTotal = $(if ($r) { $r.WriteErrorsTotal } else { $null })
            startStopCycles = $(if ($r) { $r.StartStopCycleCount } else { $null })
            loadUnloadCycles = $(if ($r) { $r.LoadUnloadCycleCount } else { $null })
            reallocated = $(if ($a -and $a.ContainsKey('5')) { $a['5'] } else { $null })
            pending = $(if ($a -and $a.ContainsKey('197')) { $a['197'] } else { $null })
            offlineUncorrectable = $(if ($a -and $a.ContainsKey('198')) { $a['198'] } else { $null })
            smartTemp = $(if ($a -and $a.ContainsKey('194')) { [int]($a['194'] -band 0xFF) } else { $null })
            letters = $letters
          }
        }
        $vols = @(Get-Volume | Where-Object { $_.DriveLetter } | ForEach-Object {
          [pscustomobject]@{ letter = [string]$_.DriveLetter; label = [string]$_.FileSystemLabel; fs = [string]$_.FileSystem; size = [int64]$_.Size; free = [int64]$_.SizeRemaining; health = [string]$_.HealthStatus; driveType = [string]$_.DriveType }
        })
        $elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        ConvertTo-Json -InputObject @{ disks = @($disks); volumes = @($vols); elevated = $elevated } -Depth 5 -Compress
        """;
}

internal static class HealthJson
{
    public static DriveHealthReport CloneReport(DriveHealthReport r) =>
        JsonSerializer.Deserialize<DriveHealthReport>(JsonSerializer.Serialize(r))!;
}
