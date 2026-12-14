using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class ProjectWorkspaceTests
{
    [Fact]
    public async Task ProfileSelectionUsesSeparateDefaultActionAndOnlyRevealsOnePassword()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8ci-project-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: file\nprofiles:\n  file: {infobase: {type: file}}\n  server:\n    infobase: {type: server, server: '${Server1C}', password: '${IB_PASSWORD}', dbms: {kind: postgresql, password: '${DB_PASSWORD}'}}\n    executor: {type: docker, env: [ONEC_HASP_SERVER]}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "outside"), CancellationToken.None);
            workspace.Set("Server1C", EnvValueKind.Value, "test-server");
            workspace.Set("IB_PASSWORD", EnvValueKind.SecretReference, "first-secret");
            workspace.Set("DB_PASSWORD", EnvValueKind.SecretReference, "second-secret");
            var original = documents.Get(documents.ConfigurationPath).Draft;
            Sta.Run(() =>
            {
                var view = new ConfigurationFormView { Section = "Проект", EnvironmentSettings = workspace, Documents = documents };
                var server = Descendants(view).OfType<Button>().Single(control =>
                    control.Content is StackPanel content && content.Children.OfType<TextBlock>().Any(label => label.Text == "server"));
                server.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(original, documents.Get(documents.ConfigurationPath).Draft);
                Assert.Equal("test-server", Descendants(view).OfType<TextBox>()
                    .Single(control => AutomationProperties.GetName(control) == "Сервер 1С").Text);
                Assert.DoesNotContain(Descendants(view).OfType<TextBox>(), control =>
                    control.Visibility == Visibility.Visible && control.Text.EndsWith("-secret"));
                var reveals = Descendants(view).OfType<ToggleButton>()
                    .Where(control => AutomationProperties.GetName(control) == "Показать пароль").ToArray();
                Assert.Equal(2, reveals.Length);
                reveals[0].IsChecked = true;
                reveals[1].IsChecked = true;
                Assert.False(reveals[0].IsChecked);
                Assert.Single(Descendants(view).OfType<TextBox>(), control =>
                    control.Visibility == Visibility.Visible && control.Text == "second-secret");
                var makeDefault = Descendants(view).OfType<Button>().Single(control => Equals(control.Content, "Сделать по умолчанию"));
                makeDefault.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal("server", documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]));
                var model = new ProjectFieldBinding(documents, workspace);
                model.Bind("server", "password", "ONEC_HASP_SERVER");
                workspace.Set("ONEC_HASP_SERVER", EnvValueKind.Value, "hasp-secret");
                view.EnvironmentSettings = null;
                view.EnvironmentSettings = workspace;
                Assert.Contains(Descendants(view).OfType<TextBox>(), control => control.IsReadOnly && control.Text == "Скрыто");
                Assert.DoesNotContain(Descendants(view).OfType<TextBox>(), control => control.Text == "hasp-secret");
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
