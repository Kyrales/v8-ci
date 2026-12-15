using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RunDesignReviewTests
{
    [Theory]
    [InlineData("running", "В работе", "running")]
    [InlineData("passed", "Успешно", "succeeded")]
    [InlineData("failed", "Тесты не пройдены", "test-failed")]
    [InlineData("infra", "Ошибка инфраструктуры", "infra-failed")]
    public void RunDesignMatchesApprovedStates(string variant, string caption, string state)
    {
        Sta.Run(() =>
        {
            PlannedStage[] graph =
            [
                Stage("v8.prepare", "Подготовка"),
                Stage("v8.syntax", "Синтаксическая проверка", "v8.prepare"),
                Stage("v8.test.yaxunit", "YAxUnit", "v8.prepare"),
                Stage("v8.test.va.1", "Vanessa · группа 1", "v8.prepare") with { VaGroupIndex = 0 },
                Stage("v8.test.va.2", "Vanessa · группа 2", "v8.prepare") with { VaGroupIndex = 1 },
                Stage("v8.test.va.barrier", "Завершение Vanessa", "v8.test.va.1", "v8.test.va.2") with { IsVaBarrier = true },
                Stage("report.publish", "Отчеты Allure", "v8.syntax", "v8.test.yaxunit", "v8.test.va.barrier"),
                Stage("v8.cleanup", "Очистка", "report.publish", "sonar.scan"),
                Stage("sonar.scan", "SonarQube"),
            ];
            var syntaxState = variant == "failed" ? "test-failed" : "succeeded";
            var unitState = variant == "infra" ? "infra-failed" : syntaxState;
            var vanessaState = variant == "infra" ? "test-failed" : state;
            var rows = new RunTestRow[]
            {
                new("v8.syntax", graph[1].Name, "", "Успешно", syntaxState, null, null, null, 15, variant == "failed" ? 1 : 0, true),
                new("v8.test.va.1", graph[3].Name, "Теги: Поступление1 · Отдельная файловая база", "Успешно", "succeeded", 2, 2, 0, 0, 0, false),
                new("v8.test.va.2", graph[4].Name, "Теги: Поступление2 · Отдельная файловая база",
                    vanessaState switch { "running" => "В работе", "test-failed" => "Не пройдены", _ => "Успешно" },
                    vanessaState, vanessaState == "running" ? null : 2, vanessaState == "succeeded" ? 2 : vanessaState == "test-failed" ? 1 : null,
                    vanessaState == "test-failed" ? 1 : vanessaState == "succeeded" ? 0 : null,
                    vanessaState == "running" ? null : 0, vanessaState == "running" ? null : 0, false),
                new("v8.test.yaxunit", "YAxUnit", "",
                    unitState == "infra-failed" ? "Ошибка инфраструктуры" : unitState == "test-failed" ? "Не пройдены" : "Успешно",
                    unitState, unitState == "infra-failed" ? null : 99, unitState == "test-failed" ? 94 : unitState == "succeeded" ? 99 : null,
                    unitState == "test-failed" ? 2 : unitState == "succeeded" ? 0 : null,
                    unitState == "test-failed" ? 2 : unitState == "succeeded" ? 0 : null,
                    unitState == "test-failed" ? 1 : unitState == "succeeded" ? 0 : null, false),
            };
            var model = new Preview(caption, graph, rows, graph.Select((item, index) => new StageNode(item.Id, null, item.Name,
                index switch
                {
                    1 => syntaxState, 2 => unitState, 4 => vanessaState, 5 or 6 or 7 when state == "running" => "waiting",
                    5 => vanessaState, _ => "succeeded",
                }, 1, index == 0 ? 153000 : 43000)).ToArray());
            var view = new RunView { DataContext = model, FontFamily = new FontFamily("Segoe UI"), FontSize = 13 };
            view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
            var details = Assert.IsType<Expander>(view.FindName("ResultDetails"));
            var toggle = Assert.IsType<ToggleButton>(view.FindName("ArtifactsToggle"));
            const int width = 1120;
            LayOut(view, width);
            Assert.False(details.IsExpanded);
            Assert.Contains(Visuals(view).OfType<TextBlock>(), text => text.Text.Contains(caption, StringComparison.Ordinal) && !text.Focusable);
            var runChart = Assert.IsType<PipelineGraphView>(view.FindName("StageGraphView"));
            Assert.Equal(Visibility.Visible, runChart.Visibility);
            Assert.False(runChart.ExpandedVa);
            Assert.DoesNotContain(Visuals(runChart).OfType<Button>(), b => Equals(b.Tag, "v8.test.va.2"));
            Assert.Equal(Visibility.Collapsed, Assert.IsType<ContentPresenter>(details.Template.FindName("ExpandedContent", details)).Visibility);
            details.IsExpanded = true;
            toggle.IsChecked = true;
            Toggle(runChart, "Показать группы");
            LayOut(view, width);
            Assert.Contains(Visuals(view).OfType<Button>(), button => Equals(button.Content, "Открыть папку") && button.Visibility == Visibility.Visible);
            Assert.Contains(Visuals(view).OfType<TextBlock>(), text => text.Text == "Отчеты Allure" && text.ActualHeight > 0);
            Assert.False(Visuals(view).OfType<Expander>().Single(expander => Equals(expander.Header, "Служебные файлы") && expander.Visibility == Visibility.Visible).IsExpanded);
            Assert.Contains(Visuals(view).OfType<Button>(), button => Equals(button.Content, "Свернуть группы"));
            Assert.Contains(Visuals(view).OfType<Image>(), icon => icon.Source is not null);
            if (variant == "infra")
            {
                var chart = Visuals(view).OfType<PipelineGraphView>().Single();
                var initialWidth = 0d;
                foreach (var available in new[] { 820, 1120, 1920 })
                {
                    LayOut(view, available);
                    var graphCanvas = Visuals(chart).OfType<Canvas>().Single();
                    var renderedWidth = graphCanvas.TransformToAncestor(chart)
                        .TransformBounds(new Rect(graphCanvas.RenderSize)).Width;
                    if (available == 1120) initialWidth = renderedWidth;
                    if (available == 1920) Assert.InRange(renderedWidth, initialWidth - 1, graphCanvas.Width + 1);
                    Toggle(chart, "Свернуть группы");
                    LayOut(view, available);
                    Assert.DoesNotContain(Visuals(chart).OfType<Button>(), b => Equals(b.Tag, "v8.test.va.2"));
                    CaptureResize("collapsed", available);
                    Toggle(chart, "Показать группы");
                    LayOut(view, available);
                    Assert.Contains(Visuals(chart).OfType<Button>(), b => Equals(b.Tag, "v8.test.va.2"));
                    Assert.Contains(Visuals(chart).OfType<Button>(), b => Equals(b.Tag, "v8.test.va.barrier"));
                    Fit(chart);
                    LayOut(view, available);
                    CaptureResize("expanded", available);
                    var scroll = Visuals(chart).OfType<ScrollViewer>().Single();
                    Assert.InRange(scroll.ScrollableWidth, 0, 1);
                    Assert.InRange(scroll.ScrollableHeight, 0, 1);
                    var cleanup = Visuals(chart).OfType<Button>().Single(b => Equals(b.Tag, "v8.cleanup"));
                    var bottomRight = cleanup.TranslatePoint(new Point(cleanup.ActualWidth, cleanup.ActualHeight), scroll);
                    Assert.InRange(bottomRight.X, 0, scroll.ActualWidth);
                    Assert.InRange(bottomRight.Y, 0, scroll.ActualHeight);
                }
                LayOut(view, width);

                void CaptureResize(string mode, int available)
                {
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } folder)
                    {
                        foreach (var scale in new[] { 1d, 1.25, 1.5 })
                            Capture(view, folder, $"va-{mode}-{available}", available, scale);
                    }
                }
            }
            if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
            {
                foreach (var scale in new[] { 1d, 1.25, 1.5 })
                    Capture(view, output, $"run-{variant}", width, scale);
            }
            if (variant == "infra")
            {
                var chart = Visuals(view).OfType<PipelineGraphView>().Single();
                var pageContent = new StackPanel();
                pageContent.Children.Add(new Border { Height = 170 });
                pageContent.Children.Add(view);
                var page = new ScrollViewer { Content = pageContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                // Size the WPF viewport independently of the CI desktop's window limits.
                page.Width = width;
                page.Height = 940;
                var window = new Window { Content = new Canvas { Children = { page } }, Width = 800, Height = 600,
                    Left = -10000, Top = -10000, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    Pump();
                    Assert.False(chart.ExpandedVa);
                    Toggle(chart, "Показать группы");
                    view.DataContext = model with { };
                    Pump();
                    Assert.True(details.IsExpanded);
                    Assert.True(chart.ExpandedVa);
                    foreach (var available in new[] { new Size(1024, 780), new Size(1440, 940), new Size(1707, 928), new Size(2560, 1360), new Size(1024, 780) })
                    {
                        page.Width = available.Width;
                        page.Height = available.Height;
                        toggle.IsChecked = available.Width < 1440 || available.Width == 2560;
                        Pump();
                        var scroll = Visuals(chart).OfType<ScrollViewer>().Single();
                        var canvas = Visuals(chart).OfType<Canvas>().Single();
                        var expanded = GroupButton("Свернуть группы");
                        Assert.True(expanded.Focus());
                        Toggle(chart, "Свернуть группы");
                        Pump();
                        Assert.True(GroupButton("Показать группы").IsKeyboardFocused);
                        Assert.InRange(scroll.ScrollableWidth, 0, 1);
                        Assert.InRange(scroll.ScrollableHeight, 0, 1);
                        Toggle(chart, "Показать группы");
                        Pump();
                        Assert.True(GroupButton("Свернуть группы").IsKeyboardFocused);
                        Fit(chart);
                        page.ScrollToTop();
                        Pump();
                        Assert.Equal(0, page.VerticalOffset);
                        var finalCard = Visuals(chart).OfType<Button>().Single(button => Equals(button.Tag, "v8.cleanup"));
                        Assert.InRange(finalCard.TranslatePoint(new Point(finalCard.ActualWidth, finalCard.ActualHeight), scroll).Y, 0, scroll.ViewportHeight);
                        Assert.InRange(scroll.ScrollableWidth, 0, 1);
                        Assert.InRange(scroll.ScrollableHeight, 0, 1);
                        Assert.InRange(((ScaleTransform)canvas.LayoutTransform).ScaleX, .65,
                            available.Width >= 1600 ? GraphViewport.ZoomStep : 1);
                        if (available.Width == 2560)
                        {
                            var bottom = scroll.TranslatePoint(new Point(0, scroll.ActualHeight), page).Y;
                            Assert.InRange(bottom, 0, page.ViewportHeight);
                        }
                        if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } folder)
                            foreach (var scale in new[] { 1d, 1.25, 1.5 })
                                Capture(page, folder, $"run-window-{available.Width}", (int)page.ActualWidth, scale);
                        var fitted = ((ScaleTransform)canvas.LayoutTransform).ScaleX;
                        page.ScrollToBottom();
                        Pump();
                        Assert.Equal(fitted, ((ScaleTransform)canvas.LayoutTransform).ScaleX, 3);
                    }

                    var logs = Assert.IsType<StackPanel>(view.FindName("RunLogs"));
                    foreach (var expander in logs.Children.OfType<Expander>()) expander.IsExpanded = false;
                    page.Width = 1440;
                    page.Height = 940;
                    page.ScrollToTop();
                    Pump();
                    var graphTop = chart.TranslatePoint(new Point(), page).Y;
                    var graphScroll = Visuals(chart).OfType<ScrollViewer>().Single();
                    var expandedHeight = graphScroll.ViewportHeight;
                    var header = Assert.IsType<ToggleButton>(details.Template.FindName("HeaderToggle", details));
                    Assert.True(header.Focus());
                    Assert.IsAssignableFrom<System.Windows.Automation.Provider.IExpandCollapseProvider>(
                        new System.Windows.Automation.Peers.ExpanderAutomationPeer(details)
                            .GetPattern(System.Windows.Automation.Peers.PatternInterface.ExpandCollapse)).Collapse();
                    Pump();
                    page.ScrollToTop();
                    Pump();
                    Assert.True(header.IsKeyboardFocused);
                    Assert.True(chart.TranslatePoint(new Point(), page).Y < graphTop - 100);
                    Assert.True(graphScroll.ViewportHeight > expandedHeight);
                    Assert.True(graphScroll.TranslatePoint(new Point(0, graphScroll.ActualHeight), page).Y <= page.ViewportHeight);
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } collapsedOutput)
                        Capture(page, collapsedOutput, "run-details-collapsed", (int)page.ActualWidth, 1);
                    details.IsExpanded = true;
                    view.DataContext = model with { ResultRunId = "another-run", IsRemoteMode = false };
                    Pump();
                    Assert.False(details.IsExpanded);
                    Assert.False(toggle.IsChecked);
                    Assert.False(chart.ExpandedVa);

                    // Expand from the fitted compact view in a short window.
                    var cliLog = logs.Children.OfType<Expander>().ElementAt(1);
                    page.Width = 1440;
                    page.Height = 720;
                    page.ScrollToTop();
                    Fit(chart);
                    Pump();
                    Toggle(chart, "Показать группы");
                    Pump();
                    Assert.Equal(Visibility.Visible, graphScroll.ComputedVerticalScrollBarVisibility);
                    Assert.True(graphScroll.ScrollableHeight > 10);
                    var graphViewport = Visuals(chart).OfType<GraphViewport>().Single();
                    var origin = new Point(50, 5);
                    var background = VisualTreeHelper.HitTest(graphScroll, origin)?.VisualHit;
                    Assert.NotNull(background);
                    Assert.False(graphViewport.BeginPan(GroupButton("Свернуть группы"), origin));
                    var stageButton = Visuals(chart).OfType<Button>().Single(button => Equals(button.Tag, "v8.prepare"));
                    Assert.False(graphViewport.BeginPan(stageButton, origin));
                    string? selectedStage = null;
                    chart.StageSelected += (_, args) => selectedStage = args.StageId;
                    stageButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal("v8.prepare", selectedStage);
                    graphScroll.ScrollToTop();
                    Pump();
                    Assert.True(graphViewport.BeginPan(background, origin));
                    graphViewport.MovePan(new Point(50, -45));
                    Pump();
                    Assert.True(graphScroll.VerticalOffset > 0);
                    graphViewport.MovePan(new Point(50, -1000));
                    Pump();
                    Assert.Equal(graphScroll.ScrollableHeight, graphScroll.VerticalOffset, 2);
                    graphViewport.EndPan();
                    Assert.False(graphScroll.IsMouseCaptured);
                    page.ScrollToTop();
                    Fit(chart);
                    Pump();
                    Assert.InRange(graphScroll.ScrollableHeight, 0, 1);
                    page.Width = 940;
                    Pump();
                    ZoomIn(chart);
                    ZoomIn(chart);
                    ZoomIn(chart);
                    graphScroll.ScrollToTop();
                    Pump();
                    Assert.Equal(Visibility.Visible, graphScroll.ComputedHorizontalScrollBarVisibility);
                    background = VisualTreeHelper.HitTest(graphScroll, origin)?.VisualHit;
                    Assert.NotNull(background);
                    Assert.True(graphViewport.BeginPan(background, origin));
                    graphViewport.MovePan(new Point(0, 5));
                    Pump();
                    Assert.True(graphScroll.HorizontalOffset > 0);
                    graphViewport.EndPan();
                    Fit(chart);
                    Toggle(chart, "Свернуть группы");

                    page.Width = 2560;
                    page.Height = 1360;
                    page.ScrollToTop();
                    Pump();
                    var pane = Visuals(page).OfType<ScrollContentPresenter>().First();
                    var logsEnd = logs.TranslatePoint(new Point(0, logs.ActualHeight), pane).Y;
                    Assert.InRange(pane.ActualHeight - logsEnd, 0, 30);
                    Assert.True(graphScroll.ViewportHeight > 540);
                    Assert.Equal(3, logs.Children.OfType<Expander>().Count(expander => expander.IsVisible));
                    var wideCanvas = Visuals(chart).OfType<Canvas>().Single();
                    Assert.Equal(GraphViewport.ZoomStep, ((ScaleTransform)wideCanvas.LayoutTransform).ScaleX, 2);
                    Assert.InRange(graphScroll.ScrollableHeight, 0, 1);
                    Assert.InRange(graphScroll.ScrollableWidth, 0, 1);
                    var footerOutput = Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW");
                    if (footerOutput is not null)
                        Capture(page, footerOutput, "run-logs-at-bottom-va-collapsed", (int)page.ActualWidth, 1);
                    Toggle(chart, "Показать группы");
                    Pump();
                    Assert.InRange(graphScroll.ScrollableHeight, 0, 1);
                    if (footerOutput is not null)
                        Capture(page, footerOutput, "run-logs-at-bottom-va-expanded", (int)page.ActualWidth, 1);
                    var availableWithClosedLogs = graphScroll.ViewportHeight;
                    cliLog.IsExpanded = true;
                    Pump();
                    Assert.True(graphScroll.ViewportHeight < availableWithClosedLogs);
                    Assert.Equal(Visibility.Visible, graphScroll.ComputedVerticalScrollBarVisibility);
                    Fit(chart);
                    Pump();
                    Assert.InRange(graphScroll.ScrollableHeight, 0, 1);
                    view.Visibility = Visibility.Collapsed;
                    Pump();
                    view.Visibility = Visibility.Visible;
                    Pump();
                    Assert.False(chart.ExpandedVa);
                }
                finally { window.Close(); }

                Button GroupButton(string caption) => Visuals(chart).OfType<Button>().Single(button => Equals(button.Content, caption));
                void Pump() => view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        });
    }

    private static void Toggle(PipelineGraphView chart, string caption) =>
        Visuals(chart).OfType<Button>().Single(button => Equals(button.Content, caption))
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Fit(PipelineGraphView chart) =>
        Visuals(chart).OfType<Button>().Single(button => Equals(button.ToolTip, "Вписать схему"))
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void ZoomIn(PipelineGraphView chart) =>
        Visuals(chart).OfType<Button>().Single(button => Equals(button.ToolTip, "Увеличить масштаб"))
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void LayOut(FrameworkElement view, double width)
    {
        view.Measure(new(width, double.PositiveInfinity));
        view.Arrange(new(0, 0, width, view.DesiredSize.Height));
        view.UpdateLayout();
        view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        view.Measure(new(width, double.PositiveInfinity));
        view.Arrange(new(0, 0, width, view.DesiredSize.Height));
        view.UpdateLayout();
    }

    internal static void Capture(FrameworkElement view, string directory, string name, int width, double scale)
    {
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)(width * scale), (int)Math.Ceiling(view.ActualHeight * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, $"{name}-{scale * 100:0}.png"));
        encoder.Save(file);
    }

    private static PlannedStage Stage(string id, string name, params string[] parents) =>
        new(id, 0, name, "") { PredecessorIds = parents };

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var nested in Visuals(child)) yield return nested;
        }
    }

    public sealed record Preview(string RunStatus, IReadOnlyList<PlannedStage> GraphPlan,
        IReadOnlyList<RunTestRow> ResultRows, IReadOnlyList<StageNode> Stages)
    {
        public bool IsRemoteMode { get; init; } = true;
        public bool HasCurrentRun => true;
        public bool HasAllureReport => RunStatus != "В работе";
        public bool HasSonarReport => true;
        public string ResultRunId { get; init; } = "55257175-aecd-4f5b-b9d4-f97cbf26d96c";
        public string ResultDuration => "00:03:25";
        public string ResultBranchLabel => "Ветка: develop";
        public string ResultStartedLabel => "Начало: 13.12.2026 22:20:54";
        public IReadOnlyList<ResultArtifact> ResultArtifacts =>
            ResultArtifactSections.SelectMany(section => section.Folders).ToArray();
        public IReadOnlyList<ResultArtifactSection> ResultArtifactSections =>
            [new("Синтаксическая проверка", "v8.syntax", "", [new("Результаты", "syntax", 2, true, "Открыть папку"), new("Диагностика", "syntax-diagnostics", 2, true, "Открыть папку")]),
             new("YAxUnit", "v8.test.yaxunit", "", [new(RunStatus == "Ошибка инфраструктуры" ? "Диагностика" : "Результаты", "unit", 2, true, "Открыть папку")]),
             new("Vanessa · группа 1", "v8.test.va", "Теги: Поступление1", [new("Результаты", "va-1", 5, true, "Открыть папку")]),
             new("Vanessa · группа 2", "v8.test.va", "Теги: Поступление2", [new("Результаты", "va-2", 5, true, "Открыть папку")]),
             new("SonarQube", "sonar.scan", "", [new("Результаты", "sonar", 3, true, "Открыть папку")]),
             new("Отчеты Allure", "report.publish", "", [new("Файлы отчёта", "allure", 2, true, "Открыть папку")]),
             new("Служебные файлы", "", "", [new("Подготовленная база", "prepared", 1, false, "Недоступно")])];
    }
}
