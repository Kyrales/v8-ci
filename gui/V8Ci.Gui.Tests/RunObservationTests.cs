using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Tests;

public sealed class RunObservationTests
{
    [Fact]
    public async Task OldFailedRunClockUsesLastStageLogInsteadOfLaterReconciliation()
    {
        await WithFixture(async root=>
        {
            var start=DateTimeOffset.Parse("2026-11-30T09:20:35+03:00");
            var runPath=Path.Combine(root,"run.json");var run=JsonNode.Parse(await File.ReadAllTextAsync(runPath))!;
            run["lifecycle"]=JsonNode.Parse("{\"phase\":\"cleanup-pending\"}");run["terminal_exit"]="infra";
            run["started_unix_ms"]=start.ToUnixTimeMilliseconds();run["duration_ms"]=0;
            run["stage_logs"]=JsonSerializer.SerializeToNode(new Dictionary<string,object>{["v8.test.yaxunit"]=new
                {step_id="v8.test.yaxunit",plan_position=0,relative_path="stage.log",lifecycle="active",started_unix_ms=start.ToUnixTimeMilliseconds()}});
            await File.WriteAllTextAsync(runPath,run.ToJsonString());await File.WriteAllTextAsync(Path.Combine(root,"stage.log"),"failure");
            File.SetLastWriteTimeUtc(Path.Combine(root,"stage.log"),start.AddSeconds(97).UtcDateTime);
            File.SetLastWriteTimeUtc(runPath,start.AddHours(1).UtcDateTime);
            var observation=await new RunReader().ReadAsync(root,CancellationToken.None);
            Assert.False(observation.IsStale);
            Assert.Equal(start.AddSeconds(97),observation.ExecutionEnd);
            var stage=StageGraph.Build(observation,false).Single(node=>node.Id=="v8.test.yaxunit");
            Assert.Equal(97000L,StageGraph.ElapsedMilliseconds([stage],start.AddHours(2)));
        });
    }

    [Fact]
    public async Task SelectedRunKeepsFullGraphAndMarksUnselectedNodes()
    {
        await WithFixture(async root =>
        {
            var planPath = Path.Combine(root, "plan.json"); var runPath = Path.Combine(root, "run.json");
            var plan = JsonNode.Parse(await File.ReadAllTextAsync(planPath))!;
            var full = plan["nodes"]!.AsArray().Select(node => node!.DeepClone()).ToArray();
            var fingerprint = new string('a', 64);
            plan["selection_catalog"] = JsonSerializer.SerializeToNode(new { fingerprint, nodes = full.Select(node => new {
                id = node["id"]!.GetValue<string>(), ordinal = node["ordinal"]!.GetValue<int>(), step = node["step"], va_group = (object?)null,
                edges = Array.Empty<object>(), required_ids = Array.Empty<string>() }) });
            plan["nodes"] = new JsonArray(full[0].DeepClone());
            var run = JsonNode.Parse(await File.ReadAllTextAsync(runPath))!;
            run["states"] = JsonNode.Parse("{\"v8.test.yaxunit\":{\"state\":\"succeeded\"}}");
            run["selection"] = JsonSerializer.SerializeToNode(new { mode = "subset", ids = new[] { "v8.test.yaxunit" }, catalog_fingerprint = fingerprint });
            await File.WriteAllTextAsync(planPath, plan.ToJsonString()); await File.WriteAllTextAsync(runPath, run.ToJsonString());
            var observation = await new RunReader().ReadAsync(root, CancellationToken.None);
            Assert.False(observation.IsStale); Assert.Equal(3, observation.Plan.Count);
            Assert.Equal("not-selected", StageGraph.Build(observation, false).Single(node => node.Id == "v8.test.va").State);
            run["selection"]!["catalog_fingerprint"] = new string('b', 64);
            await File.WriteAllTextAsync(runPath, run.ToJsonString());
            Assert.True((await new RunReader().ReadAsync(root, CancellationToken.None)).IsStale);
        });
    }
    [Fact]
    public async Task PreflightWithoutPlanIsFreshAndTransitionsToStages()
    {
        await WithFixture(async root =>
        {
            var runPath = Path.Combine(root, "run.json"); var planPath = Path.Combine(root, "plan.json");
            var originalRun = await File.ReadAllTextAsync(runPath); var originalPlan = await File.ReadAllTextAsync(planPath);
            var initial = """{"version":1,"plan_written":false,"lifecycle":{"phase":"running"},"states":{},"terminal_exit":null}""";
            await File.WriteAllTextAsync(runPath, initial); File.Delete(planPath);
            var reader = new RunReader();
            var preparing = await reader.ReadAsync(root, CancellationToken.None);
            Assert.False(preparing.IsStale); Assert.Equal("running", preparing.State); Assert.Empty(preparing.Plan);
            await File.WriteAllTextAsync(planPath, originalPlan); await File.WriteAllTextAsync(runPath, originalRun);
            var running = await reader.ReadAsync(root, CancellationToken.None);
            Assert.False(running.IsStale); Assert.NotEmpty(running.Stages);
            await File.WriteAllTextAsync(runPath, initial.Replace("\"version\":1", "\"version\":4")); File.Delete(planPath);
            var stale = await reader.ReadAsync(root, CancellationToken.None);
            Assert.True(stale.IsStale); Assert.Equal(running.Stages, stale.Stages);
        });
    }

    [Fact]
    public async Task HistoryMetadataUsesTheValidatedRunSnapshot()
    {
        await WithFixture(async root =>
        {
            var path = Path.Combine(root, "run.json");
            var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            json["started_unix_ms"] = 1700000000000L; json["duration_ms"] = 42000; json["profile"] = "server";
            await File.WriteAllTextAsync(path, json.ToJsonString());
            var observation = await new RunReader().ReadAsync(root, CancellationToken.None);
            Assert.False(observation.IsStale);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000000000L), observation.StartedAt);
            Assert.Equal(42000L, observation.DurationMs); Assert.Equal("server", observation.Profile);
            json["started_unix_ms"] = long.MaxValue;
            await File.WriteAllTextAsync(path, json.ToJsonString());
            Assert.True((await new RunReader().ReadAsync(root, CancellationToken.None)).IsStale);
        });
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task MissingPlanIsAllowedOnlyForTerminalPreflightFailure(bool planWritten, bool stale)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-no-plan-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), JsonSerializer.Serialize(new
            {
                version = 6, plan_written = planWritten, lifecycle = new { phase = "terminal" }, terminal_exit = "infra",
                states = new { }, artifacts = new { }, errors = new[] { new { code = "preflight.executor", message = "invalid runner version envelope" } }
            }));
            var run = await new RunReader().ReadAsync(root, CancellationToken.None);
            Assert.Equal(stale, run.IsStale);
            if (!stale) { Assert.Empty(run.Plan); Assert.Equal("invalid runner version envelope", Assert.Single(run.Issues).Message); }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LogSeekCannotExposeSecretSuffixWithoutRedactionContext()
    {
        var path = Path.Combine(Path.GetTempPath(), "v8-ci-log-seek-" + Guid.NewGuid());
        try
        {
            await File.WriteAllTextAsync(path, "private-canary");
            var reader = new LogReader(["private-canary"]);
            await Assert.ThrowsAsync<IOException>(() => reader.ReadPageAsync(path, 8, 128, CancellationToken.None, completed: true));
            var page = await reader.ReadPageAsync(path, 0, 128, CancellationToken.None, completed: true);
            Assert.Equal("[скрыто]", page.Text);
        }
        finally { File.Delete(path); }
    }
    [Fact]
    public async Task JournalGenerationCannotMoveBackwards()
    {
        await WithFixture(async root =>
        {
            var reader = new RunReader();
            var before = await reader.ReadAsync(root, CancellationToken.None);
            var path = Path.Combine(root, "run.json");
            var run = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            run["version"] = 2;
            run["states"]!["v8.test.yaxunit"]!["state"] = "succeeded";
            await File.WriteAllTextAsync(path, run.ToJsonString());
            var after = await reader.ReadAsync(root, CancellationToken.None);
            Assert.True(after.IsStale);
            Assert.Equal(before.Stages, after.Stages);
        });
    }
    [Theory]
    [InlineData("run.json")]
    [InlineData("plan.json")]
    public async Task DuplicateJsonKeysPreserveLastGoodObservation(string filename)
    {
        await WithFixture(async root =>
        {
            var reader = new RunReader();
            var before = await reader.ReadAsync(root, CancellationToken.None);
            Assert.False(before.IsStale);
            var path = Path.Combine(root, filename);
            var text = await File.ReadAllTextAsync(path);
            text = filename == "run.json" ? text.Replace("\"version\":3", "\"version\":0,\"version\":3", StringComparison.Ordinal) :
                text.Replace("\"ordinal\":0", "\"ordinal\":99,\"ordinal\":0", StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, text);
            var after = await reader.ReadAsync(root, CancellationToken.None);
            Assert.True(after.IsStale);
            Assert.Equal(before.UpdatedAt, after.UpdatedAt);
            Assert.Equal(before.Stages, after.Stages);
        });
    }
    [Fact]
    public async Task RunningStageKeepsWorkingDuringRetry()
    {
        await WithFixture(async root =>
        {
            var file = Path.Combine(root, "run.json");
            var run = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            run["attempt_history"]!["v8.test.yaxunit"]![1]!["outcome"] = "test-failed";
            await File.WriteAllTextAsync(file, run.ToJsonString());
            var observation = await new RunReader().ReadAsync(root, CancellationToken.None);
            var stage = StageGraph.Build(observation, false).Single(stage => stage.Id == "v8.test.yaxunit");
            Assert.Equal(2, stage.Attempt);
            Assert.Equal("running", stage.State);
            Assert.Null(stage.DurationMs);
        });
    }
    [Fact]
    public async Task StageLogMetadataComesFromJournalAndTraversalKeepsLastGood()
    {
        await WithFixture(async root =>
        {
            var file = Path.Combine(root, "run.json");
            var run = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            run["stage_logs"] = JsonNode.Parse("""
                {"v8.test.yaxunit":{"step_id":"v8.test.yaxunit","plan_position":0,"relative_path":"v8_test_yaxunit.log","lifecycle":"active"}}
                """);
            run["artifacts"] = JsonNode.Parse("""
                {"report":{"relative_path":"results/report.xml","size":5,"sha256":""}}
                """);
            await File.WriteAllTextAsync(file, run.ToJsonString());
            var reader = new RunReader();
            var valid = await reader.ReadAsync(root, CancellationToken.None);
            Assert.False(valid.IsStale);
            Assert.Equal("v8_test_yaxunit.log", Assert.Single(valid.StageLogs).RelativePath);
            Assert.Equal("results/report.xml", Assert.Single(valid.Artifacts).RelativePath);
            run["stage_logs"]!["v8.test.yaxunit"]!["started_unix_ms"] = 1792920000000L;
            run["stage_logs"]!["v8.test.yaxunit"]!["finished_unix_ms"] = 1792920060000L;
            await File.WriteAllTextAsync(file, run.ToJsonString());
            valid = await reader.ReadAsync(root, CancellationToken.None);
            Assert.False(valid.IsStale);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1792920000000L), Assert.Single(valid.StageLogs).StartedAt);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1792920060000L), Assert.Single(valid.StageLogs).FinishedAt);
            run["stage_logs"]!["v8.test.yaxunit"]!["relative_path"] = "../foreign.log";
            await File.WriteAllTextAsync(file, run.ToJsonString());
            var stale = await reader.ReadAsync(root, CancellationToken.None);
            Assert.True(stale.IsStale);
            Assert.Equal(valid.StageLogs, stale.StageLogs);
        });
    }
    [Fact]
    public async Task GrowingLogDoesNotFlushUnfinishedSecretAtCurrentEof()
    {
        var path = Path.Combine(Path.GetTempPath(), "v8-ci-live-log-" + Guid.NewGuid());
        const string secret = "growing-private-canary";
        try
        {
            await File.WriteAllTextAsync(path, "before growing-private");
            var reader = new LogReader([secret]);
            var first = await reader.ReadPageAsync(path, 0, 128, CancellationToken.None);
            Assert.True(first.IsEndOfFile);
            Assert.DoesNotContain("growing", first.Text);
            await File.AppendAllTextAsync(path, "-canary after");
            var second = await reader.ReadPageAsync(path, first.NextOffset, 128, CancellationToken.None, completed: true);
            Assert.Equal("before [скрыто] after", first.Text + second.Text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ReplacedLogRestartsAtNewFileIdentity()
    {
        var path = Path.Combine(Path.GetTempPath(), "v8-ci-replaced-log-" + Guid.NewGuid());
        try
        {
            await File.WriteAllTextAsync(path, "old payload");
            var reader = new LogReader();
            var first = await reader.ReadPageAsync(path, 0, 4, CancellationToken.None);
            File.Move(path, path + ".old");
            await File.WriteAllTextAsync(path, "new payload");
            var replacement = await reader.ReadPageAsync(path, first.NextOffset, 128, CancellationToken.None, completed: true);
            Assert.True(replacement.WasReset);
            Assert.Equal("new payload", replacement.Text);
        }
        finally { File.Delete(path); File.Delete(path + ".old"); }
    }
    [Fact]
    public async Task LogReadIsBounded()
    {
        var path = Path.Combine(Path.GetTempPath(), "v8-ci-журнал-" + Guid.NewGuid() + ".log");
        try
        {
            await File.WriteAllTextAsync(path, new string('я', 100000));
            var page = await new LogReader().ReadPageAsync(path, 0, 1024, CancellationToken.None);
            Assert.InRange(page.BytesRead, 1, 1024);
            Assert.Equal(page.BytesRead, page.NextOffset);
            Assert.False(page.IsEndOfFile);
            Assert.DoesNotContain("�", page.Text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SecretSplitAcrossBuffersIsRedacted()
    {
        var path = Path.Combine(Path.GetTempPath(), "v8-ci-log-" + Guid.NewGuid());
        var persisted = path + ".redacted";
        const string secret = "buffer-private-canary";
        try
        {
            await File.WriteAllTextAsync(path, "начало " + secret + "\nконец");
            var reader = new LogReader([secret]);
            var displayed = new System.Text.StringBuilder(); long offset = 0;
            while (true)
            {
                var page = await reader.ReadPageAsync(path, offset, 9, CancellationToken.None, completed: true);
                displayed.Append(page.Text); offset = page.NextOffset;
                if (page.IsEndOfFile) break;
            }
            await File.WriteAllTextAsync(persisted, displayed.ToString());
            Assert.DoesNotContain(secret, displayed.ToString());
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(persisted));
            Assert.Contains("[скрыто]", displayed.ToString());
            Assert.Contains("начало", displayed.ToString());
            Assert.Contains("конец", displayed.ToString());
        }
        finally { File.Delete(path); File.Delete(persisted); }
    }
    [Fact]
    public async Task InvocationFinishDoesNotMarkRunComplete()
    {
        await WithFixture(async root =>
        {
            var observation = await new RunReader().ReadAsync(root, CancellationToken.None);
            var finishedInvocation = observation.WithInvocationExit(0);
            Assert.Equal(0, finishedInvocation.InvocationExit);
            Assert.Equal("running", finishedInvocation.State);
        });
    }

    [Fact]
    public async Task ParallelFixtureShowsTwoRunningChildren()
    {
        await WithFixture(async root =>
        {
            var observation = await new RunReader().ReadAsync(root, CancellationToken.None);
            var graph = StageGraph.Build(observation, true);
            Assert.Equal(2, graph.Count(node => node.State == "running"));
            Assert.All(graph.Where(node => node.State == "running"), node => Assert.Equal("tests", node.Parent));
            Assert.Equal("waiting", graph.Single(node => node.Id == "report.publish").State);
            Assert.All(StageGraph.Build(observation, false), node => Assert.Null(node.Parent));
        });
    }

    [Fact]
    public async Task AttemptsAndKnownCountersComeFromJournal()
    {
        await WithFixture(async root =>
        {
            var observation = await new RunReader().ReadAsync(root, CancellationToken.None);
            var node = StageGraph.Build(observation, true).Single(stage => stage.Id == "v8.test.yaxunit");
            Assert.Equal(2, node.Attempt);
            Assert.Null(node.DurationMs);
            var stage = observation.Stages.Single(stage => stage.Id == "v8.test.yaxunit");
            Assert.Equal(10, stage.Counters!.Total);
            Assert.Equal(2, stage.Attempts.Count);
            Assert.Null(observation.Stages.Single(stage => stage.Id == "v8.test.va").Counters);
        });
    }

    private static async Task WithFixture(Func<string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-observation-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), """
                {"version":3,"lifecycle":{"phase":"running"},"states":{
                "v8.test.yaxunit":{"state":"running"},"v8.test.va":{"state":"running"},"report.publish":{"state":"pending"}},
                "attempt_history":{"v8.test.yaxunit":[{"attempt":1,"outcome":"infra-failed","duration_ms":20},
                {"attempt":2,"outcome":"running","duration_ms":120}]},
                "test_statistics":{"v8.test.yaxunit":{"total":10,"passed":7,"failed":1,"skipped":1,"errors":1}},
                "artifacts":{},"terminal_exit":null}
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), JsonSerializer.Serialize(new {
                nodes = new[] { "v8.test.yaxunit", "v8.test.va", "report.publish" }.Select((id, ordinal) =>
                    new { id, ordinal, step = new { type = "built-in", kind = id }, dependencies = Array.Empty<object>() }) }));
            await action(root);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task PartialJsonKeepsLastGoodState()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-observation-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), """
                {"version":1,"lifecycle":{"phase":"running"},"states":{"v8.prepare":{"state":"running"}},
                "attempt_history":{},"artifacts":{},"terminal_exit":null}
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), """
                {"nodes":[{"id":"v8.prepare","ordinal":0,"step":{"type":"built-in","kind":"v8.prepare"},"dependencies":[]}]}
                """);
            var reader = new RunReader();
            var previous = await reader.ReadAsync(root, CancellationToken.None);
            Assert.False(previous.IsStale);
            Assert.Equal("running", previous.State);
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), "{\"version\":2,");
            var partial = await reader.ReadAsync(root, CancellationToken.None);
            Assert.True(partial.IsStale);
            Assert.Equal(previous.RunId, partial.RunId);
            Assert.Equal("running", partial.State);
            Assert.Equal("running", Assert.Single(StageGraph.Build(partial, false)).State);
        }
        finally { Directory.Delete(root, true); }
    }
}

public sealed class RunSummaryTableTests
{
    [Fact]
    public void SyntaxWarningsRemainAccessibleWhenTheErrorCountIsZero()
    {
        Sta.Run(() =>
        {
            var table = new V8Ci.Gui.Views.RunSummaryTable
            {
                Rows = [new("syntax", "Синтаксис", "", "Успешно", "succeeded", 2, 2, null, 0, 0, true)
                    { HasSyntaxRemarks = true }],
            };
            Assert.Equal("syntax/errors", Assert.Single(Children(table).OfType<System.Windows.Controls.Button>()).Tag);
        });
    }

    [Fact]
    public void VanessaGroupsAreIndentedAndUseTheSameStatusColumnAsTheTotal()
    {
        Sta.Run(() =>
        {
            var table = new V8Ci.Gui.Views.RunSummaryTable
            {
                Rows =
                [
                    new("unit", "YAxUnit", "", "Успешно", "succeeded", 4, 4, 0, 0, 0, false),
                    new("", "Vanessa", "2 группы", "Ошибка инфраструктуры", "infra-failed",
                        null, null, null, null, null, false) { IsVanessaTotal = true },
                    new("va-one", "Vanessa · группа 1", "", "Ошибка инфраструктуры", "infra-failed",
                        null, null, null, null, null, false) { VanessaGroupNumber = 1 },
                    new("va-two", "Vanessa · группа 2", "", "Успешно", "succeeded",
                        3, 3, 0, 0, 0, false) { VanessaGroupNumber = 2, IsLastVanessaGroup = true },
                ],
            };
            var grid = Assert.IsType<System.Windows.Controls.Grid>(table.Content);
            var texts = Children(table).OfType<System.Windows.Controls.TextBlock>().ToArray();
            var unit = Assert.Single(texts, text => text.Text == "YAxUnit");
            var total = Assert.Single(texts, text => text.Text == "Vanessa");
            var group = Assert.Single(texts, text => text.Text == "Группа 1");
            var totalStatus = Assert.Single(grid.Children.OfType<System.Windows.Controls.TextBlock>(),
                text => text.Text.EndsWith("Ошибка инфраструктуры", StringComparison.Ordinal));
            var groupStatus = Assert.Single(grid.Children.OfType<System.Windows.Controls.Button>());
            Assert.Equal("va-one/infrastructure", groupStatus.Tag);
            Assert.Equal(1, System.Windows.Controls.Grid.GetColumn(totalStatus));
            Assert.Equal(1, System.Windows.Controls.Grid.GetColumn(groupStatus));
            foreach (var width in new[] { 820d, 1920d })
            {
                table.Measure(new System.Windows.Size(width, double.PositiveInfinity));
                table.Arrange(new System.Windows.Rect(0, 0, width, table.DesiredSize.Height));
                var origin = new System.Windows.Point();
                var totalPosition = total.TranslatePoint(origin, grid);
                var groupPosition = group.TranslatePoint(origin, grid);
                Assert.Equal(unit.TranslatePoint(origin, grid).X, totalPosition.X, 2);
                Assert.True(groupPosition.X > totalPosition.X);
                Assert.True(groupPosition.Y > totalPosition.Y);
            }
        });
    }

    [Fact]
    public void SyntaxStatusUsesTheTestStatusColumnAboveTheTestHeader()
    {
        Sta.Run(() =>
        {
            var table = new V8Ci.Gui.Views.RunSummaryTable
            {
                Rows =
                [
                    new("syntax", "Синтаксическая проверка", "", "Успешно", "succeeded", null, null, null, 482, 0, true),
                    new("unit", "YAxUnit", "", "В работе", "running", null, null, null, null, null, false),
                ],
            };
            var grid = Assert.IsType<System.Windows.Controls.Grid>(table.Content);
            var texts = Children(table).OfType<System.Windows.Controls.TextBlock>().ToArray();
            var syntaxStatus = Assert.Single(texts, text => text.Text == "✓  Успешно");
            var testStatus = Assert.Single(texts, text => text.Text == "▶  В работе");
            var testHeader = Assert.Single(texts, text => text.Text == "Тесты");
            Assert.Equal(1, System.Windows.Controls.Grid.GetColumn(syntaxStatus));
            Assert.Equal(System.Windows.Controls.Grid.GetColumn(testStatus), System.Windows.Controls.Grid.GetColumn(syntaxStatus));
            Assert.True(System.Windows.Controls.Grid.GetRow(syntaxStatus) < System.Windows.Controls.Grid.GetRow(testHeader));
            Assert.True(System.Windows.Controls.Grid.GetRow(testHeader) < System.Windows.Controls.Grid.GetRow(testStatus));
            Assert.DoesNotContain(texts, text => text.Text == "Статус");
            foreach (var width in new[] { 820d, 1920d })
            {
                table.Measure(new System.Windows.Size(width, double.PositiveInfinity));
                table.Arrange(new System.Windows.Rect(0, 0, width, table.DesiredSize.Height));
                var origin = new System.Windows.Point();
                Assert.Equal(syntaxStatus.TranslatePoint(origin, grid).X, testStatus.TranslatePoint(origin, grid).X, 2);
            }
        });
    }

    [Fact]
    public void RunSummaryOnlyLinksPositiveFailuresErrorsAndInfrastructure()
    {
        Sta.Run(() =>
        {
            var table = new V8Ci.Gui.Views.RunSummaryTable
            {
                Rows =
                [
                    new("syntax", "Синтаксис", "", "Не пройдены", "test-failed", null, null, null, 15, 1, true),
                    new("unit", "YAxUnit", "", "Не пройдены", "test-failed", 8, 5, 2, 0, 1, false),
                    new("sales", "Vanessa", "Теги: Продажи", "Ошибка инфраструктуры", "infra-failed", null, null, null, null, null, false),
                    new("smoke", "Vanessa", "Теги: Дымовые", "В работе", "running", null, null, null, null, null, false),
                    new("syntax-infra", "Синтаксис", "", "Ошибка инфраструктуры", "infra-failed", null, null, null, null, null, true),
                ],
            };
            var links = Children(table).OfType<System.Windows.Controls.Button>().ToArray();
            Assert.Equal(new[] { "syntax/errors", "syntax-infra/infrastructure", "unit/failed", "unit/errors", "sales/infrastructure" },
                links.Select(link => link.Tag?.ToString()));
            var opened = new List<string>();
            table.DetailRequested += (_, args) => opened.Add(args.Id + "/" + args.Category);
            links[2].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(new[] { "unit/failed" }, opened);
        });
    }

    private static IEnumerable<System.Windows.DependencyObject> Children(System.Windows.DependencyObject element)
    {
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(element).OfType<System.Windows.DependencyObject>())
        {
            yield return child;
            foreach (var item in Children(child)) yield return item;
        }
    }
}

public sealed class ExpandedRunSummaryTests
{
    [Theory]
    [InlineData("succeeded", "succeeded", "succeeded")]
    [InlineData("succeeded", "test-failed", "test-failed")]
    [InlineData("test-failed", "infra-failed", "infra-failed")]
    [InlineData("succeeded", "running", "running")]
    [InlineData("succeeded", "skipped", "skipped")]
    [InlineData("skipped", "skipped", "skipped")]
    public void VanessaTotalSumsGroupsAndUsesTheirOutcome(string first, string second, string expected)
    {
        var run = new RunObservation("id", ".", "running", false,
            [new("va-one", first, [], new TestCounters(17, 15, 1, 1, 0)),
             new("va-two", second, [], second is "succeeded" or "test-failed" ? new TestCounters(3, 2, 0, 0, 1) : null)],
            [new("unit", 1, "YAxUnit", "") { Kind = "v8.test.yaxunit" },
             new("va-one", 2, "Vanessa · группа 1", "") { Kind = "v8.test.va" },
             new("va-two", 3, "Vanessa · группа 2", "") { Kind = "v8.test.va", VaGroupIndex = 1 },
             new("va-barrier", 4, "Завершение Vanessa", "") { Kind = "v8.test.va", IsVaBarrier = true }]);
        var rows = V8Ci.Gui.Views.RunViewModel.BuildResultRows(run);
        Assert.Equal(new[] { "unit", "", "va-one", "va-two" }, rows.Select(row => row.Id));
        Assert.True(rows[1].IsVanessaTotal);
        Assert.Equal("2 группы", rows[1].Details);
        Assert.Equal(expected, rows[1].State);
        Assert.Equal(new int?[] { null, null, 1, 2 }, rows.Select(row => row.VanessaGroupNumber));
        if (second is "succeeded" or "test-failed")
            Assert.Equal((20L, 17L, 1L, 1L, 1L), (rows[1].Total, rows[1].Passed, rows[1].Failed, rows[1].Skipped, rows[1].Errors));
        else
            Assert.Null(rows[1].Total);

        var subset = run with { Selection = new StageSelectionSnapshot("subset", ["va-two"], new string('a', 64)) };
        var single = Assert.Single(V8Ci.Gui.Views.RunViewModel.BuildResultRows(subset));
        Assert.Equal("va-two", single.Id);
        Assert.Null(single.VanessaGroupNumber);
    }

    [Fact]
    public void RunSummaryCountsSyntaxFailuresAndOmitsUnselectedChecks()
    {
        var run = new RunObservation("id", ".", "terminal", false,
            [new("syntax", "test-failed", [], new TestCounters(1, 0, 1, 0, 0))],
            [
                new("syntax", 1, "Синтаксис", "") { Kind = "v8.syntax" },
                new("unit", 2, "YAxUnit", "") { Kind = "v8.test.yaxunit" },
            ])
        {
            Selection = new StageSelectionSnapshot("subset", ["syntax"], new string('a', 64)),
        };
        var row = Assert.Single(V8Ci.Gui.Views.RunViewModel.BuildResultRows(run));
        Assert.Equal("syntax", row.Id);
        Assert.Equal(1, row.Errors);
    }
}
