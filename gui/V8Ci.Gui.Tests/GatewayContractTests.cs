using System.IO;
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
    public void ReadsConditionalLinksSeparately()
    {
        const string json = """
            {"nodes":[
              {"id":"unit","ordinal":0,"step":{"type":"built-in","kind":"v8.test.yaxunit"},"dependencies":[]},
              {"id":"gate","ordinal":1,"step":{"type":"gateway","phase":"result","inputs":["unit"],"checked":["unit"],"yes":["build"],"no":[]},"dependencies":[{"pipeline-terminal":{"nodes":["unit"]}}]},
              {"id":"build","ordinal":2,"step":{"type":"built-in","kind":"v8.make.cf"},"dependencies":[{"gateway":{"controller":"gate","branch":"yes"}}]}
            ]}
            """;
        var stages = CliPlan.Parse(json);
        Assert.Equal("gate", stages[1].Name);
        Assert.Equal(["unit"], stages[1].Gateway!.Checked);
        Assert.Empty(stages[2].PredecessorIds);
        var edge = Assert.Single(PipelineGraphLayout.Build(stages, false).Edges, edge => edge.TargetId == "build");
        Assert.Equal("yes", edge.Branch);
    }
}

public sealed class GatewayDraftTests
{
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
            var added = draft.Insert("sonar.scan", "unit");
            Assert.Contains(added, draft.ReadGateway("gate1").Needs);
            Assert.Equal(["unit"], draft.ReadGateway("gate1").Checked);
            draft.Undo();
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
    public Task UsesTheAgreedDiamondSize() => Sta.RunAsync(() =>
    {
        var stage = new StageNode("gate", null, "Проверка результата", "waiting", 0, null);
        var visual = Assert.IsType<System.Windows.Controls.StackPanel>(V8Ci.Gui.Views.GatewayVisual.Create(stage));
        var diamond = Assert.IsType<System.Windows.Controls.Grid>(visual.Children[1]);
        Assert.Equal(48d, diamond.Width);
        Assert.Equal(48d, diamond.Height);
        Assert.Null(stage.GatewayDecision);
        return Task.CompletedTask;
    });
}
