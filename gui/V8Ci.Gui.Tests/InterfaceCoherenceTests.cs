using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class InterfaceCoherenceTests
{
    [Theory]
    [InlineData(480)]
    [InlineData(720)]
    public void HistoryUsesAvailableHeight(int height)
    {
        Sta.Run(() =>
        {
            var view = new HistoryView { DataContext = new { HasSelection = false, HasCiHistorySettings = false, Error = "" } };
            view.Measure(new Size(1100, height));
            view.Arrange(new Rect(0, 0, 1100, height));
            view.UpdateLayout();
            var list = All(view).OfType<ListBox>().First();
            var bottom = list.TranslatePoint(new Point(0, list.ActualHeight), view).Y;
            Assert.InRange(bottom, height - 30, height);
        });
    }

    [Theory]
    [InlineData(720)]
    [InlineData(900)]
    public void HistoryFillsNavigationPageWithoutOuterScroll(int height)
    {
        Sta.Run(() =>
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-history-layout-" + Guid.NewGuid());
            using var registry = new V8Ci.Gui.Execution.OperationRegistry(root);
            var model = new ShellViewModel(operations: registry);
            var window = new MainWindow(model, new V8Ci.Gui.Projects.ProjectCatalog(System.IO.Path.Combine(root, "projects.json")))
            {
                Left = -20000, Top = -20000, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                DataContext = new HistoryLayoutModel(), Height = height
            };
            window.Show();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            window.Measure(new Size(1380, height));
            window.Arrange(new Rect(0, 0, 1380, height));
            window.UpdateLayout();
            var view = All(window).OfType<HistoryView>().Single(item => item.Visibility == Visibility.Visible);
            var list = All(view).OfType<ListBox>().First();
            var page = Assert.IsType<Grid>(VisualTreeHelper.GetParent(view));
            var viewBottom = view.TranslatePoint(new Point(0, view.ActualHeight), page).Y;
            Assert.InRange(viewBottom, page.ActualHeight - 1, page.ActualHeight);
            var listBottom = list.TranslatePoint(new Point(0, list.ActualHeight), view).Y;
            Assert.InRange(listBottom, view.ActualHeight - 30, view.ActualHeight + 0.001);
            DependencyObject? ancestor = VisualTreeHelper.GetParent(view);
            while (ancestor is not null)
            {
                Assert.IsNotType<ScrollViewer>(ancestor);
                ancestor = VisualTreeHelper.GetParent(ancestor);
            }
            model.DisposeOperations();
            window.Close();
        });
    }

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
            window.DataContext = new { IsDockerOperationSelected = true, IsRecoveredDockerSelected = true, RecoveredDockerBlocksControls = true, RecoveredDockerMessage = "Операция запущена другим экземпляром приложения." };
            view.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, All(preparation).OfType<DockerOperationView>().Single().Visibility);
        });
    }

    private sealed class HistoryLayoutModel
    {
        public string[] Sections { get; } = ["Запуск", "Проект", "Базы и профили", "Конвейер", "Тесты", "Docker", "Интеграции", "История"];
        public int SelectedSection { get; set; } = 7;
        public bool HasProject => true;
        public bool IsEmpty => false;
        public int ActiveBuildCount => 0;
        public object History { get; } = new { HasSelection = false, HasCiHistorySettings = false, Error = "" };
    }

    private static IEnumerable<DependencyObject> All(DependencyObject item)
    { yield return item; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++) foreach (var child in All(VisualTreeHelper.GetChild(item, i))) yield return child; }
}
