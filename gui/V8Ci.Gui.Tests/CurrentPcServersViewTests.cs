using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class CurrentPcServersViewTests
{
    [Fact]
    public async Task CurrentPcIsFirstInitialTargetAndCardHasNoRemoteActions()
    {
        var root = Directory.CreateTempSubdirectory("current-pc-card-").FullName;
        try
        {
            await Sta.RunAsync(async () =>
            {
                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "settings"));
                try
                {
                    var view = new ServersView { DataContext = shell };
                    view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    var choices = (ComboBox)view.FindName("ServerList");
                    Assert.Equal("Текущий ПК", ((ServerTargetChoice)choices.Items[0]).Name);
                    Assert.Null(((ServerTargetChoice)choices.SelectedItem).Profile);
                    await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: []}\n");
                    Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root), default));
                    await view.ShowLocalCardAsync(default, new(new("desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", new string('a',64)), "fixture-engine", "29.1.1"));
                    var texts = Walk((DependencyObject)view.FindName("ContentPanel")).OfType<TextBlock>().Select(item => item.Text).ToArray();
                    Assert.Contains("v8-ci", texts); Assert.Contains("Docker", texts); Assert.Contains("Рабочий CI-образ", texts);
                    Assert.DoesNotContain(texts, text => text.Contains("GitLab") || text.Contains("Пути на сервере"));
                    var buttons = Walk(view).OfType<Button>().Select(item => item.Content?.ToString()).ToArray();
                    Assert.Contains("Образы", buttons); Assert.Contains("Обновить CI-образ", buttons);
                    Assert.DoesNotContain("Настроить SSH", buttons); Assert.DoesNotContain("Обновить Docker", buttons);
                    Assert.False(shell.IsServerConnected);
                    await view.ShowLocalImageBuildAsync(default);
                    var composition = Walk(view).OfType<ImageCompositionView>().Single();
                    Assert.DoesNotContain(Walk(composition).OfType<TextBlock>(), item => item.Text == "На сервере");
                    Assert.Contains(Walk(view).OfType<Button>(), item => Equals(item.Content, "Проверить состав"));
                    Assert.DoesNotContain(shell.Documents!.Documents, document => document.Role == V8Ci.Gui.Configuration.DocumentRole.DockerPreferences);
                }
                finally { shell.DisposeOperations(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }
    internal static IEnumerable<DependencyObject> Walk(DependencyObject value)
    {
        yield return value;
        foreach (var child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>())
            foreach (var nested in Walk(child)) yield return nested;
    }
}
