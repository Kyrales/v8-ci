using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class OfflineRecipeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineFinalRecipeUsesVerifiedLocalSystemImageAndOnlyExistingInputs(bool edt)
    {
        var settings=new DockerBuildSettings{Repository="v8-ci-remote",RequiresEdt=edt,OnecVersion="8.5.4.2072",EdtVersion="2026.2.2",RunnerVersion="0.11.3"};
        var files=new RecipeBuilder().GenerateRemoteOffline(settings);
        var recipe=files[".v8-ci/docker/Dockerfile"];
        Assert.StartsWith("ARG V8_CI_SYSTEM_IMAGE\nFROM ${V8_CI_SYSTEM_IMAGE}\n",recipe);
        foreach(var forbidden in new[]{"apt-get","http://","https://","git clone","scrot-builder","microsoft-fonts","cargo","# syntax="})
            Assert.DoesNotContain(forbidden,recipe);
        Assert.Contains("COPY inputs/v8-runner",recipe);
        Assert.Contains("COPY v8-ci",recipe);
        Assert.Contains("8.5.4.2072",recipe);
        Assert.Equal(edt,recipe.Contains("edt.tar.gz"));
        Assert.Contains("/tmp/platform.run --mode unattended",files[".v8-ci/docker/scripts/install.sh"]);
    }

    [Fact]
    public void NormalRecipeRetainsNetworkPreparationAndDoesNotRequireOfflineArguments()
    {
        var files=new RecipeBuilder().GenerateRemote(new(){Repository="v8-ci-remote",RunnerVersion="0.11.3"});
        Assert.Contains("apt-get update",files[".v8-ci/docker/Dockerfile"]);
        Assert.DoesNotContain("V8_CI_SYSTEM_IMAGE",files[".v8-ci/docker/Dockerfile"]);
    }
}
