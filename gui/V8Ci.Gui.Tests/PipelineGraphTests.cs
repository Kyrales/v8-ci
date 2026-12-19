using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Views;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;

namespace V8Ci.Gui.Tests;

public sealed class PipelineGraphTests
{
    [Fact]
    public void PartialGraphRendersFourSelectionsAtTwoScales()
    {
        Sta.Run(() => {
            var plan = SyntaxAlongsideSequentialVaPlan().Select(stage => stage with {
                Name = stage.Id switch { "v8.prepare" => "Подготовка", "v8.syntax" => "Синтаксическая проверка", "v8.test.yaxunit" => "YAxUnit", "v8.test.va.1" => "VA · группа 1", "v8.test.va.2" => "VA · группа 2", _ => "Очистка" },
                RequiredIds = stage.Id switch { "v8.syntax" or "v8.test.yaxunit" => ["v8.prepare"], "v8.test.va.1" or "v8.test.va.2" => ["v8.prepare", "v8.test.yaxunit"], _ => [] }
            }).ToArray();
            foreach (var scenario in new[] { "syntax", "missing-prepare", "va-group2", "full" })
            {
                var selection = new StageSelectionState(new(new string('a', 64), plan)); selection.Clear();
                if (scenario == "full") selection.SelectAll();
                else if (scenario == "va-group2") selection.SetChecked("v8.test.va.2", true);
                else { selection.SetChecked("v8.syntax", true); if (scenario == "missing-prepare") selection.SetChecked("v8.prepare", false); }
                var view = new PipelineGraphView { Plan = plan, Selection = scenario == "full" ? null : selection, Width = 1130, Height = 420, FontFamily = new FontFamily("Segoe UI"), FontSize = 14 };
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                view.Measure(new(1130, 420)); view.Arrange(new(0, 0, 1130, 420)); view.UpdateLayout();
                Assert.Equal(scenario == "full" ? 0 : 5, Descendants(view).OfType<CheckBox>().Count());
                if (scenario == "missing-prepare") Assert.NotNull(selection.ValidationError);
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    Directory.CreateDirectory(output);
                    foreach (var scale in new[] { 1d, 1.5d })
                    {
                        var bitmap = new RenderTargetBitmap((int)(1130 * scale), (int)(420 * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32); bitmap.Render(view);
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(Path.Combine(output, $"selection-{scenario}-{scale * 100:0}.png")); encoder.Save(stream);
                    }
                }
            }
        });
    }
    [Fact]
    public void SingleVaCheckboxControlsTheRealStage()
    {
        Sta.Run(() => {
            PlannedStage[] plan = [new("v8.test.va", 1, "Vanessa", "")];
            var selection = new StageSelectionState(new(new string('a', 64), plan));
            var view = new PipelineGraphView { Plan = plan, Selection = selection };
            view.Measure(new(800, 400)); view.Arrange(new(0, 0, 800, 400)); view.UpdateLayout();
            var check = Descendants(view).OfType<CheckBox>().Single();
            Assert.True(check.IsChecked); Assert.False(check.IsThreeState);
            check.IsChecked = false; check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(selection.IsChecked("v8.test.va"));
        });
    }
    [Fact]
    public void PartialGraphHasNativeCheckboxesAndUnselectedVaDoesNotKeepClockRunning()
    {
        Sta.Run(() => {
            var plan = SyntaxAlongsideSequentialVaPlan();
            var selection = new StageSelectionState(new(new string('a', 64), plan)); selection.Clear(); selection.SetChecked("v8.test.va.2", true);
            var start = DateTimeOffset.UtcNow.AddSeconds(-60);
            var view = new PipelineGraphView { Plan = plan, Selection = selection, Stages = [
                new("v8.test.va.1", null, "VA 1", "waiting", 0, null),
                new("v8.test.va.2", null, "VA 2", "succeeded", 1, 20000, startedAt: start, finishedAt: start.AddSeconds(20)),
                new("v8.test.va.barrier", null, "VA", "succeeded", 1, 0)
            ]};
            view.Measure(new(1000, 450)); view.Arrange(new(0, 0, 1000, 450)); view.UpdateLayout();
            var check = Descendants(view).OfType<CheckBox>().Single(box => Equals(box.Tag, "v8.test.va"));
            Assert.True(check.IsThreeState); Assert.Null(check.IsChecked);
            Assert.DoesNotContain(Descendants(view).OfType<CheckBox>(), box => Equals(box.Tag, "v8.test.va.barrier"));
            var button = Descendants(view).OfType<Button>().Single(box => Equals(box.Tag, "v8.test.va"));
            var label = System.Windows.Automation.AutomationProperties.GetName(button);
            Assert.Contains("Успешно", label); Assert.Contains("00:00:20", label);
            Assert.Null(view.SelectedStageId);
        });
    }
    [Fact]
    public void VaClocksUseIndividualStartsAndWholeGroupWallTime()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1000000);
        var first = new StageNode("v8.test.va.1", null, "VA 1", "succeeded", 1, 20000,
            startedAt: start, finishedAt: start.AddSeconds(20));
        var second = new StageNode("v8.test.va.2", null, "VA 2", "running", 1, null,
            startedAt: start.AddSeconds(10));
        var barrier = new StageNode("v8.test.va.barrier", null, "VA", "waiting", 0, null);
        Assert.Equal(20000L, StageGraph.ElapsedMilliseconds([first], start.AddSeconds(40)));
        Assert.Equal(30000L, StageGraph.ElapsedMilliseconds([second], start.AddSeconds(40)));
        Assert.Equal(40000L, StageGraph.ElapsedMilliseconds([first, second, barrier], start.AddSeconds(40)));
        var finished = new StageNode(second.Id, null, second.Name, "succeeded", 1, 40000,
            startedAt: second.StartedAt, finishedAt: start.AddSeconds(50));
        var completedBarrier = new StageNode(barrier.Id, null, barrier.Name, "succeeded", 1, 0);
        Assert.Equal(50000L, StageGraph.ElapsedMilliseconds([first, finished, completedBarrier], start.AddHours(1)));
        Assert.Equal(60000L, StageGraph.ElapsedMilliseconds([first, finished, barrier], start.AddSeconds(60)));
        Assert.Null(StageGraph.ElapsedMilliseconds([barrier], start));
    }

    [Fact]
    public void FailedInvocationAndCleanupPendingFreezeIncompleteStageClocks()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1000000);
        var running = new RunObservation("run", "root", "cleanup-pending", false,
            [new ObservedStage("va", "running", [], null)], [Stage("va", 0), Stage("pending", 1)])
        { UpdatedAt = start.AddSeconds(97), StartedAt = start, DurationMs = 0,
            StageLogs = [new ObservedStageLog("va", "va.log", "active") { StartedAt = start }] };
        foreach (var stopped in new[] { running with { InvocationExit = 3 }, running with { TerminalExit = "infra" } })
        {
            var nodes = StageGraph.Build(stopped, false);
            var node = nodes.Single(stage => stage.Id == "va");
            Assert.Equal("interrupted", node.State);
            Assert.Equal(97000L, StageGraph.ElapsedMilliseconds(nodes, start.AddHours(1)));
            Assert.Equal(97000L, StageGraph.ElapsedMilliseconds(nodes, start.AddHours(2)));
            Assert.Equal(97000L, node.DurationMs);
        }
    }

    [Fact]
    public void StageGraphCarriesPersistedClockAcrossRefreshes()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1000000);
        var observation = new RunObservation("run", "root", "running", false,
            [new ObservedStage("va", "running", [], null)], [Stage("va", 0)])
            { StageLogs = [new ObservedStageLog("va", "va.log", "active") { StartedAt = start }] };
        var node = Assert.Single(StageGraph.Build(observation, false));
        Assert.Equal(30000L, StageGraph.ElapsedMilliseconds([node], start.AddSeconds(30)));
        Assert.Equal(45000L, StageGraph.ElapsedMilliseconds(StageGraph.Build(observation, false), start.AddSeconds(45)));
    }

    [Fact]
    public void VaCardsShowGroupClocksAndCollapsedWallTime()
    {
        Sta.Run(() => {
            var now = DateTimeOffset.UtcNow;
            var view = new PipelineGraphView {
                Plan = SyntaxAlongsideSequentialVaPlan(),
                Stages = [
                    new("v8.test.va.1", null, "VA 1", "running", 1, null, startedAt: now.AddSeconds(-70)),
                    new("v8.test.va.2", null, "VA 2", "running", 1, null, startedAt: now.AddSeconds(-20)),
                    new("v8.test.va.barrier", null, "VA", "waiting", 0, null)
                ], Width = 1000, Height = 450
            };
            view.Measure(new(1000, 450)); view.Arrange(new(0, 0, 1000, 450)); view.UpdateLayout();
            string Label(string id) => System.Windows.Automation.AutomationProperties.GetName(
                Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, id)));
            Assert.Contains("00:01:10", Label("v8.test.va"));
            Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "toggle-va")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("00:01:10", Label("v8.test.va.1"));
            Assert.Contains("00:00:20", Label("v8.test.va.2"));
        });
    }

    [Fact]
    public void RunningCardClockTicksWithoutNewObservation()
    {
        Sta.Run(() => {
            var view = new PipelineGraphView {
                Plan = [Stage("va", 0)],
                Stages = [new StageNode("va", null, "VA", "running", 1, null,
                    startedAt: DateTimeOffset.UtcNow.AddSeconds(-10))], Width = 420, Height = 240
            };
            var window = new Window { Content = view, Width = 420, Height = 240,
                ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000 };
            window.Show(); window.UpdateLayout();
            view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.True(view.IsLoaded);
            var button = Descendants(view).OfType<Button>().Single(button => button.Tag is string);
            var content = button.Content;
            var before = System.Windows.Automation.AutomationProperties.GetName(button);
            var frame = new System.Windows.Threading.DispatcherFrame();
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var stop = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            // Loaded starts the view's one-second clock. On a busy runner it
            // can arrive late; wait for the observable tick, within a deadline.
            stop.Tick += (_, _) => {
                if (System.Windows.Automation.AutomationProperties.GetName(button) != before || elapsed.Elapsed >= TimeSpan.FromSeconds(5)) {
                    stop.Stop(); frame.Continue = false;
                }
            };
            try {
                stop.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame);
                Assert.NotEqual(before, System.Windows.Automation.AutomationProperties.GetName(button));
                Assert.Same(content, button.Content);
            }
            finally { stop.Stop(); window.Close(); }
        });
    }

    [Fact]
    public void ObservationRefreshKeepsCardContentAndUpdatesStatusInPlace()
    {
        Sta.Run(() => {
            var plan = new[] { Stage("v8.prepare", 0) };
            var stages = new ObservableCollection<StageNode> { new("v8.prepare", null, "Prepare", "running", 1, 1000) };
            var view = new PipelineGraphView { Plan = plan, Stages = stages, Width = 420, Height = 240 };
            view.Measure(new(420, 240)); view.Arrange(new(0, 0, 420, 240)); view.UpdateLayout();
            var button = Descendants(view).OfType<Button>().Single(button => button.Tag is string);
            var content = Assert.IsType<DockPanel>(button.Content);
            var labels = Assert.IsType<StackPanel>(content.Children[^1]);
            var title = labels.Children[0];
            var details = Assert.IsType<TextBlock>(labels.Children[1]);
            var before = details.Text;

            // Model polling supplies fresh, equivalent arrays, including after completion.
            view.Plan = plan.ToArray();
            Assert.Same(content, button.Content);
            stages[0] = new("v8.prepare", null, "Prepare", "succeeded", 1, 2000);
            Assert.Same(content, button.Content);
            Assert.Same(title, labels.Children[0]);
            Assert.Same(details, labels.Children[1]);
            Assert.NotEqual(before, details.Text);
            view.Plan = plan.ToArray();
            Assert.Same(content, button.Content);
        });
    }

    private static PlannedStage Stage(string id, int order, params string[] predecessors) =>
        new(id, order, id, "") { PredecessorIds = predecessors };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AllureReceivesTheVanessaBlockConnectionWhenItCollectsAllGroups(bool expandedVa, bool partialReport)
    {
        const string firstGroup = "v8.test.va.1", secondGroup = "v8.test.va.2";
        const string barrier = "v8.test.va.barrier", report = "report.publish", cleanup = "v8.cleanup";
        var plan = new[] {
            Stage("v8.syntax", 1),
            Stage(firstGroup, 2) with { VaGroupIndex = 0 },
            Stage(secondGroup, 3) with { VaGroupIndex = 1 },
            Stage(barrier, 4, firstGroup, secondGroup) with { IsVaBarrier = true },
            Stage(report, 5, partialReport ? ["v8.syntax", firstGroup] : ["v8.syntax", firstGroup, secondGroup]),
            Stage(cleanup, 6, "v8.syntax", firstGroup, secondGroup, barrier, report),
        };
        var graph = PipelineGraphLayout.Build(plan, expandedVa);
        var block = expandedVa ? barrier : "v8.test.va";
        Assert.Contains(new PipelineGraphEdge("v8.syntax", report), graph.Edges);
        Assert.Contains(new PipelineGraphEdge(report, cleanup), graph.Edges);
        if (partialReport)
        {
            Assert.Contains(new PipelineGraphEdge(firstGroup, report), graph.Edges);
            Assert.Contains(new PipelineGraphEdge(block, cleanup), graph.Edges);
            Assert.DoesNotContain(new PipelineGraphEdge(block, report), graph.Edges);
        }
        else
        {
            Assert.Contains(new PipelineGraphEdge(block, report), graph.Edges);
            Assert.DoesNotContain(new PipelineGraphEdge(block, cleanup), graph.Edges);
            Assert.DoesNotContain(new PipelineGraphEdge(firstGroup, report), graph.Edges);
            Assert.DoesNotContain(new PipelineGraphEdge(secondGroup, report), graph.Edges);
        }
    }

    private static PlannedStage[] SyntaxAlongsideSequentialVaPlan() => [
        Stage("v8.prepare", 0),
        Stage("v8.syntax", 1, "v8.prepare"),
        Stage("v8.test.yaxunit", 2, "v8.prepare"),
        Stage("v8.test.va.1", 3, "v8.prepare", "v8.test.yaxunit") with { VaGroupIndex = 0 },
        Stage("v8.test.va.2", 4, "v8.prepare", "v8.test.yaxunit") with { VaGroupIndex = 1 },
        Stage("v8.test.va.barrier", 5, "v8.test.va.1", "v8.test.va.2") with { IsVaBarrier = true },
        Stage("v8.cleanup", 6, "v8.prepare", "v8.syntax", "v8.test.yaxunit", "v8.test.va.1", "v8.test.va.2", "v8.test.va.barrier")
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SyntaxBranchDoesNotPassThroughSequentialVaCards(bool expandedVa)
    {
        // Production CLI includes mandatory prepare edges and the full terminal cleanup gate.
        var graph = PipelineGraphLayout.Build(SyntaxAlongsideSequentialVaPlan(), expandedVa);
        var syntax = graph.Nodes.Single(n => n.Id == "v8.syntax");
        var yaxunit = graph.Nodes.Single(n => n.Id == "v8.test.yaxunit");
        var firstVa = graph.Nodes.Single(n => n.Id == (expandedVa ? "v8.test.va.1" : "v8.test.va"));
        var cleanup = graph.Nodes.Single(n => n.Id == "v8.cleanup");
        Assert.Equal(yaxunit.Row, firstVa.Row);
        Assert.NotEqual(syntax.Row, firstVa.Row);
        Assert.Contains(new PipelineGraphEdge("v8.syntax", "v8.cleanup"), graph.Edges);
        Assert.DoesNotContain(graph.Edges, e => e.SourceId == "v8.syntax" && e.TargetId.StartsWith("v8.test.va", StringComparison.Ordinal));
        Assert.DoesNotContain(graph.Nodes, n => n.Layer > syntax.Layer && n.Layer < cleanup.Layer && n.Row == syntax.Row);
        if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
        {
            Sta.Run(() => {
                Directory.CreateDirectory(output);
                foreach (var width in new[] { 1024, 1366 })
                {
                    var view = new PipelineGraphView {
                        Plan = SyntaxAlongsideSequentialVaPlan().Select(s => s with { Name = s.Id switch {
                            "v8.prepare" => "Подготовка", "v8.syntax" => "Синтаксическая проверка",
                            "v8.test.yaxunit" => "YAxUnit", "v8.test.va.1" => "VA · группа 1",
                            "v8.test.va.2" => "VA · группа 2", "v8.test.va.barrier" => "Завершение VA",
                            _ => "Очистка" } }).ToArray(),
                        Width = width, Height = 400
                    };
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                    view.Measure(new(width, 400)); view.Arrange(new(0, 0, width, 400)); view.UpdateLayout();
                    if (expandedVa)
                    {
                        Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "toggle-va")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        view.UpdateLayout();
                    }
                    var bitmap = new RenderTargetBitmap(width, 400, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output, $"syntax-alongside-va-{expandedVa}-{width}.png")); encoder.Save(stream);
                }
            });
        }
    }

    [Fact]
    public void GraphLayersFollowNeedsNotYamlOrder()
    {
        var graph = PipelineGraphLayout.Build([
            Stage("report.publish", 1, "v8.syntax", "v8.test.va"),
            Stage("v8.prepare", 2), Stage("v8.syntax", 3, "v8.prepare"),
            Stage("v8.test.yaxunit", 4, "v8.prepare"), Stage("v8.test.va", 5, "v8.test.yaxunit")], false);
        Assert.Equal(0, graph.Nodes.Single(n => n.Id == "v8.prepare").Layer);
        Assert.Equal(1, graph.Nodes.Single(n => n.Id == "v8.syntax").Layer);
        Assert.Equal(2, graph.Nodes.Single(n => n.Id == "v8.test.va").Layer);
        Assert.Equal(3, graph.Nodes.Single(n => n.Id == "report.publish").Layer);
    }

    [Fact]
    public void CollapsedVaPreservesExternalEdgesAndFailure()
    {
        var stages = new[] { Stage("v8.prepare", 1),
            Stage("v8.test.va.1", 2, "v8.prepare") with { VaGroupIndex = 0 },
            Stage("v8.test.va.2", 3, "v8.prepare") with { VaGroupIndex = 1 },
            Stage("v8.test.va.barrier", 4, "v8.test.va.1", "v8.test.va.2") with { IsVaBarrier = true },
            Stage("report.publish", 5, "v8.test.va.barrier"), Stage("notify.send", 6, "report.publish"),
            Stage("v8.cleanup", 7, "report.publish", "notify.send", "v8.prepare") };
        var graph = PipelineGraphLayout.Build(stages, false);
        Assert.Contains(new PipelineGraphEdge("v8.prepare", "v8.test.va"), graph.Edges);
        Assert.Contains(new PipelineGraphEdge("v8.test.va", "report.publish"), graph.Edges);
        Assert.Contains(new PipelineGraphEdge("report.publish", "notify.send"), graph.Edges);
        Assert.Contains(new PipelineGraphEdge("notify.send", "v8.cleanup"), graph.Edges);
        Assert.DoesNotContain(new PipelineGraphEdge("v8.prepare", "v8.cleanup"), graph.Edges);
        var va = graph.Nodes.Single(n => n.Id == "v8.test.va");
        Assert.Equal(3, va.SourceIds.Count);
        Assert.Equal("test-failed", PipelineGraphLayout.AggregateState(va, [new("v8.test.va.1", null, "VA 1", "succeeded", 1, 1), new("v8.test.va.2", null, "VA 2", "test-failed", 1, 1)]));
        Assert.Contains(PipelineGraphLayout.Build(stages, true).Nodes, n => n.Id == "v8.test.va.2");
    }

    [Fact]
    public void CliPlanPreservesStructuredPredecessors()
    {
        var stage = Assert.Single(CliPlan.Parse("""{"nodes":[{"id":"v8.syntax","ordinal":0,"step":{"type":"built-in","kind":"v8.syntax"},"dependencies":[{"artifact":{"producer":"v8.prepare"}},{"pipeline-terminal":{"nodes":["exec.1"]}}]}]}"""));
        Assert.Equal(new[] { "v8.prepare", "exec.1" }, stage.PredecessorIds);
        Assert.Equal("Синтаксическая проверка", stage.Name);
    }

    [Fact]
    public void GraphRendersAt1024And1366WithoutListTabsOrParallelHint()
    {
        Sta.Run(() => {
            foreach (var width in new[] { 1024, 1366 })
            {
                var view = new PipelineGraphView {
                    Plan = [Stage("v8.prepare", 1), Stage("v8.syntax", 2, "v8.prepare"), Stage("v8.test.yaxunit", 3, "v8.prepare"), Stage("v8.test.va", 4, "v8.test.yaxunit"), Stage("report.publish", 5, "v8.syntax", "v8.test.va"), Stage("notify.send", 6, "report.publish"), Stage("v8.cleanup", 7, "notify.send", "report.publish")],
                    Stages = [new("v8.prepare", null, "Подготовка", "succeeded", 1, 30000), new("v8.syntax", null, "Syntax", "running", 1, 12000), new("v8.test.yaxunit", null, "YAxUnit", "running", 1, 12000)],
                    Width = width - 220, Height = 300
                };
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                view.Measure(new(width - 220, 300)); view.Arrange(new(0, 0, width - 220, 300)); view.UpdateLayout();
                Assert.Empty(Descendants(view).OfType<TabControl>());
                Assert.DoesNotContain(Descendants(view).OfType<TextBlock>(), t => t.Text.Contains("Параллельно: до", StringComparison.Ordinal));
                Assert.Equal(7, Descendants(view).OfType<Button>().Count(b => b.Tag is string));
                var scroll = Assert.Single(Descendants(view).OfType<ScrollViewer>());
                Assert.InRange(scroll.ScrollableWidth, 0, 1);
                Assert.InRange(scroll.ScrollableHeight, 0, 1);
                void Zoom(string label)
                {
                    Descendants(view).OfType<Button>().Single(b => Equals(b.ToolTip, label))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    view.UpdateLayout();
                }
                Zoom("Увеличить масштаб");
                Assert.True(scroll.ScrollableWidth > 0);
                Zoom("Уменьшить масштаб");
                Assert.InRange(scroll.ScrollableWidth, 0, 1);
                Zoom("Увеличить масштаб");
                Zoom("Вписать схему");
                Assert.InRange(scroll.ScrollableWidth, 0, 1);
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    Directory.CreateDirectory(output);
                    var bitmap = new RenderTargetBitmap(width - 220, 300, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output, $"pipeline-graph-{width}.png")); encoder.Save(stream);
                }
            }
        });
    }

    [Fact]
    public void GraphLiveUpdateKeepsSelectionScrollAndKeyboardTargets()
    {
        Sta.Run(() => {
            var plan = new[] { Stage("v8.prepare", 1), Stage("v8.syntax", 2, "v8.prepare"), Stage("v8.test.yaxunit", 3, "v8.prepare"), Stage("report.publish", 4, "v8.syntax", "v8.test.yaxunit") };
            var states = new ObservableCollection<StageNode> { new("v8.syntax", null, "Syntax", "running", 1, null), new("v8.test.yaxunit", null, "YAxUnit", "running", 1, null) };
            var view = new PipelineGraphView { Plan = plan, Stages = states, Width = 420, Height = 260 };
            view.Measure(new(420, 260)); view.Arrange(new(0, 0, 420, 260)); view.UpdateLayout();
            string? selected = null; view.StageSelected += (_, args) => selected = args.StageId;
            view.SelectStage("v8.syntax");
            var buttons = Descendants(view).OfType<Button>().ToArray();
            Assert.All(buttons, button => Assert.True(button.Focusable && button.IsTabStop));
            var syntax = buttons.Single(b => Equals(b.Tag, "v8.syntax"));
            var scroll = Descendants(view).OfType<ScrollViewer>().First();
            scroll.ScrollToHorizontalOffset(80); view.UpdateLayout(); var offset = scroll.HorizontalOffset;
            states[0] = new("v8.syntax", null, "Syntax", "succeeded", 1, 150);
            Assert.Equal("v8.syntax", selected);
            Assert.Equal("v8.syntax", view.SelectedStageId);
            Assert.Same(syntax, Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "v8.syntax")));
            Assert.Equal(offset, scroll.HorizontalOffset);
            Assert.Contains("Успешно", System.Windows.Automation.AutomationProperties.GetName(syntax));
        });
    }

    [Fact]
    public void ExpandedVanessaCompletionOpensTheFailedGroup()
    {
        Sta.Run(() => {
            const string barrier = "v8.test.va.barrier.vanessa-1";
            var stages = new ObservableCollection<StageNode> {
                new("vanessa-1", null, "VA", "infra-failed", 1, 100),
                new("vanessa-2", null, "VA", "running", 1, null),
                new(barrier, null, "Завершение", "waiting", 0, null)
            };
            var view = new PipelineGraphView {
                Plan = [Stage("vanessa-1", 0) with { VaGroupIndex = 0 },
                    Stage("vanessa-2", 1) with { VaGroupIndex = 1 },
                    Stage(barrier, 2, "vanessa-1", "vanessa-2") with { IsVaBarrier = true }],
                Stages = stages,
                Width = 700, Height = 300
            };
            string? opened = null;
            view.FailureRequested += (_, args) => opened = args.Id;
            view.Measure(new(700, 300)); view.Arrange(new(0, 0, 700, 300)); view.UpdateLayout();
            Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "toggle-va"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            view.UpdateLayout();
            var completion = Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, barrier));
            Assert.Contains("Ожидает", System.Windows.Automation.AutomationProperties.GetName(completion));
            Assert.Single(Descendants(view).OfType<Button>(), button =>
                button.Content is TextBlock text && text.Text == "Ошибка инфраструктуры");

            stages[1] = new("vanessa-2", null, "VA", "succeeded", 1, 200);
            stages[2] = new(barrier, null, "Завершение", "skipped", 0, null);
            var links = Descendants(view).OfType<Button>().Where(button =>
                button.Content is TextBlock text && text.Text == "Ошибка инфраструктуры").ToArray();
            Assert.Equal(2, links.Length);
            links[^1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("vanessa-1", opened);
        });
    }

    [Theory]
    [InlineData("infra-failed", 1)]
    [InlineData("infra-failed", 2)]
    [InlineData("test-failed", 2)]
    public void SyntaxErrorTextFitsInsideCard(string state, int attempt)
    {
        Sta.Run(() => {
            var view = new PipelineGraphView {
                Plan = [Stage("v8.syntax", 0) with { Name = "Синтаксическая проверка" }],
                Stages = [new("v8.syntax", null, "Синтаксическая проверка", state, attempt, 35000)],
                Width = 420, Height = 260, FontFamily = new FontFamily("Segoe UI"), FontSize = 14
            };
            view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
            view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
            view.Measure(new(420, 260)); view.Arrange(new(0, 0, 420, 260)); view.UpdateLayout();
            var button = Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "v8.syntax"));
            foreach (var text in Descendants(button).OfType<TextBlock>())
            {
                var bounds = text.TransformToAncestor(button).TransformBounds(new Rect(text.RenderSize));
                Assert.True(bounds.Top >= button.Padding.Top && bounds.Bottom <= button.ActualHeight - button.Padding.Bottom,
                    $"{text.Text}: {bounds} outside card height {button.ActualHeight}");
            }
            if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
            {
                Directory.CreateDirectory(output);
                var bitmap = new RenderTargetBitmap(420, 260, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(output, $"syntax-{state}-attempt-{attempt}.png")); encoder.Save(stream);
            }
        });
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}

public sealed class MultipleVanessaGraphTests
{
    [Theory]
    [InlineData("v8.test.va.barrier")]
    [InlineData("v8.test.va.barrier.vanessa-1")]
    public void SuccessfulTechnicalBarrierDoesNotMakeSkippedGroupsSuccessful(string barrierId)
    {
        PlannedStage Node(string id, int order, params string[] parents) => new(id, order, id, "") { PredecessorIds = parents };
        var plan = new[] { Node("vanessa-1", 1) with { VaGroupIndex = 0 }, Node("vanessa-2", 2) with { VaGroupIndex = 1 },
            Node(barrierId, 3, "vanessa-1", "vanessa-2") with { IsVaBarrier = true } };
        var stages = new[] { new StageNode("vanessa-1", null, "", "skipped", 0, null),
            new StageNode("vanessa-2", null, "", "skipped", 0, null), new StageNode(barrierId, null, "", "succeeded", 1, 0) };
        foreach (var expanded in new[] { false, true })
        {
            var graph = PipelineGraphLayout.Build(plan, expanded);
            var node = graph.Nodes.Single(n => n.SourceIds.Contains(barrierId));
            Assert.Equal("skipped", PipelineGraphLayout.AggregateState(node, stages, null, plan));
            Assert.Equal("skipped", PipelineGraphLayout.AggregateState(node, stages, ["vanessa-2", barrierId], plan));
            var mixed = new[] { new StageNode("vanessa-1", null, "", "succeeded", 1, 100), stages[1], stages[2] };
            Assert.Equal("skipped", PipelineGraphLayout.AggregateState(node, mixed, null, plan));
        }
        var collapsed = PipelineGraphLayout.Build(plan, false).Nodes.Single();
        Assert.Equal("not-selected", PipelineGraphLayout.AggregateState(collapsed, stages, [], plan));
        foreach (var (groupState, barrierState) in new[] { ("infra-failed", "skipped"), ("test-failed", "cancelled"), ("cancelled", "succeeded") })
        {
            var failed = new[] { new StageNode("vanessa-1", null, "", groupState, 1, 100), stages[1],
                new StageNode(barrierId, null, "", barrierState, 0, null) };
            foreach (var expanded in new[] { false, true })
            {
                var node = PipelineGraphLayout.Build(plan, expanded).Nodes.Single(n => n.SourceIds.Contains(barrierId));
                Assert.Equal(groupState, PipelineGraphLayout.AggregateState(node, failed, null, plan));
            }
        }
    }

    [Fact]
    public void ExpandedVanessaBlocksCollapseIndependentlyAndKeepTheirOwnStatus()
    {
        PlannedStage Node(string id, int order, params string[] parents) => new(id, order, id, "") { PredecessorIds = parents };
        var firstBarrier = "v8.test.va.barrier.basic";
        var secondBarrier = "v8.test.va.barrier.business";
        var plan = new[]
        {
            Node("prep", 1),
            Node("smoke", 2, "prep") with { VaGroupIndex = 0 },
            Node(firstBarrier, 3, "smoke") with { IsVaBarrier = true, Name = "Завершение Vanessa" },
            Node("sales", 4, "prep") with { VaGroupIndex = 1 },
            Node("returns", 5, "prep") with { VaGroupIndex = 2 },
            Node(secondBarrier, 6, "sales", "returns") with { IsVaBarrier = true, Name = "Завершение Vanessa" },
        };
        var graph = PipelineGraphLayout.Build(plan, new HashSet<string> { firstBarrier });
        Assert.Contains(graph.Nodes, node => node.Id == "smoke");
        Assert.DoesNotContain(graph.Nodes, node => node.Id == "sales");
        var second = Assert.Single(graph.Nodes, node => node.Id == secondBarrier);
        Assert.Equal("running", PipelineGraphLayout.AggregateState(second,
            [new("sales", null, "", "running", 1, null), new(secondBarrier, null, "", "waiting", 0, null),
                new(firstBarrier, null, "", "infra-failed", 1, 100)]));
        Assert.Equal("infra-failed", PipelineGraphLayout.AggregateState(second,
            [new("sales", null, "", "running", 1, null), new("returns", null, "", "infra-failed", 1, 100),
                new(secondBarrier, null, "", "waiting", 0, null)]));
    }
}
