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
        var commit = await QueryGitAsync(directory, ["rev-parse", "--verify", "HEAD^{commit}"], ct);
        return (branch, commit is not null && Regex.IsMatch(commit, @"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z") ? commit : null);
    }

    private static async Task<string?> CaptureAllureOriginAsync(string directory, CancellationToken ct)
    {
        var value = await QueryGitAsync(directory, ["config", "--get-all", "remote.origin.url"], ct);
        if (value is null || value.Length > 4096 || value.Any(char.IsControl)) return null;
        if (!value.Contains("://", StringComparison.Ordinal))
            return Regex.IsMatch(value, @"\A[A-Za-z0-9_-]+@[A-Za-z0-9.-]+:[/A-Za-z0-9_.-]+\z") ? value : null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https" or "ssh") ||
            url.Query.Length != 0 || url.Fragment.Length != 0 ||
            (url.UserInfo.Length != 0 && (url.Scheme != "ssh" || !Regex.IsMatch(url.UserInfo, @"\A[A-Za-z0-9_-]+\z"))))
            return null;
        return value;
    }

    private static async Task<string?> QueryGitAsync(string directory, string[] arguments, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var process = new Process { StartInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        foreach (var key in process.StartInfo.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            process.StartInfo.Environment.Remove(key);
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var result = (await output).Trim(); await errors;
            return process.ExitCode == 0 ? result : null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or OperationCanceledException or InvalidOperationException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception failure) when (failure is InvalidOperationException or Win32Exception) { }
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
