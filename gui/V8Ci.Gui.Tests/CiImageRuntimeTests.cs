using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class CiImageRuntimeTests
{
    [Fact]
    public async Task EmbeddedRuntimeStagesPortableLinuxBinaryAndNeverOverwrites()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-runtime-").FullName;
        try
        {
            await CiImageRuntime.StageAsync(root, CancellationToken.None);
            var binary = await File.ReadAllBytesAsync(Path.Combine(root, "v8-ci"));
            Assert.True(binary.Length > 64);
            Assert.Equal(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1 }, binary[..6]);
            Assert.Equal(62, binary[18]);
            await Assert.ThrowsAsync<IOException>(() => CiImageRuntime.StageAsync(root, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void BothBuiltinRecipesContainSameCompleteRuntime()
    {
        var settings = new DockerBuildSettings { Repository = "project-ci", RunnerVersion = "0.11.2" };
        var generated = new RecipeBuilder().Generate(new ProjectIdentity("fixture", Path.GetTempPath()), settings);
        var components = new ComponentImageRecipe().Generate(settings, "platform:1", "edt:1");
        foreach (var recipe in new[] { generated[".v8-ci/docker/Dockerfile"], components["Dockerfile"] })
        {
            Assert.Contains("COPY v8-ci /usr/local/bin/v8-ci", recipe);
            Assert.Contains("/usr/local/bin/v8-ci --version", recipe);
            Assert.Contains("/usr/local/bin/v8-ci --help", recipe);
            Assert.Contains("v8-ci.runtime=\"embedded-musl\"", recipe);
            Assert.DoesNotContain("policy.yaml", recipe);
        }
        Assert.Contains("!v8-ci", generated[".v8-ci/docker/.dockerignore"]);
        Assert.Contains("!v8-ci", components[".dockerignore"]);
    }
}
