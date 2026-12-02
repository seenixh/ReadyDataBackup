using System.ComponentModel;
using System.Diagnostics;

namespace ReadyDataBackup.Companion;

/// <summary>
/// The administrator part, run as a second, elevated copy of the app (<c>--apply request result</c>): creates or removes
/// the shares and tells the backup server. The account password goes straight from here to the server; the normal
/// (non-administrator) app never sees it.
/// </summary>
public static class ElevatedHelper
{
    /// <summary>Runs the request elevated (one UAC prompt) and waits for it. Throws OperationCanceledException if UAC was declined.</summary>
    public static async Task<ApplyResult> RunAsync(ApplyRequest request)
    {
        if (Elevation.IsElevated) return await ApplyAsync(request);

        var dir = Path.Combine(Path.GetTempPath(), "ReadyDataBackupCompanion");
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid().ToString("N");
        var reqFile = Path.Combine(dir, id + ".request.json");
        var resFile = Path.Combine(dir, id + ".result.json");
        Json.Write(reqFile, request);
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                ArgumentList = { "--apply", reqFile, resFile },
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            Process? p;
            try { p = Process.Start(psi); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new OperationCanceledException("Administrator approval was declined."); }
            if (p == null) throw new InvalidOperationException("Could not start the administrator step.");
            using (p) await p.WaitForExitAsync();
            return Json.Read<ApplyResult>(resFile) ?? new ApplyResult { Errors = { "The administrator step ended without a result (see companion.log)." } };
        }
        finally
        {
            try { File.Delete(reqFile); File.Delete(resFile); } catch { }
        }
    }

    /// <summary>Entry point of <c>--apply</c>.</summary>
    public static async Task<int> MainAsync(string requestFile, string resultFile)
    {
        ApplyResult result;
        try
        {
            var request = Json.Read<ApplyRequest>(requestFile) ?? throw new InvalidOperationException("The request could not be read.");
            result = await ApplyAsync(request);
        }
        catch (Exception ex)
        {
            Log.Write("Administrator step failed: " + ex);
            result = new ApplyResult { Errors = { ex.Message } };
        }
        try { Json.Write(resultFile, result); } catch (Exception ex) { Log.Write("Could not write the result: " + ex.Message); }
        return result.Ok ? 0 : 1;
    }

    public static async Task<ApplyResult> ApplyAsync(ApplyRequest request)
    {
        var result = new ApplyResult();
        if (!Elevation.IsElevated)
        {
            result.Errors.Add("This step needs administrator rights.");
            return result;
        }
        CompanionPaths.EnsurePrivateDir();
        Log.Write($"Administrator step: {request.Action}");
        switch (request.Action)
        {
            case "add": await AddAsync(request, result); break;
            case "remove": await RemoveAsync(request, result); break;
            case "repair": await RepairAsync(request, result); break;
            case "cleanup": await CleanupAsync(result); break;
            default: result.Errors.Add("Unknown action " + request.Action); break;
        }
        result.Ok = result.Errors.Count == 0;
        return result;
    }

    private static ServerClient Client() =>
        ServerClient.For(Pairing.Load() ?? throw new InvalidOperationException("This PC is not connected to a backup server yet."));

    private static async Task AddAsync(ApplyRequest request, ApplyResult result)
    {
        using var client = Client();
        var password = Sharing.EnsureAccount();
        Sharing.EnsureFirewall(request.ServerAddresses);
        var list = ShareList.Load();
        list.FirewallAddresses = request.ServerAddresses;

        foreach (var spec in request.Adds)
        {
            var path = Path.GetFullPath(spec.Path).TrimEnd('\\');
            if (path.Length == 2 && path[1] == ':') path += "\\";
            if (Sharing.CannotShare(path) is { } why) { result.Errors.Add(why); continue; }
            if (!Directory.Exists(path)) { result.Errors.Add($"{path} was not found."); continue; }

            var record = list.Shares.FirstOrDefault(s => string.Equals(s.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            var isNew = record == null;
            var oldFiles = record?.Files.ToList() ?? [];
            // Files added to a folder that already has some files: both lists. A whole folder replaces a file list.
            var files = spec.Files.Count == 0 || (record != null && record.Files.Count == 0)
                ? new List<string>()
                : oldFiles.Concat(spec.Files).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            record ??= new ShareRecord { ShareName = Sharing.NewShareName(), Path = path, CreatedUtc = DateTime.UtcNow, Name = spec.Name };

            try
            {
                Sharing.CreateShare(record.ShareName, path, $"Ready Data Backup: {spec.Name}");
                if (oldFiles.Count > 0 && files.Count == 0) Sharing.RevokeRead(path, oldFiles); // the whole folder replaces the per-file grants
                foreach (var p in Sharing.GrantRead(path, files)) result.Messages.Add(p);

                var response = await client.AddItemAsync(new ItemRequest
                {
                    Name = string.IsNullOrWhiteSpace(spec.Name) ? record.Name : spec.Name,
                    LocalPath = path,
                    Files = files,
                    ShareName = record.ShareName,
                    UserName = Sharing.QualifiedAccount,
                    Password = password,
                });
                record.JobId = response.Item.JobId;
                record.Files = files;
                if (!string.IsNullOrWhiteSpace(spec.Name)) record.Name = spec.Name;
                if (isNew) list.Shares.Add(record);
                list.Save();
                result.Messages.Add(response.Created ? $"{record.Name} is now backed up to {response.Item.DestinationPath}." : $"{record.Name} updated.");
            }
            catch (Exception ex)
            {
                Log.Write($"Adding {path} failed: {ex}");
                result.Errors.Add($"{spec.Name}: {ex.Message}");
                if (ex is ServerException { Status: 0 }) result.ServerUnreachable = true;
                if (isNew)
                {
                    // Nothing half-done: the server doesn't know about it, so don't leave the folder shared.
                    Sharing.DeleteShare(record.ShareName);
                    Sharing.RevokeRead(path, files);
                }
            }
        }
    }

    private static async Task RemoveAsync(ApplyRequest request, ApplyResult result)
    {
        var list = ShareList.Load();
        var record = list.Shares.FirstOrDefault(s => (request.JobId != null && s.JobId == request.JobId) ||
                                                     (request.ShareName != null && string.Equals(s.ShareName, request.ShareName, StringComparison.OrdinalIgnoreCase)));
        if (request.JobId != null)
        {
            try
            {
                using var client = Client();
                await client.RemoveItemAsync(request.JobId);
            }
            catch (ServerException ex) when (ex.Status == 404) { /* already gone on the server */ }
            catch (Exception ex) when (request.Force)
            {
                result.Messages.Add("The backup server was not told: " + ex.Message);
            }
            catch (Exception ex)
            {
                result.Errors.Add(ex.Message);
                if (ex is ServerException { Status: 0 }) result.ServerUnreachable = true;
                return;
            }
        }
        if (record == null)
        {
            result.Messages.Add("Removed from the backup server. (This PC had no share for it.)");
            return;
        }
        Sharing.DeleteShare(record.ShareName);
        Sharing.RevokeRead(record.Path, record.Files);
        list.Shares.Remove(record);
        list.Save();
        result.Messages.Add($"{record.Name} is no longer shared or backed up. Earlier backups stay on the backup server.");
    }

    /// <summary>New password for the account, shares and permissions re-applied, and the server told again.</summary>
    private static async Task RepairAsync(ApplyRequest request, ApplyResult result)
    {
        var password = Sharing.EnsureAccount(newPassword: request.Force);
        Sharing.EnsureFirewall(request.ServerAddresses);
        var list = ShareList.Load();
        list.FirewallAddresses = request.ServerAddresses;
        using var client = Client();
        foreach (var record in list.Shares.ToList())
        {
            try
            {
                if (!Directory.Exists(record.Path)) { result.Errors.Add($"{record.Path} no longer exists. Remove {record.Name}."); continue; }
                Sharing.CreateShare(record.ShareName, record.Path, $"Ready Data Backup: {record.Name}");
                foreach (var p in Sharing.GrantRead(record.Path, record.Files)) result.Messages.Add(p);
                var response = await client.AddItemAsync(new ItemRequest
                {
                    Name = record.Name, LocalPath = record.Path, Files = record.Files, ShareName = record.ShareName,
                    UserName = Sharing.QualifiedAccount, Password = password,
                });
                record.JobId = response.Item.JobId;
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{record.Name}: {ex.Message}");
                if (ex is ServerException { Status: 0 }) { result.ServerUnreachable = true; break; }
            }
        }
        list.Save();
        if (result.Errors.Count == 0) result.Messages.Add($"Sharing repaired for {list.Shares.Count} item(s).");
    }

    /// <summary>Uninstall: stop sharing everything, remove the account and the firewall rule, tell the server (best effort).</summary>
    private static async Task CleanupAsync(ApplyResult result)
    {
        var list = ShareList.Load();
        ServerClient? client = null;
        try { if (Pairing.Load() is { } p) client = ServerClient.For(p); } catch { }
        foreach (var record in list.Shares)
        {
            if (client != null && record.JobId != null)
            {
                try { await client.RemoveItemAsync(record.JobId).WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (Exception ex) { result.Messages.Add($"The server was not told about {record.Name}: {ex.Message}"); }
            }
            Sharing.DeleteShare(record.ShareName);
            Sharing.RevokeRead(record.Path, record.Files);
        }
        client?.Dispose();
        Sharing.RemoveFirewall();
        Sharing.DeleteAccount();
        try { Directory.Delete(CompanionPaths.Root, recursive: true); } catch (Exception ex) { Log.Write("Could not delete the data folder: " + ex.Message); }
        result.Messages.Add("Ready Data Backup Companion removed its shares, account and firewall rule.");
    }
}
