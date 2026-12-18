using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class InterfaceAcceptanceTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public void KeyboardTraversalAndFieldNamesAcrossAllSections()
    {
        var projectPath = Environment.GetEnvironmentVariable("V8CI_GUI_UI_PROJECT") ?? throw new InvalidOperationException("Set a disposable project.");
        var output = Environment.GetEnvironmentVariable("V8CI_GUI_KEYBOARD_REPORT") ?? throw new InvalidOperationException("Set keyboard report path.");
        Assert.False(File.Exists(output));
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetDirectoryName(output)!, "keyboard-state-" + Guid.NewGuid());
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var model = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: registry);
            Wait(model.SelectProjectAsync(ProjectCatalog.Resolve(projectPath), CancellationToken.None));
            var window = new MainWindow(model, new ProjectCatalog(Path.Combine(root, "projects.json")))
                { Left = -20000, Top = -20000, ShowInTaskbar = false, Width = 1024, Height = 720 };
            var report = new List<object>(); var unnamed = new List<string>();
            try
            {
                window.Show(); Pump();
                var navigation = (TabControl)window.FindName("NavigationTabs");
                for (var section = 0; section < model.Sections.Count; section++)
                {
                    if (model.Sections[section] is "Тесты" or "Интеграции" or "Базы и профили" or "Docker (Legacy)") continue;
                    navigation.SelectedIndex = section; Pump();
                    foreach (var expander in Descendants(window).OfType<Expander>().Where(item => item.IsVisible).ToArray()) expander.IsExpanded = true;
                    Pump(); window.UpdateLayout();
                    var start = (TextBox)window.FindName("ProjectPathBox"); Assert.True(start.Focus());
                    var visited = new HashSet<IInputElement>(); var labels = new List<object>();
                    for (var count = 0; count < 1000; count++)
                    {
                        if (Keyboard.FocusedElement is not UIElement element || !visited.Add(element)) break;
                        Assert.True(element.IsVisible && element.IsEnabled, "Keyboard focus reached a hidden or disabled control.");
                        if (element is TextBox or ComboBox or PasswordBox or CheckBox or Button)
                        {
                            var peer = UIElementAutomationPeer.CreatePeerForElement(element);
                            var label = peer?.GetName() ?? "";
                            labels.Add(new { control = element.GetType().Name, name = label });
                            if (string.IsNullOrWhiteSpace(label)) unnamed.Add(model.SectionTitle + ": " + element.GetType().Name + " " + (element as FrameworkElement)?.Name + " tag=" + (element as FrameworkElement)?.Tag + " parent=" + (VisualTreeHelper.GetParent(element) as FrameworkElement)?.Name);
                        }
                        if (!element.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next))) break;
                        Pump();
                    }
                    Assert.True(visited.Count > 5, "Keyboard traversal did not reach the page controls.");
                    Assert.True(visited.Count < 1000, "Keyboard traversal did not complete within its limit.");
                    report.Add(new { section = model.SectionTitle, visited = visited.Count, controls = labels });
                }
                File.WriteAllText(output, JsonSerializer.Serialize(new { screens = report, unnamed }, new JsonSerializerOptions { WriteIndented = true }));
                Assert.Empty(unnamed);
            }
            finally
            {
                foreach (var draft in model.Documents!.Documents) draft.Draft = draft.OriginalText;
                window.Close();
            }
        });
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index); yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public void LoadedAllScreensKeepProjectAndKeyboardAccessAtTwoSizes()
    {
        var projectPath = Environment.GetEnvironmentVariable("V8CI_GUI_UI_PROJECT") ?? throw new InvalidOperationException("Set V8CI_GUI_UI_PROJECT to a disposable project.");
        var output = Environment.GetEnvironmentVariable("V8CI_GUI_UI_REPORT") ?? throw new InvalidOperationException("Set V8CI_GUI_UI_REPORT to a new evidence directory.");
        Assert.False(Directory.Exists(output));
        Directory.CreateDirectory(output);
        Sta.Run(() =>
        {
            using var operations = new OperationRegistry(Path.Combine(output, "operations"));
            var model = new ShellViewModel(environmentRoot: Path.Combine(output, "environment"), operations: operations);
            var catalog = new ProjectCatalog(Path.Combine(output, "projects.json"));
            var project = catalog.Open(projectPath);
            Assert.True(model.SelectProjectAsync(project, CancellationToken.None).GetAwaiter().GetResult());
            var window = new MainWindow(model, catalog) { Left = -20000, Top = -20000, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
            var report = new List<object>();
            try
            {
                window.Show(); Pump();
                var navigation = (TabControl)window.FindName("NavigationTabs");
                var path = (TextBox)window.FindName("ProjectPathBox");
                Assert.Equal("Полный путь локального репозитория", new TextBoxAutomationPeer(path).GetName());
                Assert.True(path.Focus());
                Assert.True(path.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                Assert.NotSame(path, Keyboard.FocusedElement);
                foreach (var size in new[] { new Size(1024, 720), new Size(1380, 900) })
                {
                    window.Width = size.Width; window.Height = size.Height;
                    Pump(); window.UpdateLayout();
                    var picker = Descendants(window).OfType<Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == "Выбрать каталог проекта");
                    var projects = (ComboBox)window.FindName("RecentProjects");
                    var fieldCenter = projects.TranslatePoint(new Point(0, projects.ActualHeight / 2), window).Y;
                    var buttonCenter = picker.TranslatePoint(new Point(0, picker.ActualHeight / 2), window).Y;
                    Assert.InRange(Math.Abs(fieldCenter - buttonCenter), 0, 1);
                    Assert.InRange(Math.Abs(projects.ActualHeight - picker.ActualHeight), 0, 1);
                    for (var index = 0; index < model.Sections.Count; index++)
                    {
                        if (model.Sections[index] is "Тесты" or "Интеграции" or "Базы и профили" or "Docker (Legacy)") continue;
                        navigation.SelectedIndex = index; Pump(); window.UpdateLayout();
                        if (model.SectionTitle == "История" && model.History is { } history)
                        {
                            Wait(history.RefreshAsync(CancellationToken.None));
                            history.Selected = history.Entries.FirstOrDefault();
                            Pump();
                        }
                        Assert.Equal(project.RepositoryPath, path.Text);
                        Assert.Equal(index, model.SelectedSection);
                        var content = (FrameworkElement)window.Content;
                        Assert.True(navigation.ActualHeight > 300, "Main content must retain usable height.");
                        foreach (var scale in new[] { 1.0, 1.25, 1.5 })
                        {
                            // Raster resolution proves WPF rendering at these scales, not a change of monitor DPI.
                            // Render the client area: the root's outer margin belongs to the window too.
                            var client = new Size(content.ActualWidth + content.Margin.Left + content.Margin.Right,
                                content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
                            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(client.Width * scale), (int)Math.Ceiling(client.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                            bitmap.Render(content);
                            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var stream = File.Create(Path.Combine(output, $"screen-{index + 1:00}-{size.Width}-{scale * 100:0}.png")); encoder.Save(stream);
                        }
                        report.Add(new { section = model.SectionTitle, size.Width, size.Height, navigationHeight = navigation.ActualHeight,
                            pathWidth = path.ActualWidth, project = path.Text, monitorDpi = VisualTreeHelper.GetDpi(window).PixelsPerInchX });
                        var expanded = new List<Expander>();
                        for (var depth = 0; depth < 8; depth++)
                        {
                            var closed = Descendants(navigation).OfType<Expander>().Where(item => item.IsVisible && !item.IsExpanded &&
                                !(item.Tag is string tag && tag.StartsWith("source-editor:", StringComparison.Ordinal))).ToArray();
                            if (closed.Length == 0) break;
                            foreach (var expander in closed) { expanded.Add(expander); expander.IsExpanded = true; }
                            Pump(); window.UpdateLayout();
                        }
                        var pageScroll = Descendants(navigation).OfType<ScrollViewer>().First(scroll => scroll.Content is StackPanel { DataContext: ShellViewModel });
                        foreach (var position in new[] { 0.0, 0.5, 1.0 })
                        {
                            pageScroll.ScrollToVerticalOffset(pageScroll.ScrollableHeight * position); Pump(); window.UpdateLayout();
                            Capture(window, Path.Combine(output, $"expanded-{index + 1:00}-{size.Width}-{position * 100:0}.png"));
                        }
                        foreach (var expander in expanded) expander.IsExpanded = false;
                        pageScroll.ScrollToTop(); Pump();
                    }
                }
                if (model.History?.Selected is { } completedRun)
                {
                    Wait(model.OpenHistoryResultsAsync(completedRun, CancellationToken.None));
                    Pump(); window.UpdateLayout();
                    Assert.Equal(0, model.SelectedSection);
                    Capture(window, Path.Combine(output, "history-results.png"));
                }
                if (model.DockerSettings is { } docker)
                {
                    var previousMode = docker.Mode;
                    docker.Mode = "generated";
                    navigation.SelectedIndex = 5;
                    foreach (var width in new[] { 1024, 1380 })
                    {
                        window.Width = width; Pump(); window.UpdateLayout();
                        Capture(window, Path.Combine(output, $"docker-own-{width}.png"));
                    }
                    docker.Mode = previousMode;
                }
                // Visual fixtures exercise the strip's two-card layout; no CLI runs are invented.
                model.ActiveBuilds.Add(new BuildCardViewModel(project, Guid.NewGuid(), "ci", "В работе", "YAxUnit", "02:15"));
                model.ActiveBuilds.Add(new BuildCardViewModel(project, Guid.NewGuid(), "ci-full", "В работе", "Vanessa Automation", "01:08"));
                window.Width = 1024; window.Height = 720; navigation.SelectedIndex = 1; Pump(); window.UpdateLayout();
                Assert.Equal(2, model.ActiveBuildCount);
                Capture(window, Path.Combine(output, "active-cards-visual-fixture.png"));
                model.ActiveBuilds.Clear();
                if (model.EnvironmentSettings is { } environment && model.Documents is { } documents)
                {
                    var editor = new EnvironmentEditor(new EnvironmentEditorViewModel(environment, documents), () => Task.FromResult(false))
                        { Owner = window, Left = -20000, Top = -20000, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
                    try { editor.Show(); Pump(); Capture(editor, Path.Combine(output, "environment-form.png")); }
                    finally { editor.Close(); }
                }
                File.WriteAllText(Path.Combine(output, "interface.json"), JsonSerializer.Serialize(report));
            }
            finally
            {
                // Discard only this test's in-memory drafts; avoid a modal close prompt.
                if (model.Documents is { } drafts)
                    foreach (var document in drafts.Documents.ToArray()) document.Draft = document.OriginalText;
                model.ActiveBuilds.Clear();
                window.Close();
            }
        });
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Capture(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth + root.Margin.Left + root.Margin.Right),
            (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }
    private static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(10); }
        Assert.True(task.IsCompleted, "History refresh timed out.");
        task.GetAwaiter().GetResult();
    }
}
