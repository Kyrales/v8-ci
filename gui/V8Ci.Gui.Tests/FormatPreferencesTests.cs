using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class FormatPreferencesTests
{
    [Fact]
    public async Task RelinkingParametersInSameSessionRestoresExplicitFormat()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-relinked-format-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            var runner = Path.Combine(root, "v8project.yaml");
            var old = Path.Combine(root, "old.json");
            await File.WriteAllTextAsync(config, "version: 2\nproject: v8project.yaml\n");
            await File.WriteAllTextAsync(runner, "workPath: work\ntests:\n  va:\n    params_path: old.json\n");
            await File.WriteAllTextAsync(old, "{\"custom\":true}");
            await File.WriteAllTextAsync(Path.Combine(root, "next.json"), "{\"custom\":false}");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences"));
            documents.SetTestSettingsFormat(old, "vanessa");
            documents.SetYamlValue(runner, ["tests", "va", "params_path"], "next.json");
            Assert.True(await documents.RefreshRunnerReferencesAsync(CancellationToken.None));
            Assert.DoesNotContain(documents.Documents, d => d.Path == old);
            documents.SetYamlValue(runner, ["tests", "va", "params_path"], "old.json");
            Assert.True(await documents.RefreshRunnerReferencesAsync(CancellationToken.None));
            Assert.Equal("vanessa", documents.GetFormat(documents.Get(old)));
            Assert.False(documents.Get(old).IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExplicitFormatSurvivesReopenAndIsScopedToProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-format-preferences-" + Guid.NewGuid());
        var project = Path.Combine(root, "project"); var other = Path.Combine(root, "other");
        Directory.CreateDirectory(project); Directory.CreateDirectory(other);
        try
        {
            var preferences = Path.Combine(root, "preferences");
            var parameters = Path.Combine(root, "params.json");
            await File.WriteAllTextAsync(parameters, "{\"custom\":\"secret-canary\"}");
            var config = Path.Combine(project, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\n");
            var identity = ProjectCatalog.Resolve(project);
            var documents = await DocumentSet.LoadAsync(identity, config, CancellationToken.None, preferencesRoot: preferences);
            await documents.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None);
            documents.SetTestSettingsFormat(parameters, "vanessa-runner");
            var reload = await DocumentSet.LoadAsync(identity, config, CancellationToken.None, preferencesRoot: preferences);
            var reloaded = await reload.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None);
            Assert.Equal("vanessa-runner", reload.GetFormat(reloaded));
            Assert.False(reloaded.IsDirty);
            var otherConfig = Path.Combine(other, "v8ci.yaml"); await File.WriteAllTextAsync(otherConfig, "version: 2\n");
            var second = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(other), otherConfig, CancellationToken.None, preferencesRoot: preferences);
            var secondDocument = await second.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None);
            Assert.Null(second.GetFormat(secondDocument));
            Assert.DoesNotContain("secret-canary", string.Join("\n", Directory.GetFiles(preferences, "*.json", SearchOption.AllDirectories).Select(File.ReadAllText)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CorruptPreferenceIsPreservedWhenUserSelectsFormatAgain()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-corrupt-format-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var document = Path.Combine(root, "params.json");
            var store = new FormatPreferences(new string('a', 64), root);
            store.Save(document, "vanessa");
            var path = Directory.GetFiles(root, "*.json", SearchOption.AllDirectories).Single();
            File.WriteAllText(path, "{ broken canary");
            Assert.NotNull(store.Read(document).Diagnostic);
            store.Save(document, "vanessa-runner");
            Assert.Equal("vanessa-runner", store.Read(document).Format);
            Assert.Equal("{ broken canary", File.ReadAllText(Directory.GetFiles(root, "*.corrupt-*", SearchOption.AllDirectories).Single()));
        }
        finally { Directory.Delete(root, true); }
    }
}
