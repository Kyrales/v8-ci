using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RunnerSourceRequirementsTests
{
    [Fact]
    public async Task BuildFormHidesEdtInputsAndSnapshotIgnoresTheirSavedValues()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-source-form-").FullName;
        try
        {
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("components.edtImage", "missing/edt:invalid");
            settings.Set("edtVersion", "invalid"); settings.Set("distributions.edt", "missing.tar.gz");
            var edt = false;
            var form = new DockerBuildForm(settings, () => true, text => text, () => { }, () => edt);
            Assert.DoesNotContain(form.ComponentFields, field => field.Key.Contains("edt", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(form.Inputs, field => field.Key == "distributions.edt");
            Assert.DoesNotContain(form.PrimaryVersions, field => field.Key == "edtVersion");
            var snapshot = form.Snapshot("desktop-linux", "components");
            Assert.False(snapshot.RequiresEdt);
            Assert.Empty(snapshot.ComponentEdtImage); Assert.Empty(snapshot.EdtDistribution); Assert.Empty(snapshot.EdtVersion);
            edt = true; form.RefreshSourceRequirements();
            Assert.Contains(form.ComponentFields, field => field.Key == "components.edtImage");
            Assert.Equal("missing/edt:invalid", form.Snapshot("desktop-linux", "components").ComponentEdtImage);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("", false)]
    [InlineData("format: DESIGNER\n", false)]
    [InlineData("format: EDT\n", true)]
    [InlineData("format: DESIGNER\ntools: {client_mcp: {extension: {name: bridge, source: {path: bridge, format: EDT}}}}\n", true)]
    [InlineData("format: DESIGNER\ntools: {client_mcp: {extension: {name: bridge, artifact: {path: bridge.cfe}}}}\n", false)]
    public async Task DeterminesRequiredComponentsFromEffectiveSources(string header, bool requiresEdt)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-source-requirements-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nproject: config/project.yaml\n");
            Directory.CreateDirectory(Path.Combine(root, "config"));
            await File.WriteAllTextAsync(Path.Combine(root, "config/project.yaml"), header + "source-set: [{name: main, type: CONFIGURATION, path: ../src/cf}]\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var result = RunnerSourceRequirements.Read(documents);
            Assert.Equal(requiresEdt, result.RequiresEdt);
            Assert.Equal(Path.Combine(root, "src", "cf"), result.ConfigurationPath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LocalLayerReplacesSourcesAndChangingDraftRecomputesRequirements()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-source-overlay-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: old}]\n");
            var local = Path.Combine(root, "v8project.local.yaml");
            await File.WriteAllTextAsync(local, "format: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.False(RunnerSourceRequirements.Read(documents).RequiresEdt);
            Assert.Equal(Path.Combine(root, "src", "cf"), RunnerSourceRequirements.Read(documents).ConfigurationPath);
            documents.Get(local).Draft = "format: EDT\n";
            Assert.True(RunnerSourceRequirements.Read(documents).RequiresEdt);
            Assert.Equal(Path.Combine(root, "old"), RunnerSourceRequirements.Read(documents).ConfigurationPath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("format: INVALID\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n")]
    [InlineData("format: null\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n")]
    [InlineData("source-set: []\n")]
    [InlineData("source-set: [{name: a, type: CONFIGURATION, path: a}, {name: b, type: CONFIGURATION, path: b}]\n")]
    public async Task RejectsUnknownOrAmbiguousSources(string yaml)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-invalid-source-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), yaml);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.Throws<InvalidOperationException>(() => RunnerSourceRequirements.Read(documents));
        }
        finally { Directory.Delete(root, true); }
    }
}
