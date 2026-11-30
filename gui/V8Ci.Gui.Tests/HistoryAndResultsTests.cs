using System.IO;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Tests;

public sealed class HistoryAndResultsTests
{
    [Theory]
    [InlineData("docker", "local/project:original", "local/project:original")]
    [InlineData("native", "ignored", "Не зафиксирован")]
    [InlineData(null, null, "Не зафиксирован")]
    public async Task HistoryShowsSavedExecutionImageDateAndArtifactSize(string? executorType, string? image, string expected)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-history-image-").FullName;
        try
        {
            var project = ProjectCatalog.Resolve(root);
            var run = Path.Combine(root, "build", "v8-ci", Guid.NewGuid().ToString()); Directory.CreateDirectory(run);
            var started = DateTimeOffset.Parse("2026-11-30T09:20:35+03:00");
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1, lifecycle = new { phase = "terminal" }, terminal_exit = "success", states = new { },
                started_unix_ms = started.ToUnixTimeMilliseconds(),
                cleanup_access = executorType is null ? null : new { canonical = new { executor = new { type = executorType, image } } },
                artifacts = new Dictionary<string, object>
                {
                    ["first"] = new { relative_path = "results/first.zip", size = 1_500_000 },
                    ["second"] = new { relative_path = "results/second.zip", size = 2_000_000 }
                }
            }));
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            // Current settings must never supply the image of a historical run.
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "executor: {type: docker, image: local/project:changed}\n");
            var entry = Assert.Single(await new HistoryIndex().LoadAsync(project, CancellationToken.None));
            Assert.Equal(expected, entry.ExecutionImageLabel);
            Assert.Equal(started, entry.StartedAt);
            Assert.Equal($"{3.5m:N2} МБ", entry.ArtifactsSizeLabel);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task EditingAvailableHistoryBindingPreservesUnavailableStoredBinding()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-history-unavailable-").FullName;
        try
        {
            var project = ProjectCatalog.Resolve(root); var mapping = new HistoryProjectMapping(project, Path.Combine(root, "v8ci.yaml"), []);
            var old = new ManagedHistoryBinding("old", Path.Combine(root, "old"), "https://gitflic.ru/team/old");
            var next = new ManagedHistoryBinding("new", Path.Combine(root, "new"), "https://gitflic.ru/team/new");
            var store = new HistoryMappingStore(Path.Combine(root, "preferences", "history.json")); store.Save(project, mapping.ConfigurationPath, [old]);
            var view = new V8Ci.Gui.Views.HistoryViewModel(project, () => Task.FromResult(new HistoryIndex()), store);
            view.SetManagedRoots(mapping, [next]); view.SelectedManagedRoot = next; view.CiProjectIdentity = next.CiProjectIdentity;
            await view.SaveManagedBindingAsync(false, CancellationToken.None);
            Assert.Equal(2, store.GetBindings(mapping, [old, next]).Count);
            view.SetManagedRoots(mapping, []);
            Assert.True(view.HasCiHistorySettings); Assert.Equal(2, view.UnavailableBindings.Count);
            view.SelectedUnavailableBinding = view.UnavailableBindings.Single(item => item.RootId == "old");
            await view.RemoveUnavailableBindingAsync(CancellationToken.None);
            Assert.Single(store.GetBindings(mapping, [old, next]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void HistoryActionsFollowSelectedRunKindAndSafeFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-history-actions-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var project = ProjectCatalog.Resolve(root); var id = Guid.NewGuid();
            var runRoot = Path.Combine(root, "build", "v8-ci", id.ToString()); Directory.CreateDirectory(runRoot);
            var observed = new RunObservation(id.ToString(), runRoot, "terminal", false, [], []) { TerminalExit = "success", Cleanup = new(0, 0, false) };
            var entry = new HistoryEntry(id, runRoot, project, Path.Combine(root, "v8ci.yaml"), "ci", "file", null, null, observed, null);
            var model = new V8Ci.Gui.Views.HistoryViewModel(project, () => Task.FromResult(new HistoryIndex()));
            model.Selected = entry;
            Assert.False(model.HasManagedSelection);
            Assert.True(model.CanDeleteSelected);
            Assert.Equal(runRoot, model.GetSelectedFolder());
            model.Selected = entry with { Observation = observed with { State = "running" } };
            Assert.False(model.CanDeleteSelected);
            model.Selected = entry with { Observation = observed with { Cleanup = new(0, 1, true) } };
            Assert.False(model.CanDeleteSelected);
            model.Selected = entry with { ManagedBinding = new("ci", root, "project") };
            Assert.True(model.HasManagedSelection);
            Directory.Delete(runRoot);
            Assert.Null(model.GetSelectedFolder());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void TestResultsIdentifyCompletedAndRunningSuitesSeparately()
    {
        var run = new RunObservation("run", "root", "running", false,
            [new("v8.test.yaxunit", "succeeded", [], new(184, 180, 0, 4, 0)), new("v8.test.va", "running", [], null)],
            [new("v8.test.yaxunit", 1, "YAxUnit", ""), new("v8.test.va", 2, "Vanessa", "")]);
        var text = ResultSummary.TestResults(run);
        Assert.Contains("YAxUnit · Успешно: Всего: 184", text);
        Assert.Contains("Vanessa · В работе: результатов пока нет", text);
    }

    [Fact]
    public async Task RecordedRunRemainsVisibleAndOpenableAfterConfigurationDirectoryChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-history-config-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        var registryPath = Path.Combine(root, "operations");
        try
        {
            var project = ProjectCatalog.Resolve(root); var config = Path.Combine(root, "v8ci.yaml");
            var external = Path.Combine(root, "external", "v8ci.yaml"); Directory.CreateDirectory(Path.GetDirectoryName(external)!);
            await File.WriteAllTextAsync(external, "version: 2\npipelines: {ci: []}\n");
            var id = Guid.NewGuid(); var run = Path.Combine(root, "build", "v8-ci", id.ToString()); Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), "{\"version\":1,\"lifecycle\":{\"phase\":\"terminal\"},\"terminal_exit\":\"success\",\"states\":{},\"artifacts\":{}}");
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            using (var registry = new OperationRegistry(registryPath))
            {
                var operation = Guid.NewGuid();
                registry.Reserve(new(operation, project, OperationKind.Run, Path.Combine(root, "cli.exe"), ["--config", config, "run", "ci"], root, new Dictionary<string, string>(), []) { GitBranchName = "feature/saved-branch" });
                registry.AttachRun(operation, id, run); registry.Release(operation, 0);
            }
            using var restarted = new OperationRegistry(registryPath);
            var index = new HistoryIndex(restarted, [new(project, external, [Path.Combine(root, "external", "build", "v8-ci")])]);
            var entry = Assert.Single(await index.LoadAsync(project, CancellationToken.None));
            Assert.Equal(config, entry.ConfigurationPath);
            Assert.Equal("feature/saved-branch", entry.GitBranchName);
            var documents = await V8Ci.Gui.Configuration.DocumentSet.LoadAsync(project, external, CancellationToken.None);
            var environment = await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), CancellationToken.None);
            using var display = new V8Ci.Gui.Views.RunViewModel(documents, environment, operations: restarted);
            await display.ObserveHistoryAsync(entry, [], CancellationToken.None);
            Assert.True(display.IsHistoryMode); Assert.Equal(id.ToString(), display.CurrentRun!.RunId);
            Assert.Equal("Ветка: feature/saved-branch", display.ResultBranchLabel);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ManagedBindingChecksBothIdentityFilesAndPreservesLocalConfiguration()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-managed-binding-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var projectPath = Path.Combine(root, "first"); var otherPath = Path.Combine(root, "second");
            Directory.CreateDirectory(projectPath); Directory.CreateDirectory(otherPath);
            var project = ProjectCatalog.Resolve(projectPath); var other = ProjectCatalog.Resolve(otherPath);
            var config = Path.Combine(projectPath, "v8ci.yaml"); await File.WriteAllTextAsync(config, "unchanged-config");
            const string ci = "https://gitflic.ru/team/project";
            const string contextText = """
                {"provider":"gitflic","project":"https://gitflic.ru/team/project","pipeline_id":"123","pipeline_number":null,"logical_job_name":null,"commit_sha":"abc1234","ref_name":"ветка","ref_kind":"branch","source":null,"actor":null,"pipeline_url":null}
                """;
            var managed = Path.Combine(root, "managed"); var runId = Guid.NewGuid();
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ci))).ToLowerInvariant();
            var run = Path.Combine(managed, key, "123", runId.ToString()); Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), "{\"version\":1,\"lifecycle\":{\"phase\":\"terminal\"},\"terminal_exit\":\"success\",\"states\":{},\"artifacts\":{}}");
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            var contextHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(contextText))).ToLowerInvariant();
            var identityPath = Path.Combine(run, "identity.json");
            await File.WriteAllTextAsync(identityPath, System.Text.Json.JsonSerializer.Serialize(new
            {
                project = ci, pipeline_id = "123", commit_sha = "abc1234", run_id = runId.ToString(), ci_context_sha256 = contextHash,
                config_fingerprint = new string('a', 64), plan_sha256 = new string('b', 64), runner_instance_id = "runner",
                binary = new { product = "v8-ci", version = "0.1.14", sha256 = new string('c', 64), canonical_path = Path.Combine(root, "cli.exe") }
            }));
            using (var context = System.Text.Json.JsonDocument.Parse(contextText))
                await File.WriteAllTextAsync(Path.Combine(run, "ci-context.json"), System.Text.Json.JsonSerializer.Serialize(context.RootElement, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            var binding = new ManagedHistoryBinding("host", managed, ci);
            var storePath = Path.Combine(root, "preferences", "history.json"); var store = new HistoryMappingStore(storePath);
            var mapping = new HistoryProjectMapping(project, config, [managed]);
            var view = new V8Ci.Gui.Views.HistoryViewModel(project, () => Task.FromResult(new HistoryIndex(mappings: [store.Apply(mapping, [binding])])), store);
            view.SetManagedRoots(mapping, [binding with { CiProjectIdentity = "" }]); view.CiProjectIdentity = ci;
            await view.SaveManagedBindingAsync(false, CancellationToken.None);
            Assert.Null(view.Error); Assert.Single(view.ManagedBindings); Assert.Single(view.Entries);
            Assert.Null(view.Entries[0].Pipeline); Assert.Equal(config, view.Entries[0].ConfigurationPath);
            Assert.Equal("unchanged-config", await File.ReadAllTextAsync(config));
            var restored = new HistoryMappingStore(storePath).Apply(mapping, [binding]); Assert.Single(restored.ManagedBindings);
            var otherMapping = new HistoryProjectMapping(other, Path.Combine(otherPath, "v8ci.yaml"), [managed])
                { ManagedBindings = [binding with { CiProjectIdentity = "https://gitflic.ru/team/other" }] };
            var index = new HistoryIndex(mappings: [restored, otherMapping]);
            Assert.Single(await index.LoadAsync(project, CancellationToken.None)); Assert.Empty(await index.LoadAsync(other, CancellationToken.None));
            using (var registry = new OperationRegistry(Path.Combine(root, "operations")))
            {
                var operation = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Run, Path.Combine(root, "cli.exe"), ["run", "ci"], project.RepositoryPath,
                    new Dictionary<string, string>(), [], []);
                registry.Reserve(operation); registry.AttachRun(operation.Id, runId, run); registry.Release(operation.Id, 0);
                var recorded = Assert.Single(await new HistoryIndex(registry, [restored, otherMapping]).LoadAsync(project, CancellationToken.None));
                Assert.Equal(binding, recorded.ManagedBinding);
                Assert.Equal(operation.Id, recorded.OperationId);
            }
            Assert.Empty(await new HistoryIndex(mappings: [restored, otherMapping with { ManagedBindings = [binding] }]).LoadAsync(project, CancellationToken.None));
            var original = await File.ReadAllTextAsync(identityPath);
            await File.WriteAllTextAsync(identityPath, original.Replace(contextHash, new string('0', 64), StringComparison.Ordinal));
            Assert.Empty(await index.LoadAsync(project, CancellationToken.None));
            await File.WriteAllTextAsync(identityPath, original.Replace("\"config_fingerprint\":", "\"unsupported_fingerprint\":", StringComparison.Ordinal));
            Assert.Empty(await index.LoadAsync(project, CancellationToken.None));
            await File.WriteAllTextAsync(identityPath, original); File.Delete(Path.Combine(run, "ci-context.json"));
            Assert.Empty(await index.LoadAsync(project, CancellationToken.None));
            view.SelectedManagedBinding = Assert.Single(view.ManagedBindings); await view.SaveManagedBindingAsync(true, CancellationToken.None);
            Assert.Empty(new HistoryMappingStore(storePath).Apply(mapping, [binding]).ManagedBindings);
            await File.WriteAllTextAsync(storePath, "[{\"ProjectId\":\"duplicate\",\"ProjectId\":\"duplicate\"}]");
            Assert.Throws<IOException>(() => store.Apply(mapping, [binding]));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("{\"command\":\"succeeded\",\"publication\":{\"kind\":\"report\",\"result\":{\"outcome\":\"disabled\"}}}", "Публикация Allure отключена")]
    [InlineData("{\"command\":\"succeeded\",\"publication\":{\"kind\":\"report\",\"result\":{\"outcome\":\"dry-run\"}}}", "Allure: пробная публикация")]
    [InlineData("{\"command\":\"infra-failed\",\"publication\":null}", "Ошибка публикации Allure")]
    [InlineData("{\"command\":\"cancelled\",\"publication\":null}", "Публикация Allure отменена")]
    [InlineData("{\"command\":\"succeeded\",\"publication\":{\"kind\":\"report\",\"result\":{\"outcome\":\"published\",\"report_url\":\"file:///C:/secret\"}}}", "Результат публикации Allure недоступен")]
    [InlineData("{\"command\":\"succeeded\",\"publication\":{\"kind\":\"report\",\"result\":{\"outcome\":\"published\",\"report_url\":\"https://reports.example/private-canary\"}}}", "Результат публикации Allure недоступен")]
    [InlineData("{\"command\":\"succeeded\",\"publication\":{\"kind\":\"report\",\"result\":{\"outcome\":\"published\",\"report_url\":\"https://reports.example/private%2Dcanary\"}}}", "Результат публикации Allure недоступен")]
    [InlineData("{\"command\":\"succeeded\",\"command\":\"succeeded\",\"publication\":null}", "Результат публикации Allure недоступен")]
    public async Task PublicationStatesAndUnsafeLinksAreExplicit(string json, string expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-publication-state-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            const string relative = "results/publications/report.publish/result.json";
            var file = Path.Combine(root, relative); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var bytes = System.Text.Encoding.UTF8.GetBytes(json); await File.WriteAllBytesAsync(file, bytes);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            var observation = new RunObservation("id", root, "terminal", false, [], []) { Artifacts = [new("publication", relative, bytes.Length, hash)] };
            var result = await new ReportPublicationReader().ReadAsync(observation, ["private-canary"], CancellationToken.None);
            Assert.True(result.HasEvidence); Assert.Null(result.Url); Assert.Equal(expected, result.Status);
            var unregistered = await new ReportPublicationReader().ReadAsync(observation with { Artifacts = [] }, [], CancellationToken.None);
            Assert.False(unregistered.HasEvidence); Assert.Null(unregistered.Url);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task CommonManagedRootDoesNotProveCliRunProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-history-managed-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var project = ProjectCatalog.Resolve(root); var managed = Path.Combine(root, "managed");
            var run = Path.Combine(managed, "foreign-project", "123", Guid.NewGuid().ToString()); Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), "{\"version\":1,\"lifecycle\":{\"phase\":\"terminal\"},\"terminal_exit\":\"success\",\"states\":{},\"artifacts\":{}}");
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            var index = new HistoryIndex(mappings: [new(project, Path.Combine(root, "v8ci.yaml"), [managed])]);
            Assert.Empty(await index.LoadAsync(project, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task CliOnlyAllureUsesRegisteredVerifiedPublicationArtifact()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-history-publication-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var project = ProjectCatalog.Resolve(root); var runs = Path.Combine(root, "build", "v8-ci");
            var run = Path.Combine(runs, Guid.NewGuid().ToString()); Directory.CreateDirectory(run);
            const string relative = "results/publications/report.publish/result.json";
            var file = Path.Combine(run, relative); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var bytes = System.Text.Encoding.UTF8.GetBytes("""
                {"command":"succeeded","publication":{"kind":"report","result":{"outcome":"published","project_id":"ci","report_url":"https://reports.example/cli","files":[],"emailable":{"state":"unavailable","reason":"http-status"}}}}
                """);
            await File.WriteAllBytesAsync(file, bytes);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1, lifecycle = new { phase = "terminal" }, terminal_exit = "success", states = new { },
                artifacts = new Dictionary<string, object> { [relative] = new { relative_path = relative, size = bytes.Length, sha256 = hash } }
            }));
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            var index = new HistoryIndex(mappings: [new(project, Path.Combine(root, "v8ci.yaml"), [runs])]);
            var entry = Assert.Single(await index.LoadAsync(project, CancellationToken.None));
            Assert.Equal("https://reports.example/cli", entry.AllureUrl);
            await File.WriteAllTextAsync(file, "{}");
            Assert.Null(Assert.Single(await index.LoadAsync(project, CancellationToken.None)).AllureUrl);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task ContinuationPreservesRunOriginAndAllOperationMasking()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-history-continuation-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var project = ProjectCatalog.Resolve(root); var runId = Guid.NewGuid();
            var runs = Path.Combine(root, "build", "v8-ci"); var run = Path.Combine(runs, runId.ToString()); Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), """
                {"version":1,"profile":"old-secret-new-secret","lifecycle":{"phase":"terminal"},"terminal_exit":"success","states":{},"artifacts":{}}
                """);
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var origin = Guid.NewGuid(); var continuation = Guid.NewGuid(); var config = Path.Combine(root, "v8ci.yaml");
            registry.Reserve(new(origin, project, OperationKind.Run, Path.Combine(root, "cli.exe"), ["--config", config, "run", "nightly"], root,
                new Dictionary<string, string>(), [], ["old-secret"]) { GitBranchName = "feature/saved-branch" });
            registry.AttachRun(origin, runId, run); registry.RecordAllure(origin, "https://reports.example/original"); registry.Release(origin, 0);
            registry.Reserve(new(continuation, project, OperationKind.Continue, Path.Combine(root, "cli.exe"), ["continue"], root,
                new Dictionary<string, string>(), [], ["new-secret"]) { GitBranchName = "feature/other-branch" });
            registry.AttachRun(continuation, runId, run); registry.Release(continuation, 0);
            var index = new HistoryIndex(registry, [new(project, config, [runs])]);
            var entry = Assert.Single(await index.LoadAsync(project, CancellationToken.None));
            Assert.Equal("nightly", entry.Pipeline); Assert.Equal(origin, entry.OperationId);
            Assert.Equal(config, entry.ConfigurationPath);
            Assert.Equal("feature/saved-branch", entry.GitBranchName); Assert.Equal("[скрыто]-[скрыто]", entry.Profile);
            Assert.Equal("https://reports.example/original", entry.AllureUrl);
            var secrets = registry.ReadRunSensitiveValues(project, runId, run);
            Assert.Contains("old-secret", secrets); Assert.Contains("new-secret", secrets);
            var log = Path.Combine(run, "output.log"); await File.WriteAllTextAsync(log, "old-secret new-secret");
            var page = await new LogReader(secrets).ReadPageAsync(log, 0, 1024, CancellationToken.None, completed: true);
            Assert.Equal("[скрыто] [скрыто]", page.Text);
            File.Delete(Path.Combine(root, "operations", origin + ".secrets"));
            Assert.Throws<FileNotFoundException>(() => registry.ReadRunSensitiveValues(project, runId, run));
            Assert.Empty(await index.LoadAsync(project, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task ResultSummaryUsesActualCountersIssuesAndCleanup()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-result-summary-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), "{\"nodes\":[]}");
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), """
                {"version":1,"lifecycle":{"phase":"terminal"},"terminal_exit":"test","states":{},"artifacts":{},
                 "errors":[{"step":"v8.test.va","code":"test-failed","message":"private-canary failed"}],
                 "cleanup":{"removed":["base"],"remaining":[],"retained":false}}
                """);
            var run = await new RunReader().ReadAsync(root, CancellationToken.None);
            Assert.False(run.IsStale); Assert.Single(run.Issues); Assert.Equal("v8.test.va", run.Issues[0].Step);
            Assert.NotNull(run.Cleanup); Assert.Equal(1, run.Cleanup.Removed); Assert.Equal(0, run.Cleanup.Remaining);
            Assert.Equal("Нет данных", ResultSummary.TestCounts(run));
            Assert.Equal("Очистка завершена · удалено: 1", ResultSummary.CleanupStatus(run));
            var stages = new[] { new ObservedStage("test", "test-failed", [], new TestCounters(10, 7, 1, 1, 1)) };
            Assert.Equal("Всего: 10 · прошли: 7 · упали: 1 · пропущены: 1 · ошибки: 1", ResultSummary.TestCounts(run with { Stages = stages }));
            Assert.NotEqual("Очистка завершена · удалено: 1", ResultSummary.CleanupStatus(run with { Cleanup = run.Cleanup with { Remaining = 1 } }));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public void OnlyHttpAllureAccepted()
    {
        var links = new ResultLinks();
        Assert.Equal("https://reports.example/run/1", links.ResolveAllure("https://reports.example/run/1")!.AbsoluteUri);
        foreach (var invalid in new[] { "file:///C:/secret", "javascript:alert(1)", "https://user:password@reports.example/", "https://reports.example/\nsecret", "relative" })
            Assert.Null(links.ResolveAllure(invalid));
    }

    [Fact]
    public void PublicationLinkCannotPersistOperationSecrets()
    {
        WithDirectory(root =>
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Run, Path.Combine(root, "cli.exe"), ["run", "ci"], root,
                new Dictionary<string, string>(), [], ["private-canary"]);
            registry.Reserve(snapshot);
            Assert.Throws<IOException>(() => registry.RecordAllure(snapshot.Id, "https://reports.example/private-canary"));
            Assert.Throws<IOException>(() => registry.RecordAllure(snapshot.Id, "https://reports.example/private%2Dcanary"));
            Assert.Null(Assert.Single(registry.Records).AllureUrl);
            Assert.Throws<IOException>(() => registry.RecordAllure(snapshot.Id, "file:///C:/secret"));
            registry.RecordAllure(snapshot.Id, "https://reports.example/run/1");
            Assert.Equal("https://reports.example/run/1", Assert.Single(registry.Records).AllureUrl);
        });
    }

    [Fact]
    public void ArtifactEscapeAndReparseRejected()
    {
        WithDirectory(root =>
        {
            var run = Path.Combine(root, "run"); Directory.CreateDirectory(run);
            var outside = Path.Combine(root, "outside"); Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "private.txt"), "private");
            File.WriteAllText(Path.Combine(run, "report.json"), "{}");
            var links = new ResultLinks();
            Assert.Equal(Path.Combine(run, "report.json"), links.ResolveArtifact(run, "report.json"));
            Assert.Null(links.ResolveArtifact(run, "../outside/private.txt"));
            Assert.Null(links.ResolveArtifact(run, Path.Combine(outside, "private.txt")));
            var junction = Path.Combine(run, "escape");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            { Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"", UseShellExecute = false, CreateNoWindow = true });
            process!.WaitForExit(); Assert.Equal(0, process.ExitCode);
            try { Assert.Null(links.ResolveArtifact(run, "escape/private.txt")); Assert.Null(links.ResolveArtifact(junction, "private.txt")); }
            finally { Directory.Delete(junction); }
        });
    }

    [Fact]
    public async Task UnknownPipelineIsNotGuessedAndCliOnlyRunRequiresUniqueMapping()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-history-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var firstPath = Path.Combine(root, "first"); var secondPath = Path.Combine(root, "second");
            Directory.CreateDirectory(firstPath); Directory.CreateDirectory(secondPath);
            var first = ProjectCatalog.Resolve(firstPath); var second = ProjectCatalog.Resolve(secondPath);
            var runs = Path.Combine(root, "shared", "build", "v8-ci");
            var run = Path.Combine(runs, Guid.NewGuid().ToString()); Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), "{\"version\":1,\"started_unix_ms\":1000,\"lifecycle\":{\"phase\":\"terminal\"},\"terminal_exit\":\"success\",\"states\":{},\"artifacts\":{}}");
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            var mapping = new HistoryProjectMapping(first, Path.Combine(root, "shared", "v8ci.yaml"), [runs]);
            var entry = Assert.Single(await new HistoryIndex(mappings: [mapping]).LoadAsync(first, CancellationToken.None));
            Assert.Null(entry.Pipeline); Assert.Equal("Неизвестен", entry.PipelineLabel);
            Assert.Equal(run, entry.RunRoot);
            var ambiguous = new HistoryProjectMapping(second, mapping.ConfigurationPath, [runs]);
            Assert.Empty(await new HistoryIndex(mappings: [mapping, ambiguous]).LoadAsync(first, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void WithDirectory(Action<string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-result-links-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try { action(root); } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GuiMetadataIdentifiesSharedRootAndHistorySortsNewestFirst()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-history-metadata-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var firstPath = Path.Combine(root, "first"); var secondPath = Path.Combine(root, "second");
            Directory.CreateDirectory(firstPath); Directory.CreateDirectory(secondPath);
            var first = ProjectCatalog.Resolve(firstPath); var second = ProjectCatalog.Resolve(secondPath);
            var runs = Path.Combine(root, "shared", "build", "v8-ci");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var ids = new List<Guid>();
            foreach (var stamp in new[] { 1000, 2000 })
            {
                var id = Guid.NewGuid(); ids.Add(id); var run = Path.Combine(runs, id.ToString()); Directory.CreateDirectory(run);
                await File.WriteAllTextAsync(Path.Combine(run, "run.json"), $"{{\"version\":1,\"started_unix_ms\":{stamp},\"profile\":\"local\",\"lifecycle\":{{\"phase\":\"terminal\"}},\"terminal_exit\":\"success\",\"states\":{{}},\"artifacts\":{{}}}}");
                await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
                var snapshot = new OperationSnapshot(Guid.NewGuid(), first, OperationKind.Run, Path.Combine(root, "v8-ci.exe"), ["run", "nightly"], first.RepositoryPath,
                    new Dictionary<string, string>(), []);
                registry.Reserve(snapshot); registry.AttachRun(snapshot.Id, id, run); registry.Release(snapshot.Id, 0);
            }
            var config = Path.Combine(root, "shared", "v8ci.yaml");
            var index = new HistoryIndex(registry, [new(first, config, [runs]), new(second, config, [runs])]);
            var history = await index.LoadAsync(first, CancellationToken.None);
            Assert.Equal(new[] { ids[1], ids[0] }, history.Select(entry => entry.RunId));
            Assert.All(history, entry => { Assert.Equal("nightly", entry.Pipeline); Assert.Equal("local", entry.Profile); Assert.NotNull(entry.OperationId); });
            Assert.Empty(await index.LoadAsync(second, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
}
