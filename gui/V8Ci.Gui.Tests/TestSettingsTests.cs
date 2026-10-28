using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class TestSettingsTests
{
    [Fact]
    public async Task RecognizedParametersIgnoreObsoleteFormatPreference()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-va-format-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            var parameters = Path.Combine(root, "VAParams.json");
            await File.WriteAllTextAsync(config, "version: 2\n");
            await File.WriteAllTextAsync(parameters, "{\"Version\":\"1.2.041.1\",\"КаталогФич\":\"secret-canary\"}");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences"));
            var document = await documents.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None);
            documents.SetTestSettingsFormat(parameters, "vanessa-runner");
            Assert.Equal("vanessa", documents.GetFormat(document));
            Assert.DoesNotContain(FieldValidation.ValidateDetailed(documents), e => e.DocumentPath == parameters);
            var reopened = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences"));
            var reopenedDocument = await reopened.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None);
            Assert.Equal("vanessa", reopened.GetFormat(reopenedDocument));
            Assert.DoesNotContain(FieldValidation.ValidateDetailed(reopened), e => e.DocumentPath == parameters);
            Assert.False(document.IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CleanOldParametersAreRemovedAndConfigAliasIsRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-test-links-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); var runner = Path.Combine(root, "v8project.yaml");
            var old = Path.Combine(root, "old.json"); var next = Path.Combine(root, "next.json");
            await File.WriteAllTextAsync(config, "version: 2\nproject: v8project.yaml\n");
            await File.WriteAllTextAsync(runner, "workPath: work\ntests:\n  va:\n    params_path: old.json\n");
            await File.WriteAllTextAsync(old, "{\"Version\":\"1.2.041.1\"}");
            await File.WriteAllTextAsync(next, "{\"Version\":\"1.2.041.1\"}");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences"));
            documents.SetYamlValue(runner, ["tests", "va", "params_path"], "next.json");
            Assert.True(await documents.RefreshRunnerReferencesAsync(CancellationToken.None));
            Assert.DoesNotContain(documents.Documents, d => d.Path == old);
            Assert.Equal(DocumentRole.TestSettings, documents.Get(next).Role);
            documents.SetYamlValue(runner, ["tests", "va", "params_path"], "v8ci.yaml");
            await documents.RefreshRunnerReferencesAsync(CancellationToken.None);
            Assert.NotEmpty(documents.ReferenceDiagnostics);
            Assert.Equal(DocumentRole.Orchestrator, documents.Get(config).Role);
            documents.SetDraft(runner, documents.Get(runner).OriginalText);
            documents.SetYamlValue(config, ["project"], "v8ci.yaml");
            Assert.False(await documents.RefreshRunnerReferencesAsync(CancellationToken.None));
            Assert.NotEmpty(documents.ReferenceDiagnostics);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LinkedParametersUseRunnerOwnerAndDirtyOldFileBlocksReplacement()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-test-settings-" + Guid.NewGuid());
        var repository = Path.Combine(root, "repo"); var external = Path.Combine(root, "runner");
        Directory.CreateDirectory(repository); Directory.CreateDirectory(external);
        try
        {
            var runner = Path.Combine(external, "v8project.yaml");
            var parameters = Path.Combine(external, "params.json");
            await File.WriteAllTextAsync(Path.Combine(repository, "v8ci.yaml"), "version: 2\nproject: ../runner/v8project.yaml\n");
            await File.WriteAllTextAsync(runner, "workPath: work\ntests:\n  va:\n    params_path: params.json\n");
            await File.WriteAllTextAsync(parameters, "{\"Version\":\"1.2.041.1\",\"custom\":true}");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(repository), CancellationToken.None);
            Assert.Equal(DocumentRole.TestSettings, documents.Get(parameters).Role);
            Assert.Equal("vanessa", documents.GetFormat(documents.Get(parameters)));
            documents.SetDraft(parameters, "{\"Version\":\"1.2.041.1\",\"custom\":false}");
            documents.SetYamlValue(runner, ["tests", "va", "params_path"], "new.json");
            Assert.False(await documents.RefreshRunnerReferencesAsync(CancellationToken.None));
            Assert.NotEmpty(documents.ReferenceDiagnostics);
            Assert.Contains(documents.Documents, d => d.Path == parameters && d.IsDirty);
            var save = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(save.Success);
            Assert.Contains("\"custom\":false", await File.ReadAllTextAsync(parameters));
            Assert.Contains("new.json", await File.ReadAllTextAsync(runner));
            Assert.DoesNotContain(documents.Documents, d => d.Path == parameters);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UnknownJsonRequiresExplicitFormatAndDoesNotRewriteTypes()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-test-format-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
            var parameters = Path.Combine(root, "settings.json");
            await File.WriteAllTextAsync(parameters, "{\"custom\":false}");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences"));
            var document = await documents.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None);
            Assert.Null(documents.GetFormat(document));
            Assert.Contains(FieldValidation.ValidateDetailed(documents), e => e.DocumentPath == parameters);
            documents.SetTestSettingsFormat(parameters, "vanessa-runner");
            Assert.Equal("vanessa-runner", documents.GetFormat(document));
            Assert.False(document.IsDirty);
            Assert.Equal("{\"custom\":false}", document.Draft);
            Assert.Throws<ArgumentException>(() => documents.SetTestSettingsFormat(parameters, "arbitrary"));
        }
        finally { Directory.Delete(root, true); }
    }
}
