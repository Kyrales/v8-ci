using System.IO;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RunLogViewModelTests
{
    [Fact]
    public async Task IncomingLinesKeepExistingRowsWithoutResettingTheList()
    {
        await WithLog(async (root, observation) =>
        {
            var model=new RunLogViewModel(); model.UpdateObservation(observation);
            await model.ReadNextPageAsync(CancellationToken.None);
            var first=model.VisibleLines[0];
            var changes=new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
            model.VisibleLines.CollectionChanged+=(_,e)=>changes.Add(e.Action);
            await File.AppendAllTextAsync(Path.Combine(root,"test.log"),"incoming output\n");
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Same(first,model.VisibleLines[0]);
            Assert.NotEmpty(changes);
            Assert.All(changes,action=>Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Add,action));
            changes.Clear();
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Empty(changes);
        });
    }

    [Fact]
    public async Task ParallelGroupsKeepIndependentTimingWhenOneFinishesAndAnotherRetries()
    {
        await WithLog(async (root, observation) =>
        {
            var logs = new[] {
                new ObservedStageLog("v8.test.va.2", "group2.log", "active"),
                new ObservedStageLog("v8.test.va.3", "group3.log", "active") };
            foreach (var log in logs)
                await File.WriteAllTextAsync(Path.Combine(root, log.RelativePath), "2026-10-14T12:28:19+03:00 [ПОПЫТКА] Начало: 1 из максимум 2\n");
            var model = new RunLogViewModel();
            model.UpdateObservation(observation with { StageLogs = logs });
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Equal(DateTimeOffset.Parse("2026-10-14T12:28:19+03:00"), model.AttemptFor("v8.test.va.2")!.StartedAt);
            Assert.Null(model.AttemptFor("v8.test.va.3")!.EndedAt);
            await File.AppendAllTextAsync(Path.Combine(root, "group2.log"), "2026-10-14T12:30:19+03:00 [ПОПЫТКА] Конец: 1 из максимум 2; результат=Успешно; длительность=2 мин\n");
            await File.AppendAllTextAsync(Path.Combine(root, "group3.log"), "2026-10-14T12:30:20+03:00 [ПОПЫТКА] Начало: 2 из максимум 2\n");
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Equal(DateTimeOffset.Parse("2026-10-14T12:30:19+03:00"), model.AttemptFor("v8.test.va.2")!.EndedAt);
            Assert.Equal(2, model.AttemptFor("v8.test.va.3")!.Number);
            Assert.Equal(DateTimeOffset.Parse("2026-10-14T12:30:20+03:00"), model.AttemptFor("v8.test.va.3")!.StartedAt);
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Null(model.AttemptFor("v8.test.va.3")!.EndedAt);
        });
    }

    [Fact]
    public async Task MoreThan64SourcesReachTheirFinalPageWithoutLosingSecretContext()
    {
        await WithLog(async (root, observation) =>
        {
            var logs = Enumerable.Range(0, 65).Select(index => new ObservedStageLog($"stage{index}", $"stage{index}.log", "completed")).ToArray();
            foreach (var log in logs)
                await File.WriteAllTextAsync(Path.Combine(root, log.RelativePath), new string('x', 98000) + "\nprivate-canary LAST-LINE\n");
            var model = new RunLogViewModel(["private-canary"]);
            model.UpdateObservation(observation with { StageLogs = logs, Plan = logs.Select((log, index) => new PlannedStage(log.StepId, index, log.StepId, "")).ToArray() });
            for (var page = 0; page < 100; page++) await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Equal(65, model.VisibleLines.Count(line => line.Text.Contains("LAST-LINE", StringComparison.Ordinal)));
            Assert.DoesNotContain("private-canary", model.CopyVisibleText());
            Assert.Equal("", model.Diagnostic);
        });
    }

    [Fact]
    public async Task SwitchingStageClearsUnavailableAttemptFilter()
    {
        await WithLog(async (root, observation) =>
        {
            await File.WriteAllTextAsync(Path.Combine(root, "unit.log"), "2026-10-05T10:00:00+03:00 [ПОПЫТКА] Начало: 1 из максимум 1\nunit output\n");
            var model = new RunLogViewModel();
            model.UpdateObservation(observation with { StageLogs = [.. observation.StageLogs, new("unit", "unit.log", "completed")], Plan = [.. observation.Plan, new("unit", 2, "Unit", "")] });
            await model.ReadNextPageAsync(CancellationToken.None);
            model.SelectedStageId = "v8.test.va"; model.SelectedAttempt = 2;
            model.SelectedStageId = "unit";
            Assert.Null(model.SelectedAttempt);
            Assert.Contains("unit output", model.CopyVisibleText());
        });
    }

    [Fact]
    public async Task SelectingOneBranchKeepsReadingTheOtherBranch()
    {
        await WithLog(async (root, observation) =>
        {
            await File.WriteAllTextAsync(Path.Combine(root, "unit.log"), "2026-10-05T10:00:00+03:00 [ПОПЫТКА] Начало: 1 из максимум 1\nunit output\n");
            var both = observation with { StageLogs = [.. observation.StageLogs, new("v8.test.yaxunit", "unit.log", "completed")],
                Plan = [.. observation.Plan, new("v8.test.yaxunit", 2, "YAxUnit", "")] };
            var model = new RunLogViewModel(); model.UpdateObservation(both);
            model.SelectedStageId = "v8.test.va";
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.NotNull(model.AttemptFor("v8.test.yaxunit"));
            Assert.DoesNotContain(model.VisibleLines, line => line.StageId == "v8.test.yaxunit");
            model.SelectedStageId = "v8.test.yaxunit";
            Assert.Contains("unit output", model.CopyVisibleText());
        });
    }
    [Fact]
    public async Task ScrollingUpKeepsDisplayedRowsUntilJumpToLatest()
    {
        await WithLog(async (root, observation) =>
        {
            var model = new RunLogViewModel(); model.UpdateObservation(observation);
            await model.ReadNextPageAsync(CancellationToken.None);
            var before = model.CopyVisibleText();
            model.UserScrolledUp();
            await File.AppendAllTextAsync(Path.Combine(root, "test.log"), "new incoming line\n");
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Equal(before, model.CopyVisibleText());
            model.JumpToLatest();
            Assert.Contains("new incoming line", model.CopyVisibleText());
            Assert.True(model.AutoScroll);
        });
    }
    [Fact]
    public async Task StageAttemptSearchAndCopyUseRedactedLines()
    {
        await WithLog(async (root, observation) =>
        {
            var model = new RunLogViewModel(["private-canary"]);
            model.UpdateObservation(observation);
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.Equal(2, model.Attempts.Count(choice => choice.Number is not null));
            var timing = model.AttemptFor("v8.test.va");
            Assert.Equal(2, timing!.Number);
            Assert.Equal(DateTimeOffset.Parse("2026-10-05T10:00:02+03:00"), timing.StartedAt);
            model.SelectedAttempt = 2;
            model.Search = "failure";
            var row = Assert.Single(model.VisibleLines);
            Assert.Equal(2, row.Attempt);
            Assert.Contains("[скрыто]", row.Text);
            Assert.DoesNotContain("private-canary", model.CopyVisibleText());
            Assert.DoesNotContain("success", model.CopyVisibleText());
            model.UserScrolledUp(); Assert.False(model.AutoScroll);
            model.JumpToLatest(); Assert.True(model.AutoScroll);
            Assert.Equal(Path.Combine(root, "test.log"), model.GetOpenablePath("v8.test.va"));
        });
    }

    [Fact]
    public async Task SelectedStageAndLargeLogRemainBounded()
    {
        await WithLog(async (root, observation) =>
        {
            await File.WriteAllTextAsync(Path.Combine(root, "test.log"), string.Join("\n", Enumerable.Range(0, 10000).Select(index => "line " + index)) + "\n");
            var model = new RunLogViewModel(); model.UpdateObservation(observation);
            model.SelectedStageId = "v8.test.va";
            await model.ReadNextPageAsync(CancellationToken.None);
            Assert.InRange(model.VisibleLines.Count, 1, 2000);
            Assert.InRange(model.LastReadBytes, 1, 128 * 1024);
            Assert.All(model.VisibleLines, line => Assert.Equal("v8.test.va", line.StageId));
        });
    }

    private static async Task WithLog(Func<string, RunObservation, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-log-view-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "test.log"), """
                2026-10-05T10:00:00.000+03:00 [ПОПЫТКА] Начало: 1 из максимум 2
                2026-10-05T10:00:01.000+03:00 [STDOUT] success
                2026-10-05T10:00:02.000+03:00 [ПОПЫТКА] Начало: 2 из максимум 2
                2026-10-05T10:00:03.000+03:00 [STDERR] failure private-canary

                """);
            var observation = new RunObservation(Guid.NewGuid().ToString(), root, "terminal", false, [],
                [new PlannedStage("v8.test.va", 1, "Vanessa", "")]) {
                StageLogs = [new ObservedStageLog("v8.test.va", "test.log", "completed")] };
            await action(root, observation);
        }
        finally { Directory.Delete(root, true); }
    }
}
