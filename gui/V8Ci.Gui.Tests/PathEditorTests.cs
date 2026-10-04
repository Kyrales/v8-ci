using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class PathEditorTests
{
    [Fact]
    public async Task SelectionUsesExternalDocumentOwnerAndPreservesAbsoluteMode()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-path-picker-" + Guid.NewGuid());
        var external = Path.Combine(root, "external");
        var repository = Path.Combine(root, "repo");
        Directory.CreateDirectory(external); Directory.CreateDirectory(repository);
        try
        {
            var config = Path.Combine(repository, "v8ci.yaml");
            var runner = Path.Combine(external, "v8project.yaml");
            await File.WriteAllTextAsync(config, "version: 2\nproject: ../external/v8project.yaml\n");
            await File.WriteAllTextAsync(runner, "workPath: old\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(repository), CancellationToken.None);
            var form = new ConfigurationForm(documents, runner, "runner");
            var selected = Path.Combine(external, "Новая папка", "work");
            PathEditor.ApplySelection(form, ["workPath"], selected);
            Assert.Equal(Path.Combine("Новая папка", "work"), form.ReadValue(["workPath"])!.GetValue<string>());
            Assert.Equal(selected, FieldValidation.ResolvePath(runner, form.ReadValue(["workPath"])!.GetValue<string>()));
            form.SetValue(["workPath"], JsonValue.Create(Path.Combine(external, "old")));
            PathEditor.ApplySelection(form, ["workPath"], selected);
            Assert.Equal(selected, form.ReadValue(["workPath"])!.GetValue<string>());
            Assert.Contains("../external/v8project.yaml", documents.Get(config).Draft);
        }
        finally { Directory.Delete(root, true); }
    }
}
