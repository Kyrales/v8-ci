using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class InterfaceCoherenceTests
{
    [Fact]
    public void HistoryDetailsUseLabeledSavedMetadata()
    {
        Sta.Run(() =>
        {
            var view = new HistoryView { DataContext = new HistoryMetadataModel
            {
                HasSelection = true, HasCiHistorySettings = false,
                Selected = new { GitBranchName = "develop", GitBranchLabel = "develop", ExecutionImage = "local/project:original", ExecutionImageLabel = "local/project:original", RunRoot = @"F:\results\run",
                    StartedLabel = "30.11.2026 09:20:35", DurationLabel = "00:07:42", ArtifactsSizeLabel = "3,50 МБ" }
            } };
            view.Measure(new Size(1100, 600)); view.Arrange(new Rect(0, 0, 1100, 600)); view.UpdateLayout();
            var texts = All(view).OfType<TextBlock>().ToArray();
            foreach (var (heading, value) in new[] { ("Ветка", "develop"), ("Образ", "local/project:original"),
                ("Дата запуска", "30.11.2026 09:20:35"), ("Размер артефактов", "3,50 МБ") })
            {
                var label = Assert.Single(texts, text => text.Text == heading);
                var parent = Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(label));
                var next = parent.Children[parent.Children.IndexOf(label) + 1];
                Assert.Contains(All(next).OfType<TextBlock>(), text => text.Text == value);
            }
            var copy = All(view).OfType<Button>().Where(button => button.Content?.ToString() == "⧉").ToArray();
            Assert.Equal(3, copy.Length);
            Assert.Equal(new[] { "develop", "local/project:original", @"F:\results\run" }, copy.Select(button => button.Tag));
            Assert.All(copy, button => { Assert.True(button.IsEnabled); Assert.Equal(Dock.Right, DockPanel.GetDock(button)); });
        });
    }

    private sealed class HistoryMetadataModel
    {
        public bool HasSelection { get; init; }
        public bool HasCiHistorySettings { get; init; }
        public object? Selected { get; set; }
    }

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
    public void DockerPageOffersBuildPullAndPushWithoutNavigatingAway()
    {
        Sta.Run(() =>
        {
            var view = new DockerView(); view.Measure(new Size(1000, 2000)); view.Arrange(new Rect(0, 0, 1000, 2000)); view.UpdateLayout();
            Assert.Single(All(view).OfType<DockerOperationView>());
            var buttons = All(view).OfType<Button>().Select(button => button.Content?.ToString()).ToArray();
            Assert.Contains("Собрать / пересобрать", buttons);
            Assert.Contains("Скачать из registry", buttons);
            Assert.Contains("Отправить в registry", buttons);
            Assert.DoesNotContain("Готовый образ", buttons);
            Assert.DoesNotContain("Настроить сборку образа…", buttons);
            Assert.Contains(All(view).OfType<Expander>(), item => Equals(item.Header, "Настройки сборки"));
            Assert.Contains(All(view).OfType<Expander>(), item => Equals(item.Header, "Выбрать другой образ"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningDockerSectionsDoesNotChangeImageOrProject(bool hasRecipe)
    {
        Sta.Run(() =>
        {
            var root = System.IO.Directory.CreateTempSubdirectory("v8-ci-docker-navigation-").FullName;
            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\n");
                var documents = V8Ci.Gui.Configuration.DocumentSet.LoadAsync(V8Ci.Gui.Projects.ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var environment = V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(documents, System.IO.Path.Combine(root, "protected"), CancellationToken.None).GetAwaiter().GetResult();
                var settings = V8Ci.Gui.Docker.ImageSettings.LoadAsync(documents, CancellationToken.None).GetAwaiter().GetResult();
                environment.Set("CI_IMAGE", V8Ci.Gui.Security.EnvValueKind.Value, "registry.example/ci:one");
                settings.Set("mode", "ready"); if (hasRecipe) settings.Set("buildMethod", "components");
                settings.Set("registry", "registry.example"); settings.Set("repository", hasRecipe ? "ci" : "new"); settings.Set("tag", "one");
                settings.Set("dockerContext", "desktop-linux");
                using var registry = new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(root, "operations"));
                using var model = new DockerViewModel(documents, environment, settings, registry);
                var before = documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
                var view = new DockerView { DataContext = model };
                foreach (var name in new[] { "BuildSettings", "ImageSelection" })
                {
                    var section = Assert.IsType<Expander>(view.FindName(name));
                    section.IsExpanded = true;
                    view.Measure(new Size(1000, 2000)); view.Arrange(new Rect(0, 0, 1000, 2000)); view.UpdateLayout();
                    section.IsExpanded = false;
                }
                Assert.Equal("registry.example/ci:one", model.Reference);
                Assert.Equal(hasRecipe, model.CanBuild);
                Assert.Equal(hasRecipe, model.HasBuildRecipe);
                Assert.All(documents.Documents, file => Assert.Equal(before[file.Path], file.DraftHash));
                if (!hasRecipe)
                {
                    Assert.IsType<Button>(view.FindName("ConfirmBuildParameters")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(model.HasBuildRecipe); Assert.True(model.CanBuild);
                    Assert.Equal("registry.example/new:one", model.Reference);
                    Assert.Equal("registry.example/ci:one", model.CurrentReference);
                    Assert.Contains(model.CurrentReference, model.PendingImageMessage);
                }
            }
            finally { System.IO.Directory.Delete(root, true); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunOnlyShowsImageAndNavigationWithoutDockerControls(bool isDocker)
    {
        Sta.Run(() =>
        {
            var view = new RunView { DataContext = new { IsDocker = isDocker, IsHistoryMode = false, IsActive = false,
                RunImageSummary="Образ запуска CI: server · registry.example/runtime:one" } };
            var window = new Window { Content = view };
            try
            {
                window.Show(); window.UpdateLayout();
                Assert.Empty(All(view).OfType<DockerOperationView>());
                Assert.DoesNotContain(All(view).OfType<TextBox>(), field => System.Windows.Automation.AutomationProperties.GetName(field) == "Docker context для запуска");
                var button = Assert.Single(All(view).OfType<Button>(), item => Equals(item.Content, "Управление образом"));
                Assert.Equal(isDocker, button.IsVisible);
                if (isDocker) Assert.Contains(All(view).OfType<TextBlock>(), item => item.Text.Contains("registry.example/runtime:one"));
            }
            finally { window.Close(); }
        });
    }
    private sealed class HistoryLayoutModel
    {
        public string[] Sections { get; } = ["Запуск", "Проект", "Базы и профили", "Конвейер", "Тесты", "Docker", "Интеграции", "История"];
        public int SelectedSection { get; set; } = 7;
        public bool HasProject => true;
        public bool ShowLocalHistory => true;
        public bool ShowRemoteHistory => false;
        public bool IsEmpty => false;
        public int ActiveBuildCount => 0;
        public object History { get; } = new { HasSelection = false, HasCiHistorySettings = false, Error = "" };
    }

    private static IEnumerable<DependencyObject> All(DependencyObject item)
    { yield return item; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++) foreach (var child in All(VisualTreeHelper.GetChild(item, i))) yield return child; }
}
