using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace V8Ci.Gui.Projects;

public static class GitBranch
{
    public static async Task<string?> ReadAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var process = new Process { StartInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "symbolic-ref", "--quiet", "--short", "HEAD" }
        } };
        foreach (var key in process.StartInfo.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            process.StartInfo.Environment.Remove(key);
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var name = (await output).Trim(); await errors;
            return process.ExitCode == 0 && name.Length > 0 ? name : null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or OperationCanceledException or InvalidOperationException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception failure) when (failure is InvalidOperationException or Win32Exception) { }
            return null;
        }
    }
}
