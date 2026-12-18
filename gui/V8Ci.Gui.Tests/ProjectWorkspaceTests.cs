using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class ProjectWorkspaceTests
{
    [Fact]
    public async Task SharedConnectionEditsRootSettingsWhileProfilesStillInheritThem()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-project-shared-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, """
                version: 2
                default_profile: first
                infobase: {type: server, server: original}
                profiles: {first: {}, second: {}}
                pipelines: {}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "settings"), CancellationToken.None);
            Sta.Run(() =>
            {
                var view = new ConfigurationFormView { Section = "Проект", EnvironmentSettings = environment, Documents = documents };
                var variables = new ProjectFieldBinding(documents, environment);
                Assert.Equal("Server1C", variables.VariablesFor("server").First());
                Assert.Equal("ServerPasswordPG", variables.VariablesFor("dbms.password").First());
                Assert.DoesNotContain("ServerPasswordPG", variables.VariablesFor("server"));
                void Select(string label) => Descendants(view).OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == label)
                    .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                TextBox Server() => Descendants(view).OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box) == "Сервер 1С");

                Assert.Equal("first", view.EditingProfile);
                Select("Подключение проекта");
                Assert.Null(view.EditingProfile);
                var input = Server();
                var nextProfile = Descendants(view).OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == "Профиль second");
                input.Text = "updated";
                input.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
                    System.Windows.Input.Keyboard.PrimaryDevice, 0, input, null)
                    { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
                Assert.Null(view.EditingProfile);
                Assert.Equal("updated", documents.ReadYamlScalar(path, ["infobase", "server"]));
                Assert.Same(input, Server());
                Assert.Contains(nextProfile, Descendants(view));
                nextProfile.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal("second", view.EditingProfile);
                foreach (var profile in new[] { "first", "second" })
                {
                    Select("Профиль " + profile);
                    Assert.Equal("updated", Server().Text);
                    Assert.Null(new ConfigurationForm(documents, path, "orchestrator").ReadValue(["profiles", profile, "infobase"]));
                }
                Assert.Equal("first", documents.ReadYamlScalar(path, ["default_profile"]));
            });
        }
        finally { Directory.Delete(root, true); }
    }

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
                    AutomationProperties.GetName(control) == "Профиль server");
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
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                view.Background = (Brush)view.FindResource("SurfaceBrush");
                view.Foreground = (Brush)view.FindResource("TextBrush");
                view.FontFamily = new FontFamily("Segoe UI");
                view.FontSize = 13;
                var stars = Descendants(view).OfType<Run>().Where(run => run.Text.StartsWith("★")).ToArray();
                Assert.Equal(3, stars.Length);
                Assert.All(stars, star => Assert.Same(view.FindResource("AccentBrush"), star.Foreground));
                Assert.All(Descendants(view).OfType<ButtonBase>().Where(button =>
                    AutomationProperties.GetName(button) is "Показать пароль" or "Выбрать переменную"),
                    button => Assert.IsType<System.Windows.Shapes.Path>(button.Content));
                if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
                {
                    foreach (var width in new[] { 840, 1120, 1920 })
                    {
                        view.Measure(new(width, double.PositiveInfinity));
                        view.Arrange(new(0, 0, width, view.DesiredSize.Height));
                        view.UpdateLayout();
                        foreach (var scale in new[] { 1d, 1.25, 1.5 })
                            RunDesignReviewTests.Capture(view, output, $"project-{width}", width, scale);
                    }
                }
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
