using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class RecipeVersionValidationTests
{
    [Theory]
    [InlineData("0.12.0")]
    [InlineData("0.12.0-rc.1")]
    [InlineData("1.0.0+build.7")]
    public void GeneratedRecipePreservesSelectedComponentVersions(string runner)
    {
        var settings = new DockerBuildSettings { Repository = "version-check", EdtVersion = "2026.2.2", RunnerVersion = runner };
        var files = new RecipeBuilder().Generate(ProjectCatalog.Resolve(Path.GetTempPath()), settings);

        Assert.Contains("EDT_VERSION=2026.2.2", files[".v8-ci/docker/build.env"]);
        Assert.Contains("V8_RUNNER_VERSION=" + runner, files[".v8-ci/docker/build.env"]);
    }

    [Theory]
    [InlineData("2026.2.2\nRUN touch /tmp/injected", "0.12.0")]
    [InlineData("$(touch /tmp/injected)", "0.12.0")]
    [InlineData("2026.2.2", "0.12.0; touch /tmp/injected")]
    [InlineData("2026.2.2", "$(touch /tmp/injected)")]
    [InlineData("2026.2.2", "0.12.0\nRUN touch /tmp/injected")]
    public void GeneratedRecipeRejectsInjectedComponentVersions(string edt, string runner)
    {
        var settings = new DockerBuildSettings { Repository = "version-check", EdtVersion = edt, RunnerVersion = runner };

        Assert.Throws<InvalidOperationException>(() => new RecipeBuilder().Generate(ProjectCatalog.Resolve(Path.GetTempPath()), settings));
    }
}
