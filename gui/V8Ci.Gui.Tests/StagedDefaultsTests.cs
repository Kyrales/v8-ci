using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class StagedDefaultsTests
{
    [Fact]
    public void InvalidLimitsDoNotCreateAnyDirectories()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-staged-invalid-" + Guid.NewGuid());
        var proposed = StagedPolicyDefaults.Create(new("project", "C:\\project"), new(), root, [Environment.ProcessPath!]);
        Assert.Throws<ArgumentException>(() => StagedPolicyDefaults.PrepareDirectories(proposed with { MaxHandoffFiles = 0 }));
        Assert.False(System.IO.Directory.Exists(root));
        Assert.Throws<ArgumentException>(() => StagedPolicyDefaults.PrepareDirectories(proposed with { DurableLockRoot = "relative" }));
        Assert.False(System.IO.Directory.Exists(root));
    }

    [Fact]
    public void RunnerDiscoveryHonorsExplicitSelectionAndDoesNotExecuteIt()
    {
        var selected = StagedPolicyDefaults.FindTools(Environment.ProcessPath!, new Dictionary<string, string> { ["V8_CI_RUNNER"] = Environment.ProcessPath! });
        Assert.Contains(Environment.ProcessPath!, selected);
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-tool-discovery-" + Guid.NewGuid());
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var runner = System.IO.Path.Combine(root, "v8-runner.exe"); System.IO.File.WriteAllText(runner, "not executable");
            Assert.Contains(runner, StagedPolicyDefaults.FindTools(Environment.ProcessPath!, new Dictionary<string, string> { ["PATH"] = root }));
        }
        finally { System.IO.Directory.Delete(root, true); }
    }
    [Fact]
    public void DefaultsAreProjectScopedWithoutCreatingDirectoriesOrGrantingTrust()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-staged-defaults-" + Guid.NewGuid());
        var first = StagedPolicyDefaults.Create(new ProjectIdentity("first", "C:\\first"), new(), root, []);
        var second = StagedPolicyDefaults.Create(new ProjectIdentity("second", "C:\\second"), new(), root, []);
        Assert.NotEqual(first.ManagedStateRoots["default"], second.ManagedStateRoots["default"]);
        Assert.StartsWith(root, first.DurableLockRoot);
        Assert.False(System.IO.Directory.Exists(root));
        Assert.NotEmpty(first.RunnerInstanceId);
    }

    [Fact]
    public void ExistingExplicitSettingsArePreserved()
    {
        var settings = new ContinuationPolicySettings { ManagedStateRoots = new() { ["remote"] = "C:\\state" }, CiExportRoots = ["C:\\export"],
            DurableLockRoot = "C:\\locks", RunnerInstanceId = "existing", ToolPaths = ["C:\\runner.exe"], ProcessLease = "30s" };
        var proposed = StagedPolicyDefaults.Create(new("project", "C:\\project"), settings, "C:\\gui", ["C:\\cli.exe"]);
        Assert.Equal(settings.ManagedStateRoots, proposed.ManagedStateRoots);
        Assert.Equal(settings.CiExportRoots, proposed.CiExportRoots);
        Assert.Equal(settings.ToolPaths, proposed.ToolPaths);
        Assert.Equal("existing", proposed.RunnerInstanceId);
        Assert.Equal("30s", proposed.ProcessLease);
    }
}
