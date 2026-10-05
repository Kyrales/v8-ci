using System.IO;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Tests;

public sealed class StartupCliTests
{
    [Fact]
    public async Task MissingCompanionHasActionableStartupDiagnosticWithoutProject()
    {
        var directory = Path.Combine(Path.GetTempPath(), "v8-ci-startup-" + Guid.NewGuid().ToString("N"));
        var result = await new StartupCliCheck().CheckAsync(directory, CancellationToken.None);
        Assert.False(result.CanRun);
        Assert.Contains("v8-ci.exe", Assert.Single(result.Diagnostics));
        Assert.False(Directory.Exists(directory));
    }
}
