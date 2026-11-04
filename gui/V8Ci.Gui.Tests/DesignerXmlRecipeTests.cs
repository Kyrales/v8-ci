using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class DesignerXmlRecipeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReopenedBuildBlocksStaleRecipeBeforeStartingDocker(bool previousEdt)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-stale-xml-recipe-").FullName;
        try
        {
            var project = ProjectCatalog.Resolve(root);
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: file\nprofiles: {file: {executor: {type: docker, image: '${CI_IMAGE}'}}}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "format: " + (previousEdt ? "EDT" : "DESIGNER") + "\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n");
            var recipe = new RecipeBuilder().Generate(project, new DockerBuildSettings { Repository = "xml-ci", RunnerVersion = "0.11.2", RequiresEdt = previousEdt });
            foreach (var (relative, text) in recipe)
            {
                var path = Path.Combine(root, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, text);
            }
            var json = Path.Combine(root, ".v8-ci/gui/docker.json"); Directory.CreateDirectory(Path.GetDirectoryName(json)!);
            await File.WriteAllTextAsync(json, "{\"version\":1,\"mode\":\"generated\",\"dockerContext\":\"fixture\",\"imageReference\":\"xml-ci:latest\",\"repository\":\"xml-ci\"}");
            // The first session has seen the old project; the second opens a changed local layer.
            _ = await DocumentSet.LoadAsync(project, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.local.yaml"), "format: " + (previousEdt ? "DESIGNER" : "EDT") + "\n");
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, "nonexistent-docker-must-not-run.exe");
            var pathDockerfile = Path.Combine(root, ".v8-ci/docker/Dockerfile");
            var saved = await File.ReadAllTextAsync(pathDockerfile);
            Assert.True(model.CanBuild);
            Assert.False(await model.BuildAsync(CancellationToken.None));
            Assert.Contains("обнов", model.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(registry.Records);
            Assert.Equal(saved, await File.ReadAllTextAsync(pathDockerfile));
            await model.GenerateAsync(CancellationToken.None);
            Assert.Null(model.Error);
            var regenerated = documents.Get(pathDockerfile).Draft;
            Assert.Equal(!previousEdt, regenerated.Contains("/opt/1C/1CE", StringComparison.Ordinal));
            Assert.Equal(saved, await File.ReadAllTextAsync(pathDockerfile)); // still a reviewed draft
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeneratedRecipeRequiresOnlySelectedComponents(bool edt)
    {
        var settings = new DockerBuildSettings { Repository = "xml-ci", RunnerVersion = "0.11.2", RequiresEdt = edt, EdtVersion = edt ? "2026.1.2" : "obsolete-invalid" };
        var files = new RecipeBuilder().Generate(ProjectCatalog.Resolve(Path.GetTempPath()), settings);
        AssertRecipe(files[".v8-ci/docker/Dockerfile"], edt);
        Assert.Equal(edt, files.ContainsKey(".v8-ci/docker/scripts/prune-edt-natives.sh"));
        Assert.Equal(edt, files[".v8-ci/docker/scripts/install.sh"].Contains("1ce-installer-cli", StringComparison.Ordinal));
        Assert.Equal(edt, files[".v8-ci/docker/.dockerignore"].Contains("edt.tar.gz", StringComparison.Ordinal));
        Assert.Equal(edt, files[".v8-ci/docker/build.env"].Contains("EDT_VERSION=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComponentRecipeRequiresOnlySelectedComponents(bool edt)
    {
        var settings = new DockerBuildSettings { Repository = "xml-ci", RequiresEdt = edt, EdtVersion = edt ? "2026.2.2" : "obsolete-invalid" };
        var files = new ComponentImageRecipe().Generate(settings, "fixture/platform:8.5.1.1522", edt ? "fixture/edt:2026.2.2" : "invalid unused reference");
        AssertRecipe(files["Dockerfile"], edt);
        Assert.Equal(edt, files["Dockerfile"].Contains("FROM fixture/edt", StringComparison.Ordinal));
        Assert.Contains("v8-runner", files["Dockerfile"]);
    }

    [Fact]
    public async Task XmlContextDoesNotReadOrCopyMissingEdtDistribution()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-xml-context-").FullName;
        string? prepared = null;
        try
        {
            foreach (var name in new[] { "platform.run", "v8-runner", "1Cv8.1CD" })
                await File.WriteAllTextAsync(Path.Combine(root, name), "fixture");
            var settings = new DockerBuildSettings { RequiresEdt = false, ContextDirectory = "context", PlatformDistribution = "platform.run", RunnerDistribution = "v8-runner", SeedPath = "1Cv8.1CD", EdtDistribution = "missing-edt.tar.gz" };
            prepared = await BuildContext.PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None);
            Assert.False(File.Exists(Path.Combine(prepared, "inputs", "edt.tar.gz")));
            Assert.True(File.Exists(Path.Combine(prepared, "inputs", "platform.run")));
            Assert.True(File.Exists(Path.Combine(prepared, "inputs", "1Cv8.1CD")));
        }
        finally
        {
            if (prepared is not null) await BuildContext.ClearPreparedAsync(prepared, new HashSet<string>(), CancellationToken.None);
            Directory.Delete(root, true);
        }
    }

    private static void AssertRecipe(string dockerfile, bool edt)
    {
        Assert.Equal(edt, dockerfile.Contains("/opt/1C/1CE", StringComparison.Ordinal));
        Assert.Equal(edt, dockerfile.Contains("edt.version=", StringComparison.Ordinal));
        Assert.Equal(edt, dockerfile.Contains("edt.tar.gz", StringComparison.Ordinal) || dockerfile.Contains("COPY --from=edt", StringComparison.Ordinal));
        Assert.Contains("xvfb", dockerfile); Assert.Contains("scrot", dockerfile);
        Assert.Contains("v8-ci", dockerfile); Assert.DoesNotContain("{{", dockerfile);
    }
}
