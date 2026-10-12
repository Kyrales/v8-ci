using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Tests;

[Trait("Category", "Packaging")]
public sealed class PackagingTests
{
    private static string Output()
    {
        var path = Environment.GetEnvironmentVariable("V8CI_GUI_PUBLISH_DIR");
        Assert.True(!string.IsNullOrWhiteSpace(path), "Set V8CI_GUI_PUBLISH_DIR to a real publish output before running Packaging tests.");
        Assert.True(Directory.Exists(path), "Publish output does not exist.");
        return Path.GetFullPath(path!);
    }

    [Fact]
    public void PublishContainsSeparateGuiAndCli()
    {
        var output = Output();
        foreach (var name in new[] { "v8-ci_gui.exe", "v8-ci.exe", "manifest.json", "SHA256SUMS" })
            Assert.True(File.Exists(Path.Combine(output, name)), $"Missing {name}");
        var sums = File.ReadAllLines(Path.Combine(output, "SHA256SUMS"));
        Assert.Equal(3, sums.Length);
        Assert.Equal(new[] { "manifest.json", "v8-ci.exe", "v8-ci_gui.exe" },
            sums.Select(line => line.Split("  ", 2, StringSplitOptions.None).Last()).Order(StringComparer.Ordinal).ToArray());
        foreach (var line in sums)
        {
            var parts = line.Split("  ", 2, StringSplitOptions.None);
            Assert.Equal(2, parts.Length);
            Assert.Equal(Path.GetFileName(parts[1]), parts[1]);
            using var file = File.OpenRead(Path.Combine(output, parts[1]));
            Assert.Equal(parts[0], Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant());
        }
    }

    [Fact]
    public void ReleaseExcludesSecretsAndTestTools()
    {
        var output = Output();
        var names = Directory.GetFiles(output, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(output, path)).ToArray();
        Assert.DoesNotContain(names, name => name!.Contains("TestProcess", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Tests", StringComparison.OrdinalIgnoreCase) || name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        var allowed = new[] { "SHA256SUMS", "manifest.json", "v8-ci.exe", "v8-ci_gui.exe", "v8-ci.exe.sha256", "v8-ci_gui.exe.sha256" };
        Assert.All(names, name => Assert.Contains(name, allowed));
        foreach (var name in names.Where(name => name.EndsWith(".sha256", StringComparison.Ordinal)))
        {
            var binaryName = name[..^7];
            using var file = File.OpenRead(Path.Combine(output, binaryName));
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant();
            Assert.Equal($"{hash}  {binaryName}", File.ReadAllText(Path.Combine(output, name)).Trim());
        }
    }

    [Fact]
    public async Task PublishedCompanionPassesStartupContractWithoutProject()
    {
        var result = await new V8Ci.Gui.Execution.StartupCliCheck().CheckAsync(Output(), CancellationToken.None);
        Assert.True(result.CanRun, string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public async Task PublishedCliAndGuiShareCargoVersion()
    {
        var output = Output();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Cargo.toml"))) root = root.Parent;
        Assert.NotNull(root);
        var version = Regex.Match(File.ReadAllText(Path.Combine(root!.FullName, "Cargo.toml")),
            "(?ms)^\\[package\\]\\s*\\r?\\n(?:(?!^\\[).)*?^version\\s*=\\s*\"([^\"]+)\"").Groups[1].Value;
        using var process = new Process { StartInfo = new ProcessStartInfo(Path.Combine(output, "v8-ci.exe"))
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        process.StartInfo.ArgumentList.Add("--version");
        Assert.True(process.Start());
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        Assert.Equal(0, process.ExitCode);
        Assert.Equal($"v8-ci {version}", (await stdout).Trim());
        Assert.Equal("", (await stderr).Trim());
        Assert.Equal(version, FileVersionInfo.GetVersionInfo(Path.Combine(output, "v8-ci_gui.exe")).ProductVersion);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "manifest.json")));
        Assert.Equal(version, manifest.RootElement.GetProperty("version").GetString());
        Assert.True(manifest.RootElement.GetProperty("selfContained").GetBoolean());
    }
}
