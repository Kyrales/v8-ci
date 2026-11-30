using V8Ci.Gui.Servers;
namespace V8Ci.Gui.Tests;
public sealed class SonarScannerPreparationTests
{
    [Fact]
    public void RemovedRuntimeFieldIsNotMistakenForSameImageButEngineDefaultsAreEquivalent()
    {
        using var expected=System.Text.Json.JsonDocument.Parse("{\"Env\":[\"VERSION=new\"]}");
        using var stale=System.Text.Json.JsonDocument.Parse("{\"Env\":[\"VERSION=new\"],\"Healthcheck\":{\"Test\":[\"CMD\",\"old\"]}}");
        using var defaults=System.Text.Json.JsonDocument.Parse("{\"Env\":[\"VERSION=new\"],\"User\":\"\",\"Tty\":false,\"Volumes\":null,\"OnBuild\":[]}");
        Assert.False(RegistryImageMetadata.RuntimeMatches(expected.RootElement,stale.RootElement));
        Assert.True(RegistryImageMetadata.RuntimeMatches(expected.RootElement,defaults.RootElement));
    }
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
