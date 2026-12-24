using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMeter;

/// <summary>
/// Runs a service's own CLI once, hidden, in an empty private folder (so project files and hooks stay out of it), and
/// returns its output lines. Diagnostics are drained and discarded; nothing the CLI prints is written to disk here.
/// </summary>
internal static class CliProbe
{
    internal sealed record Result(IReadOnlyList<string> Lines, bool TimedOut, bool Failed);

    internal static string? Locate(string installed, string fileName)
    {
        if (File.Exists(installed)) return installed;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { var candidate = Path.Combine(dir.Trim(), fileName); if (File.Exists(candidate)) return candidate; } catch (ArgumentException) { }
        }
        return null;
    }

    internal static async Task<Result> RunAsync(string exe, IEnumerable<string> arguments, string? input, string folder, CancellationToken cancellationToken)
    {
        var work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexMeter", folder);
        Directory.CreateDirectory(work);
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var proc = new Process { StartInfo = info };
        proc.Start();
        var drain = Task.Run(async () => { try { while (await proc.StandardError.ReadLineAsync(timeout.Token) != null) { } } catch { } });
        var lines = new List<string>();
        bool timedOut = false;
        try
        {
            if (input != null) await proc.StandardInput.WriteLineAsync(input);
            proc.StandardInput.Close();
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync(timeout.Token)) != null) lines.Add(line);
            await proc.WaitForExitAsync(timeout.Token);
        }
        // What was printed before the timeout is still returned: a CLI may answer and then be slow to exit.
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { timedOut = true; }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            await drain;
        }
        return new Result(lines, timedOut, !timedOut && proc.HasExited && proc.ExitCode != 0);
    }
}
