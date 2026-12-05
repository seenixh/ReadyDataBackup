using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace ReadyDataBackup.Core.Updates;

// Shared by the app (with its web dashboard) and the companion, which compiles this file in directly: it depends on
// nothing else in ReadyDataBackup.Core.

/// <summary>Where the project lives.</summary>
public static class ProjectLinks
{
    public const string RepositoryUrl = "https://github.com/seenixh/ReadyDataBackup";
    public const string ReleasesUrl = RepositoryUrl + "/releases";
    public const string IssuesUrl = RepositoryUrl + "/issues";
    public const string LatestReleaseApi = "https://api.github.com/repos/seenixh/ReadyDataBackup/releases/latest";

    /// <summary>
    /// Installer file names in a release, each with a .sha256 next to it. ReadyDataBackup-Setup-1.2.3.exe installs
    /// either app (/ROLE=server or /ROLE=companion; before 1.1 it was the server's own installer).
    /// ReadyDataBackupCompanion-Setup-1.2.3.exe is the companion's own, smaller installer, which companions before 1.1
    /// look for.
    /// </summary>
    public const string AppInstallerPrefix = "ReadyDataBackup-Setup-";
    public const string CompanionInstallerPrefix = "ReadyDataBackupCompanion-Setup-";
}

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Sha256);

public sealed record ReleaseInfo(Version Version, string Tag, string Name, string PageUrl, DateTimeOffset? PublishedUtc, IReadOnlyList<ReleaseAsset> Assets)
{
    public string VersionText => GitHubUpdates.Format(Version);

    /// <summary>The installer whose name starts with <paramref name="prefix"/> (e.g. ReadyDataBackup-Setup-).</summary>
    public ReleaseAsset? Installer(string prefix) => Assets.FirstOrDefault(a =>
        a.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    public ReleaseAsset? ChecksumFor(ReleaseAsset installer) =>
        Assets.FirstOrDefault(a => a.Name.Equals(installer.Name + ".sha256", StringComparison.OrdinalIgnoreCase));
}

public enum UpdateCheckOutcome { UpToDate, UpdateAvailable, NoReleases, Failed }

public sealed record UpdateCheckResult(UpdateCheckOutcome Outcome, ReleaseInfo? Release = null, string? Error = null);

/// <summary>
/// Checks GitHub Releases for a newer version, downloads its installer and verifies it against the SHA-256 checksum
/// published next to it (and GitHub's own digest of the file, when it reports one). The check is an anonymous
/// request to the public GitHub API: nothing about this PC or its backups is sent.
/// </summary>
public sealed class GitHubUpdates
{
    private readonly HttpClient _http;

    /// <param name="installerPrefixes">The installers that can update this product, in order of preference.</param>
    public GitHubUpdates(string product, string currentVersion, params string[] installerPrefixes)
    {
        if (installerPrefixes.Length == 0) throw new ArgumentException("Name at least one installer.", nameof(installerPrefixes));
        CurrentVersion = currentVersion;
        InstallerPrefixes = installerPrefixes;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"{product}-Updater/{Format(ParseVersion(currentVersion) ?? new Version(0, 0))}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public string CurrentVersion { get; }
    public IReadOnlyList<string> InstallerPrefixes { get; }

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.GetAsync(ProjectLinks.LatestReleaseApi, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return new(UpdateCheckOutcome.NoReleases);
            if (!response.IsSuccessStatusCode)
                return new(UpdateCheckOutcome.Failed, Error: $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            var release = Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (release == null) return new(UpdateCheckOutcome.Failed, Error: "GitHub's answer didn't name a version.");
            return IsNewer(release.Version, CurrentVersion)
                ? new(UpdateCheckOutcome.UpdateAvailable, release)
                : new(UpdateCheckOutcome.UpToDate, release);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return new(UpdateCheckOutcome.Failed, Error: "Couldn't reach GitHub. Check the internet connection and try again.");
        }
    }

    /// <summary>The first of this product's installers that <paramref name="release"/> has.</summary>
    public ReleaseAsset? InstallerIn(ReleaseInfo release) =>
        InstallerPrefixes.Select(release.Installer).FirstOrDefault(a => a != null);

    /// <summary>
    /// Downloads this product's installer from <paramref name="release"/> into %TEMP%\ReadyDataBackup-Update and
    /// verifies it. Returns the path of the verified file; throws with a readable message otherwise.
    /// </summary>
    public async Task<string> DownloadInstallerAsync(ReleaseInfo release, IProgress<double>? progress, CancellationToken ct = default)
    {
        var asset = InstallerIn(release)
                    ?? throw new InvalidOperationException($"Version {release.VersionText} has no installer to download. Get it from {release.PageUrl}");
        var checksum = release.ChecksumFor(asset);
        if (checksum == null && asset.Sha256 == null)
            throw new InvalidOperationException($"Version {release.VersionText} has no checksum for its installer, so it can't be verified. Get it from {release.PageUrl}");

        var folder = Path.Combine(Path.GetTempPath(), "ReadyDataBackup-Update");
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder, "*.exe"))
            try { File.Delete(old); } catch { /* in use: an installer still running */ }
        var path = Path.Combine(folder, Path.GetFileName(asset.Name));

        using (var response = await _http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? asset.Size;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
            }
        }

        try
        {
            if (asset.Size > 0 && new FileInfo(path).Length != asset.Size)
                throw new InvalidOperationException("The download was incomplete. Try again.");
            string actual;
            await using (var file = File.OpenRead(path)) actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            if (checksum != null)
            {
                var expected = ParseSha256(await _http.GetStringAsync(checksum.DownloadUrl, ct));
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The downloaded installer didn't match its published checksum, so it wasn't run.");
            }
            if (asset.Sha256 != null && !string.Equals(asset.Sha256, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The downloaded installer didn't match the checksum GitHub reports for it, so it wasn't run.");
        }
        catch
        {
            try { File.Delete(path); } catch { }
            throw;
        }
        return path;
    }

    /// <summary>
    /// Starts a downloaded installer silently (no wizard and no progress window; only Windows' administrator prompt)
    /// and writes its log next to it (<see cref="SetupLogPath"/>). Returns null if the administrator prompt was
    /// declined.
    /// </summary>
    public static Process? StartInstaller(string path, string extraArguments = "")
    {
        var log = SetupLogPath(path);
        try
        {
            return Process.Start(new ProcessStartInfo(path, $"/VERYSILENT /SP- /SUPPRESSMSGBOXES /NORESTART /LOG=\"{log}\" {extraArguments}".Trim())
            {
                UseShellExecute = true,
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return null; // ERROR_CANCELLED: "No" at the UAC prompt
        }
    }

    public static string SetupLogPath(string installerPath) => Path.ChangeExtension(installerPath, ".log");

    /// <summary>What an Inno Setup exit code means, for a message when an update didn't install.</summary>
    public static string DescribeSetupExit(int code) => code switch
    {
        0 => "Setup finished.",
        2 or 5 => "Setup was cancelled.",
        7 => "Setup stopped before installing (for example because a backup was running). Nothing was changed.",
        _ => $"Setup stopped with code {code}.",
    };

    /// <summary>
    /// <see cref="DescribeSetupExit"/>, plus the reason Setup gave when it stopped before installing (code 7), read from
    /// its log.
    /// </summary>
    public static string DescribeSetupExit(int code, string installerPath)
    {
        var text = DescribeSetupExit(code);
        if (code is not (7 or 8)) return text;
        try
        {
            var reason = SetupStopReason(File.ReadAllLines(SetupLogPath(installerPath)));
            return reason == null ? text : $"Setup stopped before installing, so nothing was changed. {reason}";
        }
        catch (IOException) { return text; }
        catch (UnauthorizedAccessException) { return text; }
    }

    /// <summary>
    /// The message after "PrepareToInstall failed:" in an Inno Setup log (it may go on over several lines, which
    /// have no time stamp), joined into one line; null if there is none.
    /// </summary>
    public static string? SetupStopReason(IEnumerable<string> logLines)
    {
        const string marker = "PrepareToInstall failed:";
        List<string>? parts = null;
        foreach (var line in logLines)
        {
            if (LogTimeStamp.IsMatch(line))
            {
                if (parts != null) break;
                var at = line.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0) parts = [line[(at + marker.Length)..].Trim()];
            }
            else if (parts != null && line.Trim().Length > 0)
            {
                parts.Add(line.Trim());
            }
        }
        var text = parts == null ? null : string.Join(" ", parts.Where(p => p.Length > 0));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // ---- Parsing (public for tests) --------------------------------------------------------------------

    /// <summary>The start of an Inno Setup log line: "2026-12-05 10:11:12.345".</summary>
    private static readonly System.Text.RegularExpressions.Regex LogTimeStamp =
        new(@"^﻿?\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = Str(root, "tag_name");
        var version = ParseVersion(tag);
        if (version == null) return null;
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in list.EnumerateArray())
            {
                var name = Str(a, "name");
                var url = Str(a, "browser_download_url");
                if (string.IsNullOrEmpty(name) || !IsGitHubUrl(url)) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                var digest = Str(a, "digest");
                var sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? ParseSha256(digest[7..]) : null;
                assets.Add(new ReleaseAsset(name, url!, size, sha));
            }
        }
        var page = Str(root, "html_url");
        DateTimeOffset? published = root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var d) ? d : null;
        return new ReleaseInfo(version, tag!, Str(root, "name") ?? tag!, IsGitHubUrl(page) ? page! : ProjectLinks.ReleasesUrl, published, assets);
    }

    /// <summary>"v1.2.3", "1.2", "1.2.3-beta" → 1.2.3.0 style versions; null if there's no number.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().TrimStart('v', 'V');
        var end = t.IndexOfAny(['-', '+', ' ']);
        if (end >= 0) t = t[..end];
        if (!Version.TryParse(t.Contains('.') ? t : t + ".0", out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
    }

    public static bool IsNewer(Version candidate, string current) =>
        ParseVersion(current) is not { } now || ParseVersion(candidate.ToString())! > now;

    /// <summary>1.2.0.0 → "1.2.0"; 1.2.3.4 → "1.2.3.4".</summary>
    public static string Format(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    /// <summary>The first 64-character hex string in a .sha256 file ("hash  file.exe" or just the hash).</summary>
    public static string? ParseSha256(string? text)
    {
        if (text == null) return null;
        foreach (var part in text.Split([' ', '\t', '\r', '\n', '*'], StringSplitOptions.RemoveEmptyEntries))
            if (part.Length == 64 && part.All(Uri.IsHexDigit)) return part.ToLowerInvariant();
        return null;
    }

    private static bool IsGitHubUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        (u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
         u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
