using System.IO;
using System.Text.Json;
using System.Windows;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class GatewayMaskingTests
{
    private static readonly string[] Secrets = ["secret-first", "secret-second", "secret-gate", "secret-cf"];
    private const string Plan = """
        {"nodes":[
          {"id":"secret-first","ordinal":0,"step":{"type":"built-in","kind":"v8.syntax"},"dependencies":[]},
          {"id":"secret-second","ordinal":1,"step":{"type":"built-in","kind":"v8.test.yaxunit"},"dependencies":[]},
          {"id":"secret-gate","ordinal":2,"step":{"type":"gateway","phase":"result","inputs":["secret-first","secret-second"],
             "checked":["secret-first"],"yes":["secret-cf"],"no":[]},"dependencies":[{"pipeline-terminal":{"nodes":["secret-first","secret-second"]}}]},
          {"id":"secret-cf","ordinal":3,"step":{"type":"built-in","kind":"v8.make.cf"},"dependencies":[{"gateway":{"controller":"secret-gate","branch":"yes"}}]}
        ]}
        """;

    [Fact]
    public void PlanValidatesRawLinksBeforeMaskingDistinctGraphNodes()
    {
        var stages = CliPlan.Parse(Plan, Secrets);
        Assert.Equal(4, stages.Select(stage => stage.Id).Distinct().Count());
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(stages));
        Assert.Equal(stages.Take(2).Select(stage => stage.Id), stages[2].Gateway!.Inputs);
        Assert.Equal(stages[3].Id, Assert.Single(stages[2].Gateway!.Yes));
        Assert.Equal(stages[2].Id, stages[3].Route!.Controller);
        Assert.Contains(new PipelineGraphEdge(stages[2].Id, stages[3].Id, "yes"), PipelineGraphLayout.Build(stages, false).Edges);

        var invalid = Plan.Replace("\"controller\":\"secret-gate\"", "\"controller\":\"secret-first\"");
        Assert.Throws<JsonException>(() => CliPlan.Parse(invalid, Secrets));
    }

    [Fact]
    public void CatalogUsesMaskedGraphIdsAndRetainsRawCliSelection()
    {
        using var plan = JsonDocument.Parse(Plan);
        var nodes = plan.RootElement.GetProperty("nodes").EnumerateArray().Select(node => new
        {
            id = node.GetProperty("id"),
            ordinal = node.GetProperty("ordinal"),
            step = node.GetProperty("step"),
            va_group = (object?)null,
            edges = node.GetProperty("dependencies").EnumerateArray().Select(dependency => new { dependency }),
            required_ids = node.GetProperty("id").GetString() == "secret-cf" ? new[] { "secret-gate", "secret-first", "secret-second" } : []
        });
        var catalog = StageSelectionCatalog.Parse(JsonSerializer.Serialize(new
        {
            selection_catalog = new { fingerprint = new string('a', 64), nodes }
        }), Secrets);
        var selection = new StageSelectionState(catalog);
        selection.Clear();
        selection.SetChecked(catalog.Stages[3].Id, true);
        Assert.Equal(Secrets.Order(StringComparer.Ordinal), selection.SelectedSourceIds);
        Assert.Null(selection.ValidationError);
        selection.RestoreExact(["secret-first"]);
        Assert.Equal(catalog.Stages[0].Id, Assert.Single(selection.SelectedIds));
        Assert.Equal("secret-first", Assert.Single(selection.SelectedSourceIds));
        Assert.DoesNotContain("secret-", JsonSerializer.Serialize(catalog));
    }

    [Fact]
    public async Task ObservedGatewayHidesDecisionInputsAndKeepsRoutesConnected()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-gateway-masking-").FullName;
        try
        {
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), default);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "settings"), default);
            using var model = new RunViewModel(documents, environment);
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), Plan);
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), """
                {"version":1,"lifecycle":{"phase":"terminal"},"terminal_exit":"success","errors":[],
                 "states":{"secret-first":{"state":"succeeded"},"secret-second":{"state":"succeeded"},
                 "secret-gate":{"state":"succeeded"},"secret-cf":{"state":"succeeded"}},
                 "gateway_decisions":{"secret-gate":{"branch":"yes",
                   "inputs":{"secret-first":"succeeded","secret-second":"succeeded"},"targets":["secret-cf"]}}}
                """);

            await model.ObserveRemoteAsync(root, "develop", Secrets, default);
            Assert.Equal(4, model.Stages.Count);
            Assert.Equal(model.GraphPlan.Select(stage => stage.Id), model.Stages.Select(stage => stage.Id));
            var gate = Assert.Single(model.Stages, stage => stage.SourceId == "secret-gate");
            Assert.DoesNotContain("secret-", gate.GatewayDetails);
            Assert.Equal(2, gate.GatewayDecision!.Inputs.Count);
            Assert.Equal(model.GraphPlan[3].Id, Assert.Single(gate.GatewayDecision.Targets));
            Assert.Contains(new PipelineGraphEdge(gate.Id, model.GraphPlan[3].Id, "yes"),
                PipelineGraphLayout.Build(model.GraphPlan, false).Edges);
            Assert.Equal("secret-gate", model.CurrentRun!.Plan[2].Id);

            Sta.Run(() =>
            {
                var graph = new PipelineGraphView { Plan = model.GraphPlan, Stages = model.Stages.ToArray() };
                graph.Measure(new Size(1000, 420));
                graph.Arrange(new Rect(0, 0, 1000, 420));
                graph.UpdateLayout();
                string? selected = null;
                graph.StageSelected += (_, args) => selected = args.StageId;
                graph.SelectStage(gate.Id);
                Assert.Equal(gate.Id, graph.SelectedStageId);
                Assert.Equal("secret-gate", selected);
            });
        }
        finally { Directory.Delete(root, true); }
    }
}
