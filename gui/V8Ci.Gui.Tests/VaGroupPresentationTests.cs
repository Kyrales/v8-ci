using System.IO;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Tests;

public sealed class VaGroupPresentationTests
{
    private const string Plan = """
        {"nodes":[
          {"id":"v8.test.va.1","ordinal":1,"step":{"type":"built-in","kind":"v8.test.va"},"va_group":{"index":0,"selection":{"tag":["sales","stock"],"untag":["slow"]},"database":"ci_va_1"},"dependencies":[]},
          {"id":"v8.test.va.2","ordinal":2,"step":{"type":"built-in","kind":"v8.test.va"},"va_group":{"index":1,"selection":{"tag":[],"untag":["sales"]},"database":"ci_va_2"},"dependencies":[]},
          {"id":"v8.test.va.barrier","ordinal":3,"step":{"type":"va-barrier"},"dependencies":[{"pipeline-terminal":{"nodes":["v8.test.va.1","v8.test.va.2"]}}]}
        ]}
        """;

    [Fact]
    public void PlanGroupsHaveSeparateNamesFiltersAndDatabases()
    {
        var stages = CliPlan.Parse(Plan);
        Assert.Equal("Vanessa · группа 1", stages[0].Name);
        Assert.Contains("sales, stock", stages[0].GroupDetails);
        Assert.Contains("slow", stages[0].GroupDetails);
        Assert.Contains("ci_va_1", stages[0].GroupDetails);
        Assert.Equal("Завершение Vanessa", stages[2].Name);
        Assert.True(stages[2].IsVaBarrier);
        var masked = CliPlan.Parse(Plan, ["ci_va_1"]);
        Assert.DoesNotContain("ci_va_1", masked[0].GroupDetails);
    }

    [Fact]
    public async Task RunHistoryShowsGroupOutcomesAttemptsAndConfirmedEmptySelection()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-va-history-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), Plan);
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), """
                {"version":1,"lifecycle":{"phase":"terminal"},"terminal_exit":"test",
                 "runner_identity":{"image_id":"sha256:runner"},
                 "states":{"v8.test.va.1":{"state":"test-failed"},"v8.test.va.2":{"state":"succeeded"},"v8.test.va.barrier":{"state":"test-failed"}},
                 "attempt_history":{"v8.test.va.1":[{"attempt":1,"outcome":"test-failed","duration_ms":100}],"v8.test.va.2":[{"attempt":1,"outcome":"infra-failed","duration_ms":100},{"attempt":2,"outcome":"succeeded","duration_ms":200}]},
                 "test_statistics":{"v8.test.va.1":{"total":1,"passed":0,"failed":1,"skipped":0,"errors":0},"v8.test.va.2":{"total":0,"passed":0,"failed":0,"skipped":0,"errors":0}},
                 "va_group_executions":{"v8.test.va.1":[{"attempt":1,"database":"ci_va_1","container":"owned-va-1","empty_selection":false}],"v8.test.va.2":[{"attempt":1,"database":"ci_va_2","container":"owned-va-2-attempt-1","empty_selection":false},{"attempt":2,"database":"ci_va_2","container":"owned-va-2-attempt-2","empty_selection":true}]}}
                """
            );
            var run = await new RunReader().ReadAsync(root, CancellationToken.None);
            Assert.False(run.IsStale);
            Assert.True(run.VaGroupsParallel);
            var nodes = StageGraph.Build(run, false);
            Assert.Equal("tests", nodes[0].Parent);
            Assert.Null(nodes[2].Parent);
            Assert.Contains("owned-va-2-attempt-2", nodes[1].DetailsText);
            Assert.Equal("Попытка 2", nodes[1].AttemptText);
            var summary = ResultSummary.TestResults(run);
            Assert.Contains("Vanessa · группа 1", summary);
            Assert.Contains("ci_va_1", summary);
            Assert.DoesNotContain("owned-va-1", summary);
            Assert.DoesNotContain("Контейнер:", summary);
            Assert.Contains("Отбор пуст: 0 сценариев", summary);
            Assert.DoesNotContain("Завершение Vanessa", summary);
            var local = StageGraph.Build(run with { VaGroupsParallel = false }, false);
            Assert.All(local, node => Assert.Null(node.Parent));
        }
        finally {Directory.Delete(root, true);}
    }
    [Theory]
    [InlineData("null", "owned-va", false, 0, false)]
    [InlineData("{}", "", false, 0, true)]
    [InlineData("{}", "owned-va", true, 1, true)]
    public async Task InvalidExecutionMetadataIsRejectedAndNullIdentityRemainsReadable(
        string identity, string container, bool empty, int total, bool stale)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-va-metadata-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), Plan);
            var record = new System.Text.Json.Nodes.JsonObject
            {
                ["version"] = 1,
                ["lifecycle"] = System.Text.Json.Nodes.JsonNode.Parse("{\"phase\":\"terminal\"}"),
                ["terminal_exit"] = "success",
                ["runner_identity"] = System.Text.Json.Nodes.JsonNode.Parse(identity),
                ["states"] = System.Text.Json.Nodes.JsonNode.Parse("{\"v8.test.va.1\":{\"state\":\"succeeded\"}}"),
                ["test_statistics"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["v8.test.va.1"] = new System.Text.Json.Nodes.JsonObject
                    { ["total"] = total, ["passed"] = total, ["failed"] = 0, ["skipped"] = 0, ["errors"] = 0 }
                },
                ["va_group_executions"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["v8.test.va.1"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                    { ["attempt"] = 1, ["database"] = "ci_va_1", ["container"] = container, ["empty_selection"] = empty })
                }
            };
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), record.ToJsonString());
            var run = await new RunReader().ReadAsync(root, CancellationToken.None);
            Assert.Equal(stale, run.IsStale);
        }
        finally { Directory.Delete(root, true); }
    }

}
