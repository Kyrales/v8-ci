using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    private static async Task<(string? Branch, string? Commit)> CaptureGitAsync(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var branch = await GitBranch.ReadAsync(directory);
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var process = new Process { StartInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "rev-parse", "--verify", "HEAD^{commit}" }
        } };
        foreach (var key in process.StartInfo.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            process.StartInfo.Environment.Remove(key);
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var commit = (await output).Trim(); await errors;
            return (branch, process.ExitCode == 0 && Regex.IsMatch(commit, @"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z") ? commit : null);
        }
        catch (Exception error) when (error is Win32Exception or IOException or OperationCanceledException or InvalidOperationException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception failure) when (failure is InvalidOperationException or Win32Exception) { }
            ct.ThrowIfCancellationRequested();
            return (branch, null);
        }
    }
}
