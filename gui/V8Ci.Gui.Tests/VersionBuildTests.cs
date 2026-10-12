using System.Diagnostics;
using System.IO;
using System.Security;

namespace V8Ci.Gui.Tests;

public sealed class VersionBuildTests
{
    [Theory]
    [InlineData("01.2.3", false)]
    [InlineData("1.02.3", false)]
    [InlineData("1.2.03", false)]
    [InlineData("1.2.3-01", false)]
    [InlineData("1.2.3-rc.01", false)]
    [InlineData("1.2.3-", false)]
    [InlineData("1.2.3+", false)]
    [InlineData("0.1.14", true)]
    [InlineData("1.2.3-0", true)]
    [InlineData("1.2.3-rc.1+build.9", true)]
    public async Task UnifiedVersionValidationUsesSemVer(string version, bool valid)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-gui-version-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Cargo.toml"))) directory = directory.Parent;
            Assert.NotNull(directory);
            var props = Path.Combine(directory.FullName, "gui", "Directory.Build.props");
            var manifest = Path.Combine(root, "Cargo.toml");
            File.WriteAllText(manifest, $"[package]\nversion = \"{version}\"\n");
            var probe = Path.Combine(root, "probe.proj");
            File.WriteAllText(probe, $"<Project><Import Project=\"{SecurityElement.Escape(props)}\"/></Project>");
            using var process = Process.Start(new ProcessStartInfo("dotnet")
            {
                ArgumentList = { "msbuild", probe, "/t:ValidateUnifiedVersion", $"/p:CargoManifestPath={manifest}", "/nologo" },
                WorkingDirectory = Path.GetDirectoryName(props)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException("version validation timed out");
            }
            var outputs = await Task.WhenAll(stdout, stderr);
            Assert.True((process.ExitCode == 0) == valid, $"version={version}, exit={process.ExitCode}: {outputs[0]} {outputs[1]}");
        }
        finally { Directory.Delete(root, true); }
    }
}
