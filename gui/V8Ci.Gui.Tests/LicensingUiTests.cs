using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class LicensingUiTests
{
    [Fact]
    public void LicensingControlPreservesOtherVariablesAndOpensNamedEditor()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-license-ui-" + Guid.NewGuid()); Directory.CreateDirectory(root);
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: ci\nprofiles:\n  ci:\n    executor: {type: docker, image: test:local, env: [OTHER]}\n    infobase: {type: file}\npipelines: {}\n");
                File.WriteAllText(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Базы и профили" };
                var checkbox = Elements(view).OfType<CheckBox>().Single(control => Equals(control.Content, "Использовать сервер лицензирования 1С"));
                checkbox.IsChecked = true;
                var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
                Assert.Equal("[\"OTHER\",\"ONEC_HASP_SERVER\"]", form.ReadValue(["profiles", "ci", "executor", "env"])!.ToJsonString(new() { WriteIndented = false }));
                checkbox.IsChecked = false;
                Assert.Equal("OTHER", form.ReadValue(["profiles", "ci", "executor", "env"])![0]!.ToString());
                Assert.Single((System.Text.Json.Nodes.JsonArray)form.ReadValue(["profiles", "ci", "executor", "env"])!);
                string? requested = null;
                view.EnvironmentRequested += (_, _) => requested = view.RequestedEnvironmentVariable;
                Elements(view).OfType<Button>().Single(control => Equals(control.Content, "Сервер лицензирования 1С…")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal("ONEC_HASP_SERVER", requested);
                var workspace = EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "storage"), CancellationToken.None).GetAwaiter().GetResult();
                var editor = new EnvironmentEditorViewModel(workspace, documents) { PreferredVariable = "ONEC_HASP_SERVER" };
                Assert.Equal("ONEC_HASP_SERVER", editor.Rows[0].Name);
                Assert.Equal("Сервер лицензирования 1С", editor.Rows[0].Purpose);
                Assert.Contains(editor.Rows, row => row.Name == "OTHER");
                Assert.Null(workspace.ReadValue("ONEC_HASP_SERVER"));
            }
            finally { Directory.Delete(root, true); }
        });
    }

    private static IEnumerable<DependencyObject> Elements(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var item in Elements(child)) yield return item;
    }
}
