using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Polygon = System.Windows.Shapes.Polygon;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Tests;

public sealed class GatewayContractTests
{
    [Fact]
    public void WaitingForTheYesBranchDoesNotHideTheNoRoute()
    {
        var gate = new PlannedStage("gate", 1, "Gate", "") { Gateway = new("result", null, ["unit"], ["unit"], ["build"], ["notify"]) };
        var build = new PlannedStage("build", 2, "Build", "") { Route = new("gate", "yes") };
        var notify = new PlannedStage("notify", 3, "Notify", "") { Route = new("gate", "no"), PredecessorIds = ["build"] };
        var graph = PipelineGraphLayout.Build([gate, build, notify], false);
        Assert.Contains(new PipelineGraphEdge("gate", "notify", "no"), graph.Edges);
    }

    [Fact]
    public void NestedGatewayDoesNotHideTheDirectRouteFromTheSameOutput()
    {
        var outer = new PlannedStage("outer", 1, "Outer", "");
        var inner = new PlannedStage("inner", 2, "Inner", "") { Route = new("outer", "yes") };
        var build = new PlannedStage("build", 3, "Build", "") { Route = new("inner", "yes") };
        var notify = new PlannedStage("notify", 4, "Notify", "") { Route = new("outer", "yes"), PredecessorIds = ["build"] };

        var graph = PipelineGraphLayout.Build([outer, inner, build, notify], false);

        Assert.Contains(new PipelineGraphEdge("outer", "notify", "yes"), graph.Edges);
        Assert.Contains(new PipelineGraphEdge("inner", "build", "yes"), graph.Edges);
        Assert.Contains(new PipelineGraphEdge("build", "notify"), graph.Edges);
    }

    [Fact]
    public void ReadsConditionalLinksSeparately()
    {
        const string json = """
            {"nodes":[
              {"id":"unit","ordinal":0,"step":{"type":"built-in","kind":"v8.test.yaxunit"},"dependencies":[]},
              {"id":"gate","ordinal":1,"step":{"type":"gateway","name":"v8.make.cf","phase":"result","inputs":["unit"],"checked":["unit"],"yes":["build"],"no":[]},"dependencies":[{"pipeline-terminal":{"nodes":["unit"]}}]},
              {"id":"build","ordinal":2,"step":{"type":"built-in","kind":"v8.make.cf"},"dependencies":[{"gateway":{"controller":"gate","branch":"yes"}}]}
            ]}
            """;
        var stages = CliPlan.Parse(json);
        Assert.Equal("v8.make.cf", stages[1].Name);
        Assert.Equal("Сборка CF", stages[2].Name);
        Assert.Equal(["unit"], stages[1].Gateway!.Checked);
        Assert.Empty(stages[2].PredecessorIds);
        var edge = Assert.Single(PipelineGraphLayout.Build(stages, false).Edges, edge => edge.TargetId == "build");
        Assert.Equal("yes", edge.Branch);
    }
}

public sealed class GatewayDraftTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResultStartCannotAddAnotherExitFromAGatewayInput(bool withGateway)
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-result-start-").FullName;
        try
        {
            var yaml = Path.Combine(root, "v8ci.yaml");
            var gate = withGateway ? "- {id: gate, step: gateway, phase: result, needs: [unit], then: [build]}" : "";
            await File.WriteAllTextAsync(yaml, $$"""
                version: 2
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: unit, step: v8.test.yaxunit, needs: [prep]}
                      {{gate}}
                      - {id: build, step: v8.make.cf}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), yaml, CancellationToken.None);
            var draft = new PipelineDraft(new ConfigurationForm(documents, yaml, "orchestrator"), "ci");
            Assert.Equal(!withGateway, PipelineDraft.CanInsertAtResultStart(draft.Steps));
            if (withGateway)
            {
                Assert.Throws<InvalidOperationException>(() => draft.Insert("report.publish", PipelineDraft.ResultStart));
                Assert.Equal(["unit"], draft.ReadGateway("gate").Checked);
                Assert.DoesNotContain(draft.Steps, step => step.Kind == "report.publish");
            }
            else
            {
                var report = draft.Insert("report.publish", PipelineDraft.ResultStart);
                Assert.Equal(["unit"], draft.Steps.Single(step => step.Id == report).Needs);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyNoRemovesDependenciesReachableFromTheYesBranch(bool nested)
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-notify-only-no-").FullName;
        try
        {
            var yaml = Path.Combine(root, "v8ci.yaml");
            var gate = nested
                ? "- {id: first, step: gateway, phase: result, needs: [prep], then: [second]}\n" +
                  "      - {id: second, step: gateway, phase: result, needs: [command], else: [cf]}"
                : "- {id: first, step: gateway, phase: result, needs: [prep], then: [cf]}";
            await File.WriteAllTextAsync(yaml, $$"""
                version: 2
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: command, step: exec, command: example}
                      {{gate}}
                      - {id: cf, step: v8.make.cf}
                      - {id: cfe, step: v8.make.cfe, needs: [cf]}
                      - {id: notify, step: notify.send, needs: [cfe, command]}
                      - {id: cleanup, step: v8.cleanup}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), yaml, CancellationToken.None);
            var draft = new PipelineDraft(new ConfigurationForm(documents, yaml, "orchestrator"), "ci");
            draft.SetCommonContinuation("first", "notify", shared: false);
            Assert.Equal(["notify"], draft.ReadGateway("first").No);
            Assert.Equal(["command"], draft.Steps.Single(step => step.Id == "notify").Needs);
            if (nested) Assert.Equal(["cf"], draft.ReadGateway("second").No);
            Assert.Equal(["cf"], draft.Steps.Single(step => step.Id == "cfe").Needs);
            draft.Undo();
            Assert.Equal(["cfe", "command"], draft.Steps.Single(step => step.Id == "notify").Needs);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task NotificationCanChangeGatewaysAndDeletingItClearsTheRoute()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-notify-").FullName;
        try
        {
            var yaml = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(yaml, """
                version: 2
                infobase: {type: file}
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: first, step: gateway, phase: result, needs: [prep], then: [other], else: [notify]}
                      - {id: second, step: gateway, phase: result, needs: [prep], then: [build]}
                      - {id: other, step: v8.make.cfe}
                      - {id: build, step: v8.make.cf}
                      - {id: notify, step: notify.send, needs: [build]}
                      - {id: cleanup, step: v8.cleanup}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), yaml, CancellationToken.None);
            var draft = new PipelineDraft(new ConfigurationForm(documents, yaml, "orchestrator"), "ci");
            draft.SetCommonContinuation("second", "notify", shared: true);
            Assert.Empty(draft.ReadGateway("first").No);
            Assert.Empty(draft.ReadGateway("second").No);
            Assert.Equal(["build"], draft.Steps.Single(step => step.Id == "notify").Needs);
            draft.Undo();
            draft.SetCommonContinuation("second", "notify", shared: false);
            Assert.Empty(draft.ReadGateway("first").No);
            Assert.Equal(["notify"], draft.ReadGateway("second").No);
            Assert.Empty(draft.Steps.Single(step => step.Id == "notify").Needs);
            draft.SetCommonContinuation("second", "notify", shared: true);
            Assert.Empty(draft.ReadGateway("second").No);
            Assert.Equal(["build"], draft.Steps.Single(step => step.Id == "notify").Needs);
            draft.SetCommonContinuation("second", "notify", shared: false);
            draft.Remove("notify");
            Assert.Empty(draft.ReadGateway("second").No);
            Assert.Equal(["build"], draft.ReadGateway("second").Yes);
            draft.Remove("other");
            Assert.Empty(draft.ReadGateway("first").Yes);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MovingSonarAfterYaxunitUpdatesTheRouteToAllure()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-move-").FullName;
        try
        {
            var yaml = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(yaml, """
                version: 2
                infobase: {type: file}
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: syntax, step: v8.syntax, needs: [prep]}
                      - {id: gate, step: gateway, phase: checks, needs: [syntax], then: [unit]}
                      - {id: unit, step: v8.test.yaxunit}
                      - {id: sonar, step: sonar.scan}
                      - {id: report, step: report.publish}
                      - {id: result, step: gateway, phase: result, needs: [prep], then: [build]}
                      - {id: build, step: v8.make.cf, needs: [report]}
                      - {id: notify, step: notify.send, needs: [build]}
                      - {id: cleanup, step: v8.cleanup}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), yaml, CancellationToken.None);
            var draft = new PipelineDraft(new ConfigurationForm(documents, yaml, "orchestrator"), "ci");
            draft.Move("sonar", "unit");
            Assert.Equal(["unit"], draft.Steps.Single(step => step.Id == "sonar").Needs);
            Assert.Equal(["sonar"], draft.Steps.Single(step => step.Id == "report").Needs);
            Assert.Equal(["unit"], draft.ReadGateway("gate").Yes);
            Assert.Throws<InvalidOperationException>(() => draft.Move("sonar", "syntax"));
            Assert.Equal(["unit"], draft.Steps.Single(step => step.Id == "sonar").Needs);
            draft.Undo();
            Assert.Empty(draft.Steps.Single(step => step.Id == "sonar").Needs);
            Assert.Empty(draft.Steps.Single(step => step.Id == "report").Needs);

            draft.Move("sonar", "unit");
            var va = draft.Insert("v8.test.va", "sonar");
            Assert.Equal(["sonar"], draft.Steps.Single(step => step.Id == va).Needs);
            draft.Move(va, "unit");
            Assert.Equal(["unit"], draft.Steps.Single(step => step.Id == va).Needs);
            Assert.Contains(va, draft.Steps.Single(step => step.Id == "sonar").Needs);
            Assert.Equal(["unit"], draft.ReadGateway("gate").Yes);
            draft.Move("unit", va);
            Assert.Contains("unit", draft.Steps.Single(step => step.Id == "sonar").Needs);
            draft.Move("notify", "report");
            Assert.Contains("build", draft.Steps.Single(step => step.Id == "notify").Needs);
            Assert.DoesNotContain("notify", draft.Steps.Single(step => step.Id == "build").Needs);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GatewayInputEditsPreserveWhatMustSucceed()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-inputs-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Config", "pipeline-gateway.yaml"), path);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), path, CancellationToken.None);
            var draft = new PipelineDraft(new ConfigurationForm(documents, path, "orchestrator"), "ci");
            var added = draft.InsertGateway(null, 2);
            draft.Move(added, "report", 2);
            Assert.Equal(["report"], draft.ReadGateway(added).Checked);
            draft.Move(added, "va", 2);
            Assert.Equal(["report", "va"], draft.ReadGateway(added).Checked);
            draft.SetGateway(added, draft.ReadGateway(added) with { Checked = ["va"] });
            draft.Remove("va");
            Assert.Empty(draft.ReadGateway(added).Checked);
            draft.Undo();
            draft.Remove("unit");
            Assert.Equal(["prep"], draft.ReadGateway("gate1").Needs);
            Assert.Equal(["prep"], draft.ReadGateway("gate1").Checked);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ParallelStageJoinsTheConditionOnlyWhenAllInputsMustSucceed()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-parallel-input-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            const string yaml = """
                version: 2
                infobase: {type: file}
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: unit, step: v8.test.yaxunit, needs: [prep]}
                      - {id: gate, step: gateway, phase: result, needs: [unit], then: [build]}
                      - {id: build, step: v8.make.cf}
                """;
            await File.WriteAllTextAsync(path, yaml);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), path, CancellationToken.None);
            var draft = new PipelineDraft(new ConfigurationForm(documents, path, "orchestrator"), "ci");
            var sonar = draft.Insert("sonar.scan", PipelineDraft.CloneRoot);
            Assert.Equal(["unit", sonar], draft.ReadGateway("gate").Checked);
            draft.SetGateway("gate", draft.ReadGateway("gate") with { Checked = ["unit"] });
            var command = draft.Insert("exec", PipelineDraft.CloneRoot);
            Assert.Contains(command, draft.ReadGateway("gate").Needs);
            Assert.Equal(["unit"], draft.ReadGateway("gate").Checked);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RemovingGatewayWiresOldInputsToBranchStartsAndCanUndo()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-").FullName;
        try
        {
            var yaml = Path.Combine(root, "v8ci.yaml");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Config", "pipeline-gateway.yaml"), yaml);
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, yaml, CancellationToken.None, Path.Combine(root, "recovery"));
            var draft = new PipelineDraft(new ConfigurationForm(documents, yaml, "orchestrator"), "ci");
            Assert.Equal(["unit"], draft.ReadGateway("gate1").Checked);
            draft.SetGateway("gate1", draft.ReadGateway("gate1") with { Checked = [] });
            Assert.Empty(draft.ReadGateway("gate1").Checked);
            Assert.Contains(FieldValidation.Validate(documents), error => error.ToString().Contains("success_of"));
            draft.Undo();
            Assert.Throws<InvalidOperationException>(() => draft.Insert("sonar.scan", "unit"));
            Assert.Throws<InvalidOperationException>(() => draft.Insert("sonar.scan", "gate1"));
            Assert.Equal(["unit"], draft.ReadGateway("gate1").Needs);
            Assert.Equal(["unit"], draft.ReadGateway("gate1").Checked);
            Assert.False(draft.CanUndo);
            draft.Remove("gate1");
            Assert.Equal(["unit"], draft.Steps.Single(step => step.Id == "va").Needs);
            Assert.Equal(["va"], draft.Steps.Single(step => step.Id == "report").Needs);
            draft.Undo();
            Assert.Equal(["va"], draft.ReadGateway("gate1").Yes);
            draft.Redo();
            Assert.DoesNotContain(draft.Steps, step => step.Id == "gate1");
        }
        finally { Directory.Delete(root, true); }
    }
}

public sealed class GatewayRunTests
{
    [Fact]
    public Task CanSelectGatewayDirectlyInPartialRun() => Sta.RunAsync(() =>
    {
        PlannedStage[] plan =
        [
            new("unit", 1, "YAxUnit", ""),
            new("gate", 2, "Допуск", "")
            {
                Gateway = new("result", null, ["unit"], ["unit"], ["build"], []),
                PredecessorIds = ["unit"], RequiredIds = ["unit"]
            },
            new("build", 3, "Сборка CF", "") { Route = new("gate", "yes") }
        ];
        var selection = new StageSelectionState(new(new string('a', 64), plan));
        selection.Clear();
        var view = new V8Ci.Gui.Views.PipelineGraphView { Plan = plan, Selection = selection };
        view.Measure(new Size(1080, 360));
        view.Arrange(new Rect(0, 0, 1080, 360));
        view.UpdateLayout();
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(view);
        var matches = new List<CheckBox>();
        while (pending.TryDequeue(out var item))
        {
            if (item is CheckBox { Tag: "gate" } check) matches.Add(check);
            foreach (var child in LogicalTreeHelper.GetChildren(item).OfType<DependencyObject>()) pending.Enqueue(child);
        }
        var checkbox = Assert.Single(matches);
        Assert.Equal(Visibility.Visible, checkbox.Visibility);
        Assert.True(checkbox.IsEnabled);
        Assert.IsType<Canvas>(checkbox.Parent);
        checkbox.IsChecked = true;
        checkbox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.Equal(["gate", "unit"], selection.SelectedIds);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RunConnectorsTouchTheGatewayAndBypassTheOtherBranch() => Sta.RunAsync(() =>
    {
        var plan = new PlannedStage[]
        {
            new("syntax", 0, "Синтаксическая проверка", "") { Kind = "v8.syntax" },
            new("gate", 1, "Шлюз", "") { PredecessorIds = ["syntax"], Gateway = new("checks", null, ["syntax"], ["syntax"], ["unit"], ["report"]) },
            new("unit", 2, "YAxUnit", "") { Kind = "v8.test.yaxunit", Route = new("gate", "yes") },
            new("report", 3, "Отчеты Allure", "") { Kind = "report.publish", PredecessorIds = ["unit"], Route = new("gate", "no") }
        };
        var view = new V8Ci.Gui.Views.PipelineGraphView { Plan = plan };
        view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
        view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
        view.Foreground = Brushes.White;
        view.Measure(new Size(1080, 360));
        view.Arrange(new Rect(0, 0, 1080, 360));
        view.UpdateLayout();
        if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
            RunDesignReviewTests.Capture(view, output, "run-gateway-connectors", 1080, 1);
        var canvas = Assert.IsType<Canvas>(Assert.IsType<ScrollViewer>(
            LogicalDescendants(view).OfType<ScrollViewer>().Single(scroll => scroll.Content is Canvas)).Content);
        var gateway = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "gate"));
        var unit = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "unit"));
        var report = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "report"));
        var diamond = Assert.IsType<Grid>(Assert.IsType<StackPanel>(gateway.Content).Children[1]);
        var arrows = canvas.Children.OfType<Polygon>().Select(arrow => arrow.Points[0]).ToArray();
        var center = diamond.TranslatePoint(new Point(24, 24), canvas);
        Assert.True(arrows.Any(end => Math.Abs(end.X - (center.X - 23)) < 1 && Math.Abs(end.Y - center.Y) < 1),
            $"Diamond center: {center}; arrow tips: {string.Join(" | ", arrows)}");
        var paths = canvas.Children.OfType<System.Windows.Shapes.Path>()
            .Select(path => Assert.IsType<PathGeometry>(path.Data).Figures[0]).ToArray();
        var input = Assert.Single(paths, figure => figure.Segments[^1] is LineSegment segment &&
            Math.Abs(segment.Point.X - (center.X - 23)) < 1);
        AssertFlat(input, center.Y);
        var yes = Assert.Single(paths, figure => figure.Segments[^1] is LineSegment segment &&
            segment.Point.X == Canvas.GetLeft(unit));
        AssertFlat(yes, center.Y);
        var bypass = Assert.Single(paths, figure => Math.Abs(figure.StartPoint.X - center.X) < 1 &&
            figure.Segments[^1] is LineSegment segment && segment.Point.X == Canvas.GetLeft(report));
        Assert.InRange(bypass.StartPoint.Y, center.Y + 22, center.Y + 24);
        Assert.Contains(bypass.Segments.OfType<LineSegment>(), segment => segment.Point.X > Canvas.GetLeft(unit) + unit.Width &&
            segment.Point.Y > Canvas.GetTop(unit) + unit.Height + 15);
        var noLine = canvas.Children.OfType<System.Windows.Shapes.Path>().Single(path =>
            ReferenceEquals(Assert.IsType<PathGeometry>(path.Data).Figures[0], bypass));
        var yesLine = canvas.Children.OfType<System.Windows.Shapes.Path>().Single(path =>
            ReferenceEquals(Assert.IsType<PathGeometry>(path.Data).Figures[0], yes));
        Assert.Null(noLine.StrokeDashArray);
        view.Stages =
        [
            new StageNode("gate", null, "Шлюз", "succeeded", 0, null)
                { GatewayDecision = new("no", new Dictionary<string, string> { ["syntax"] = "test-failed" }, ["report"]) },
            new StageNode("unit", null, "YAxUnit", "skipped", 0, null) { SkipReason = "Шлюз выбрал выход «Нет»." }
        ];
        Assert.Contains("Шлюз выбрал выход «Нет».", Assert.IsType<string>(unit.ToolTip));
        Assert.Null(noLine.StrokeDashArray);
        Assert.NotEmpty(yesLine.StrokeDashArray);
        Assert.True(noLine.StrokeThickness > yesLine.StrokeThickness);
        if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } selectedOutput)
        {
            view.UpdateLayout();
            RunDesignReviewTests.Capture(view, selectedOutput, "run-gateway-connectors-no", 1080, 1);
        }
        view.Plan =
        [
            plan[0],
            plan[1] with { Gateway = new("checks", null, ["syntax"], ["syntax"], ["unit"], ["report"]) },
            plan[3] with { Order = 2, PredecessorIds = [], Route = new("gate", "no") },
            plan[2] with { Order = 3 }
        ];
        var adjacentBranches = canvas.Children.OfType<System.Windows.Shapes.Path>().Skip(1)
            .Select(path => Assert.IsType<PathGeometry>(path.Data).Figures[0]).ToArray();
        Assert.Equal(2, adjacentBranches.Length);
        Assert.NotEqual(BendX(adjacentBranches[0]), BendX(adjacentBranches[1]));
        var emptyBranch = V8Ci.Gui.Runs.PipelineGraphLayout.Build(
            [plan[0], plan[1] with { Gateway = plan[1].Gateway! with { No = [] } }, plan[2],
             plan[3] with { Kind = "release.publish", Route = null }], false);
        Assert.DoesNotContain(emptyBranch.Edges, edge => edge.SourceId == "gate" && edge.TargetId == "report");
        Assert.Contains(emptyBranch.Edges, edge => edge.SourceId == "unit" && edge.TargetId == "report");
        if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } multiRowOutput)
        {
            view.UpdateLayout();
            RunDesignReviewTests.Capture(view, multiRowOutput, "run-gateway-reversed-rows", 1080, 1);
        }
        return Task.CompletedTask;

        static double BendX(PathFigure figure) => figure.Segments.OfType<QuadraticBezierSegment>().Last().Point1.X;

        static void AssertFlat(PathFigure figure, double y)
        {
            Assert.InRange(figure.StartPoint.Y, y - 1, y + 1);
            var line = Assert.IsType<LineSegment>(Assert.Single(figure.Segments));
            Assert.InRange(line.Point.Y, y - 1, y + 1);
        }

        static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var nested in LogicalDescendants(child)) yield return nested;
            }
        }
    });

    [Fact]
    public void NullOptionalGatewayJournalFieldsAreAbsent()
    {
        using var run = System.Text.Json.JsonDocument.Parse("""{"gateway_decisions":null,"stage":{"reason":null}}""");
        Assert.Null(GatewayResult.Read(run.RootElement, "unit", "succeeded"));
        Assert.Null(V8Ci.Gui.Runs.ObservedStage.ReadSkipReason(run.RootElement.GetProperty("stage")));
    }

    [Fact]
    public Task UsesTheSameBpmnSymbolInTheDesignerAndRun() => Sta.RunAsync(() =>
    {
        var icon = V8Ci.Gui.Views.GatewayVisual.Icon(20);
        var designer = Assert.IsType<System.Windows.Controls.Grid>(icon.Child);
        var designerPaths = designer.Children.Cast<System.Windows.Shapes.Path>().ToArray();
        Assert.Equal(2, designerPaths.Length);

        foreach (var (state, branch) in new[] { ("waiting", (string?)null), ("skipped", null), ("succeeded", "yes"), ("succeeded", "no") })
        {
            var stage = new StageNode("gate", null, "Проверка результата", state, 0, null)
            {
                GatewayDecision = branch is null ? null : new(branch, new Dictionary<string, string>(), [])
            };
            var visual = Assert.IsType<System.Windows.Controls.StackPanel>(V8Ci.Gui.Views.GatewayVisual.Create(stage));
            var diamond = Assert.IsType<System.Windows.Controls.Grid>(visual.Children[1]);
            Assert.Equal(48d, diamond.Width);
            Assert.Equal(48d, diamond.Height);
            var runPaths = diamond.Children.Cast<System.Windows.Shapes.Path>().ToArray();
            Assert.Equal(2, runPaths.Length);
            Assert.Same(designerPaths[0].Data, runPaths[0].Data);
            Assert.Same(designerPaths[1].Data, runPaths[1].Data);
        }
        return Task.CompletedTask;
    });
}
