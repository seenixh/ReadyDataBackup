using System.Diagnostics;
using System.Text;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Robocopy;

public sealed class RobocopyProcessResult
{
    public int ExitCode { get; init; }
    public bool Cancelled { get; init; }
    public string StdOut { get; init; } = "";
    public TimeSpan Elapsed { get; init; }
}

/// <summary>
/// Runs robocopy with /UNILOG and tails the UTF-16 log while it runs. The log (not stdout) is parsed because
/// robocopy's console output uses the OEM code page and mangles non-ASCII file names.
/// </summary>
public static class RobocopyProcess
{
    public static async Task<RobocopyProcessResult> RunAsync(IReadOnlyList<string> args, string unicodeLogPath,
        Action<string> onLine, CancellationToken ct)
    {
        try { if (File.Exists(unicodeLogPath)) File.Delete(unicodeLogPath); } catch { /* robocopy overwrites anyway */ }
        Directory.CreateDirectory(Path.GetDirectoryName(unicodeLogPath)!);

        var psi = new ProcessStartInfo(RobocopyCommand.ExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        EngineLog.Info("Starting " + RobocopyCommand.ToDisplayString(args));
        var sw = Stopwatch.StartNew();
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start robocopy.exe");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var tail = new UnicodeLogTail(unicodeLogPath);
        var cancelled = false;

        try
        {
            while (!process.HasExited)
            {
                if (ct.IsCancellationRequested && !cancelled)
                {
                    cancelled = true;
                    EngineLog.Warn("Cancellation requested; stopping robocopy");
                    try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                }
                tail.Pump(onLine, final: false);
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(400), CancellationToken.None); }
                catch (TimeoutException) { }
            }
            await process.WaitForExitAsync(CancellationToken.None);
        }
        finally
        {
            tail.Pump(onLine, final: true);
        }

        var stdout = await stdoutTask;
        _ = await stderrTask;

        // If robocopy rejected the command line it never opens the log; surface its stdout instead.
        if (!tail.SawData && stdout.Length > 0)
            foreach (var line in stdout.Split('\n')) onLine(line.TrimEnd('\r'));

        EngineLog.Info($"robocopy exited with {process.ExitCode} after {sw.Elapsed}");
        return new RobocopyProcessResult
        {
            ExitCode = process.ExitCode,
            Cancelled = cancelled || ct.IsCancellationRequested,
            StdOut = stdout,
            Elapsed = sw.Elapsed,
        };
    }

    private sealed class UnicodeLogTail
    {
        private readonly string _path;
        private readonly Decoder _decoder = Encoding.Unicode.GetDecoder();
        private readonly StringBuilder _partial = new();
        private readonly byte[] _buffer = new byte[256 * 1024];
        private readonly char[] _chars = new char[256 * 1024];
        private long _position;

        public UnicodeLogTail(string path) => _path = path;

        public bool SawData { get; private set; }

        public void Pump(Action<string> onLine, bool final)
        {
            try
            {
                if (!File.Exists(_path)) return;
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < _position) return;
                fs.Seek(_position, SeekOrigin.Begin);
                int n;
                while ((n = fs.Read(_buffer, 0, _buffer.Length)) > 0)
                {
                    _position += n;
                    SawData = true;
                    var count = _decoder.GetChars(_buffer, 0, n, _chars, 0, flush: false);
                    for (var i = 0; i < count; i++)
                    {
                        var c = _chars[i];
                        if (c == '\n')
                        {
                            Emit(onLine);
                        }
                        else if (c != '﻿')
                        {
                            _partial.Append(c);
                        }
                    }
                }
            }
            catch (IOException)
            {
                // The log is briefly locked by robocopy; try again on the next pump.
            }
            if (final && _partial.Length > 0) Emit(onLine);
        }

        private void Emit(Action<string> onLine)
        {
            var line = _partial.ToString().TrimEnd('\r');
            _partial.Clear();
            onLine(line);
        }
    }
}
