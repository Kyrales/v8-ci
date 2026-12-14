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
                Stage("report.publish", "Отчёты", "v8.syntax", "v8.test.yaxunit", "v8.test.va.barrier"),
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
            var toggle = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(view.FindName("ArtifactsToggle"));
            toggle.IsChecked = true;
            const int width = 1120;
            view.Measure(new(width, double.PositiveInfinity));
            view.Arrange(new(0, 0, width, view.DesiredSize.Height)); view.UpdateLayout();

            Assert.Contains(Visuals(view).OfType<TextBlock>(), text => text.Text.Contains(caption, StringComparison.Ordinal) && !text.Focusable);
            Assert.Contains(Visuals(view).OfType<Button>(), button => Equals(button.Content, "Открыть папку") && button.Visibility == Visibility.Visible);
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
                    if (available == 1920) Assert.True(renderedWidth > initialWidth * 1.4);
                    Toggle(chart, "Свернуть группы");
                    LayOut(view, available);
                    Assert.DoesNotContain(Visuals(chart).OfType<Button>(), b => Equals(b.Tag, "v8.test.va.2"));
                    CaptureResize("collapsed", available);
                    Toggle(chart, "Показать группы");
                    LayOut(view, available);
                    Assert.Contains(Visuals(chart).OfType<Button>(), b => Equals(b.Tag, "v8.test.va.2"));
                    Assert.Contains(Visuals(chart).OfType<Button>(), b => Equals(b.Tag, "v8.test.va.barrier"));
                    CaptureResize("expanded", available);
                    var scroll = Visuals(chart).OfType<ScrollViewer>().Single();
                    if (available == 820)
                    {
                        Assert.True(scroll.ScrollableWidth > 0);
                        scroll.ScrollToRightEnd();
                        LayOut(view, available);
                        Assert.InRange(scroll.HorizontalOffset, scroll.ScrollableWidth - 1, scroll.ScrollableWidth);
                        var cleanup = Visuals(chart).OfType<Button>().Single(b => Equals(b.Tag, "v8.cleanup"));
                        Assert.InRange(cleanup.TranslatePoint(new Point(cleanup.ActualWidth, 0), scroll).X, 0, scroll.ActualWidth);
                        scroll.ScrollToLeftEnd();
                    }
                    else
                        Assert.InRange(scroll.ScrollableWidth, 0, 1);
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
                var window = new Window { Content = view, Width = width, Height = 940,
                    Left = -10000, Top = -10000, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    foreach (var available in new[] { 820, 1120, 1920, 820 })
                    {
                        window.Width = available;
                        Pump();
                        var expanded = GroupButton("Свернуть группы");
                        Assert.True(expanded.Focus());
                        Toggle(chart, "Свернуть группы");
                        Pump();
                        Assert.True(GroupButton("Показать группы").IsKeyboardFocused);
                        Toggle(chart, "Показать группы");
                        Pump();
                        Assert.True(GroupButton("Свернуть группы").IsKeyboardFocused);
                    }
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
        public bool IsRemoteMode => true;
        public bool HasCurrentRun => true;
        public bool HasAllureReport => RunStatus != "В работе";
        public bool HasSonarReport => true;
        public string ResultRunId => "55257175-aecd-4f5b-b9d4-f97cbf26d96c";
        public string ResultDuration => "00:03:25";
        public string ResultBranchLabel => "Ветка: develop";
        public string ResultStartedLabel => "Начало: 13.12.2026 22:20:54";
        public IReadOnlyList<ResultArtifact> ResultArtifacts =>
            [new("Синтаксическая проверка · Результаты", "syntax", 1, true, "Открыть папку"),
             new(RunStatus == "Ошибка инфраструктуры" ? "YAxUnit · Диагностика" : "YAxUnit · Результаты", "unit", 2, true, "Открыть папку"),
             new("Vanessa Automation · Результаты", "va", 4, true, "Открыть папку")];
    }
}
