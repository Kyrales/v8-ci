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
    private static PlannedStage Stage(string id, int order, params string[] predecessors) =>
        new(id, order, id, "") { PredecessorIds = predecessors };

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
                Assert.Contains(Descendants(view).OfType<ScrollViewer>(), s => s.ScrollableWidth > 0);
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

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
