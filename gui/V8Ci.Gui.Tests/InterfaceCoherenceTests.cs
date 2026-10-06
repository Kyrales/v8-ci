using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class InterfaceCoherenceTests
{
    [Fact]
    public void PolicyIsNotAnOrdinaryNavigationSection()
    {
        using var registry = new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-nav-" + Guid.NewGuid()));
        var model = new ShellViewModel(operations: registry);
        Assert.DoesNotContain("Политика хоста", model.Sections);
        Assert.Contains("История", model.Sections);
        model.DisposeOperations();
    }

    [Fact]
    public void DockerSettingsDoNotOfferExecutionButtons()
    {
        Sta.Run(() =>
        {
            var view = new DockerView(); view.Measure(new Size(1000, 2000)); view.Arrange(new Rect(0, 0, 1000, 2000)); view.UpdateLayout();
            Assert.DoesNotContain(All(view).OfType<DockerOperationView>(), _ => true);
        });
    }

    [Fact]
    public void LocalRunHidesPreparationButSelectedDockerOperationRemainsVisible()
    {
        Sta.Run(() =>
        {
            var view = new RunView { DataContext = new { IsDocker = false, IsHistoryMode = false, IsActive = false } };
            var window = new Window { Content = view, DataContext = new { IsDockerOperationSelected = false } };
            view.Measure(new Size(1000, 2000)); view.Arrange(new Rect(0, 0, 1000, 2000)); view.UpdateLayout();
            var preparation = (Expander)view.FindName("DockerPreparation");
            Assert.Equal(Visibility.Collapsed, preparation.Visibility);
            view.DataContext = new { IsDocker = false, IsHistoryMode = false, IsActive = true };
            window.DataContext = new { IsDockerOperationSelected = true };
            view.UpdateLayout();
            Assert.Equal(Visibility.Visible, preparation.Visibility);
            window.DataContext = new { IsDockerOperationSelected = true, IsRecoveredDockerSelected = true, RecoveredDockerMessage = "Операция запущена другим экземпляром приложения." };
            view.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, All(preparation).OfType<DockerOperationView>().Single().Visibility);
        });
    }

    private static IEnumerable<DependencyObject> All(DependencyObject item)
    { yield return item; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++) foreach (var child in All(VisualTreeHelper.GetChild(item, i))) yield return child; }
}
