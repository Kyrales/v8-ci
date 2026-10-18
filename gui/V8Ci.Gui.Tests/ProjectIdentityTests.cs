using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Tests;

public sealed class ProjectIdentityTests
{
    [Fact]
    public void AliasesResolveToOneProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-gui-identity-" + Guid.NewGuid());
        var repo = Directory.CreateDirectory(Path.Combine(root, "repository")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        var alias = Path.Combine(root, "alias");
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/c", "mklink", "/J", alias, repo },
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(10000), "junction creation timed out");
            Assert.True(process.ExitCode == 0, $"junction scenario unavailable: {stdout} {stderr}");
            var catalog = new ProjectCatalog(Path.Combine(root, "projects.json"));
            var normal = catalog.Open(repo);
            Assert.Equal(normal.Id, catalog.Open(alias).Id);
            Assert.Equal(normal.Id, catalog.Open(repo.ToUpperInvariant()).Id);
            Assert.NotEqual(normal.Id, catalog.Open(other).Id);
            Assert.Equal(2, catalog.Projects.Count);
            Assert.Equal(normal.RepositoryPath, catalog.Open(alias).RepositoryPath);
        }
        finally
        {
            if (Directory.Exists(alias)) Directory.Delete(alias);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void CorruptRecentProjectsPreserveFileAndShowReadableError()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-gui-recents-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "projects.json");
            const string text = "{invalid-content-canary";
            File.WriteAllText(path, text);
            var catalog = new ProjectCatalog(path);
            Assert.Empty(catalog.Projects);
            Assert.NotNull(catalog.LoadDiagnostic);
            Assert.DoesNotContain("invalid-content-canary", catalog.LoadDiagnostic);
            Assert.Equal(text, File.ReadAllText(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ForgetRemovesOnlyCatalogEntryAndKeepsRepository()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-catalog-forget-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var catalog = new ProjectCatalog(Path.Combine(root, "projects.json"));
            var repository = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var project = catalog.Open(repository);
            Assert.True(catalog.Forget(project));
            Assert.Empty(catalog.Projects);
            Assert.True(Directory.Exists(repository));
            var reloaded = new ProjectCatalog(Path.Combine(root, "projects.json"));
            Assert.Empty(reloaded.Projects);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void TitleUsesUnifiedCargoVersion()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Cargo.toml")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var cargo = File.ReadAllText(Path.Combine(directory.FullName, "Cargo.toml"));
        var package = Regex.Match(cargo, @"(?ms)^\[package\]\s*\r?\n(?<body>.*?)(?=^\[|\z)").Groups["body"].Value;
        var expected = Regex.Match(package, "(?m)^version\\s*=\\s*\"([^\"]+)\"").Groups[1].Value;
        var assembly = typeof(ShellViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(expected, assembly);
        var shell = new ShellViewModel(operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
        Assert.Equal($"v8-ci {expected}", shell.WindowTitle);
        Assert.Equal("v8-ci", shell.BrandTitle);
    }
}
