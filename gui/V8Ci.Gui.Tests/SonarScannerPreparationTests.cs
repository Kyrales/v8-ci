using V8Ci.Gui.Servers;
namespace V8Ci.Gui.Tests;
public sealed class SonarScannerPreparationTests
{
    [Fact]
    public void WorkerInstallsSeparateImageBeforeSuccessUnderItsOwnStage()
    {
        var script=ServerImageBuild.ScannerWorkerScript(null);
        Assert.Contains("stage=sonar-scanner",script);
        Assert.Contains("python3",script);
        Assert.Contains("scanner.json",script);
        var python=ServerImageBuild.ScannerWorkerSource;
        Assert.Contains("LOCK_EX",python);
        Assert.Contains("'--platform', 'linux/amd64'",python);
        Assert.Contains("Уже подготовлен",python);
        Assert.Contains("RootFS",python);
    }
}
