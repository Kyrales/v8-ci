using System.IO;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class ReadinessTests
{
    [Theory]
    [InlineData("required environment variable ALLURE_LOCK_ROOT is missing", "ALLURE_LOCK_ROOT")]
    [InlineData("pipeline ci-local has 2 VA groups but databases.va has 1 names", "2")]
    [InlineData("registered server database Ref is missing: syntax_ci", "syntax_ci")]
    [InlineData("invalid YAML configuration: unexpected token", "YAML")]
    [InlineData("unknown pipeline step v8.unknown", "v8.unknown")]
    [InlineData("all VA groups must declare the same needs", "needs")]
    [InlineData("unexpected internal validation error", "Ошибка CLI. unexpected internal validation error")]
    public async Task FailedValidationExplainsProblemInRussianAndKeepsTechnicalDetails(string diagnostic, string expected)
    {
        await WithReadyProject(async (project, documents, _) => {
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false)), new Dictionary<string, string> {
                    ["V8CI_TEST_VALIDATE_EXIT"] = "2", ["V8CI_TEST_VALIDATE_DIAGNOSTIC"] = diagnostic }, sensitiveValues: []);
            var result = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.False(result.CanRun);
            Assert.All(result.Diagnostics, text => Assert.Matches("[А-Яа-яЁё]", text));
            Assert.Contains(result.Diagnostics, text => text.Contains(expected, StringComparison.Ordinal));
            Assert.DoesNotContain(diagnostic, result.Diagnostics);
            Assert.DoesNotContain(result.Diagnostics, text => text.Contains("v8-ci version"));
            Assert.Contains(diagnostic, result.TechnicalDiagnostics);
        });
    }
    [Fact]
    public async Task CancelledValidationWaitsForCliCleanup()
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            var marker = Path.Combine(root, "validation");
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false)),
                new Dictionary<string, string> { ["V8CI_TEST_VALIDATE_WAIT"] = marker }, sensitiveValues: []);
            using var cancellation = new CancellationTokenSource();
            var check = new ReadinessService().CheckAsync(snapshot, cancellation.Token);
            async Task WaitFor(string suffix)
            {
                var limit = DateTime.UtcNow.AddSeconds(10);
                while (!File.Exists(marker + suffix) && DateTime.UtcNow < limit) await Task.Delay(10);
                Assert.True(File.Exists(marker + suffix));
            }
            try
            {
                await WaitFor(".ready"); cancellation.Cancel(); await WaitFor(".cancel");
                await Task.Delay(50);
                Assert.False(check.IsCompleted);
            }
            finally
            {
                cancellation.Cancel(); await File.WriteAllTextAsync(marker + ".release", "release");
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(10)));
                await WaitFor(".closed");
            }
        });
    }
    [Fact]
    public async Task UnsafeStagedToolExplainsAccessRightsWithoutChangingThem()
    {
        await WithReadyProject(async (project, documents, _) =>
        {
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false)), new Dictionary<string, string> {
                    ["V8CI_TEST_VALIDATE_EXIT"] = "3",
                    ["V8CI_TEST_VALIDATE_DIAGNOSTIC"] = "trusted file owner, mode or ACL is unsafe" }, sensitiveValues: []);
            var result = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.False(result.CanRun);
            Assert.Contains(result.Diagnostics, text => text.Contains("права", StringComparison.Ordinal) && text.Contains("EXE", StringComparison.Ordinal));
        });
    }
    [Fact]
    public async Task UnsupportedRunnerExplainsRequiredVersionWithoutInstallingAnything()
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            var calls = Path.Combine(root, "calls.jsonl");
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents, new RunRequest(new RunSelection("local", "ci", false)),
                new Dictionary<string, string> { ["V8CI_TEST_CALLS"] = calls, ["V8CI_TEST_VALIDATE_EXIT"] = "3",
                    ["V8CI_TEST_VALIDATE_DIAGNOSTIC"] = "unsupported v8-runner version 0.5.5; expected at least 0.11.2" }, sensitiveValues: []);
            var result = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.False(result.CanRun);
            Assert.Contains(result.Diagnostics, text => text.Contains("Установите", StringComparison.Ordinal) && text.Contains("0.11.2", StringComparison.Ordinal));
            Assert.Contains(result.Diagnostics, text => text.Contains("0.5.5", StringComparison.Ordinal));
            Assert.DoesNotContain(await File.ReadAllLinesAsync(calls), text => text.Contains("install", StringComparison.Ordinal));
        });
    }
    private static string TestExecutable => Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");

    [Fact]
    public async Task RealCliReadinessValidatesWithoutCreatingRun()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_COMPANION_ACCEPTANCE");
        var runnerSource = Environment.GetEnvironmentVariable("V8CI_GUI_RUNNER_FIXTURE");
        if (executable is null || runnerSource is null) return;
        await WithReadyProject(async (project, documents, root) =>
        {
            var runner = Path.Combine(root, "test-runner.exe"); File.Copy(runnerSource, runner);
            await File.WriteAllTextAsync(Path.ChangeExtension(runner, ".release"), "release");
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            environment["V8_CI_RUNNER"] = runner;
            var before = documents.Documents.Where(file => File.Exists(file.Path)).ToDictionary(file => file.Path, file => File.ReadAllBytes(file.Path));
            var snapshot = new CommandBuilder(executable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false)), environment, sensitiveValues: []);
            var result = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.True(result.CanRun, string.Join("\n", result.Diagnostics));
            Assert.True(await result.IsCurrentAsync(snapshot, CancellationToken.None));
            var planSnapshot = new CommandBuilder(executable).Create(project, documents, new PlanRequest("ci", "local"), environment, sensitiveValues: []);
            var plan = await new CliClient().StartAsync(planSnapshot, CancellationToken.None);
            var planLines = new List<CliOutput>();
            await foreach (var line in plan.Output.ReadAllAsync()) planLines.Add(line);
            Assert.Equal(0, await plan.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.NotEmpty(planLines);
            var planText = string.Join("\n", planLines.Where(line => line.Stream == CliOutputStream.StandardError).Select(line => line.Text));
            var jsonStart = planText.IndexOf('{');
            Assert.True(jsonStart >= 0);
            var stages = CliPlan.Parse(planText[jsonStart..]);
            Assert.Equal(new[] { "v8.prepare", "v8.cleanup" }, stages.Select(stage => stage.Id));
            Assert.Contains("v8.prepare", stages[1].Dependencies);
            Assert.False(Directory.Exists(Path.Combine(project.RepositoryPath, ".v8-ci", "runs")));
            Assert.False(Directory.Exists(Path.Combine(project.RepositoryPath, "build")));
            foreach (var file in before) Assert.Equal(file.Value, await File.ReadAllBytesAsync(file.Key));
            // Exercise the same defaults and common save used by the staged Run panel.
            var stagedCli = Path.Combine(root, "v8-ci.exe"); File.Copy(executable, stagedCli);
            var policy = documents.HostPolicy!;
            var continuation = StagedPolicyDefaults.Create(project, policy.Settings.Continuation,
                Path.Combine(root, "continuation"), [stagedCli, runner]);
            StagedPolicyDefaults.PrepareDirectories(continuation);
            policy.SetSettings(policy.Settings with { Staged = true, Continuation = continuation });
            await File.WriteAllTextAsync(Path.Combine(project.RepositoryPath, "seed.1CD"), "test-only seed");
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "seed"], "seed.1CD");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var context = Path.Combine(project.RepositoryPath, "context.json");
            await File.WriteAllTextAsync(context, JsonSerializer.Serialize(new {
                provider = "gitflic", project = "https://gitflic.ru/company/gui-fixture", pipeline_id = "42",
                pipeline_number = "42", logical_job_name = "test", commit_sha = "0123456789abcdef",
                ref_name = "develop", ref_kind = "branch", source = "push", actor = "tester",
                pipeline_url = "https://gitflic.ru/company/gui-fixture/pipeline/42" }));
            var handoff = Path.Combine(continuation.CiExportRoots[0], "handoff");
            var stagedBefore = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, File.ReadAllBytes);
            var stagedSnapshot = new CommandBuilder(stagedCli).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false), new StagedOptions("v8.prepare", context, HandoffOut: handoff)),
                environment, sensitiveValues: []);
            var stagedResult = await new ReadinessService().CheckAsync(stagedSnapshot, CancellationToken.None);
            Assert.True(stagedResult.CanRun, string.Join("\n", stagedResult.Diagnostics));
            Assert.True(await stagedResult.IsCurrentAsync(stagedResult.PreparedSnapshot, CancellationToken.None));
            Assert.False(Directory.Exists(handoff));
            Assert.Empty(Directory.GetFileSystemEntries(continuation.ManagedStateRoots["default"]));
            Assert.Empty(Directory.GetFileSystemEntries(continuation.DurableLockRoot));
            Assert.Equal(stagedBefore.Keys.Order(), Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order());
            foreach (var file in stagedBefore) Assert.Equal(file.Value, await File.ReadAllBytesAsync(file.Key));
            if (Environment.GetEnvironmentVariable("V8CI_GUI_COMPANION_REPORT") is { } report)
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { executable, result.ExecutableHash, result.CanRun, result.Diagnostics, unchangedFiles = before.Count, createdRun = false, runner = "test-only 0.11.2", commands = new[] { "validate", "plan", "validate --staged" }, planOutputLines = planLines.Count,
                    stagedCanRun = stagedResult.CanRun, stagedUnchangedFiles = stagedBefore.Count, stagedCreatedRunOrHandoff = false }));
        });
    }

    [Fact]
    public async Task ChangedFilesInvalidateSuccessfulReadiness()
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            var calls = Path.Combine(root, "calls.jsonl");
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false)), new Dictionary<string, string> { ["V8CI_TEST_CALLS"] = calls });
            var readiness = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.True(readiness.CanRun, string.Join("\n", readiness.Diagnostics));
            Assert.True(await readiness.IsCurrentAsync(snapshot, CancellationToken.None));
            foreach (var line in await File.ReadAllLinesAsync(calls))
            {
                var args = JsonSerializer.Deserialize<string[]>(line)!;
                Assert.True(args.Contains("--version") || args.Contains("--help") || args.Contains("validate"));
                if (!args.Contains("--help")) Assert.DoesNotContain("run", args);
            }
            await File.AppendAllTextAsync(documents.ConfigurationPath, "# changed outside GUI\n");
            Assert.False(await readiness.IsCurrentAsync(snapshot, CancellationToken.None));
            var rejected = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.False(rejected.CanRun);
        });
    }

    [Fact]
    public async Task DockerReadinessPassesPinnedIdentityAndRejectsChangedDaemon()
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "image"], "registry.example/ci:latest");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var state = Path.Combine(root, "docker-state.json"); var calls = Path.Combine(root, "cli-calls.jsonl");
            var imageId = "sha256:" + new string('a', 64);
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId }));
            var docker = new DockerRuntime(TestExecutable, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents, new RunRequest(new RunSelection("local", "ci", false)),
                new Dictionary<string, string> { ["V8CI_TEST_CALLS"] = calls }, sensitiveValues: []);
            var result = await new ReadinessService(docker).CheckAsync(snapshot, CancellationToken.None);
            Assert.True(result.CanRun, string.Join("\n", result.Diagnostics));
            Assert.Equal(imageId, result.DockerImageId);
            Assert.Equal("desktop-linux", result.DockerContext);
            var validation = Assert.Single((await File.ReadAllLinesAsync(calls)).Select(line => JsonSerializer.Deserialize<string[]>(line)!), args => args.Contains("validate") && !args.Contains("--help"));
            Assert.Contains("--expected-docker-endpoint", validation); Assert.Contains("--expected-docker-image-id", validation);
            Assert.Contains(imageId, validation);
            Assert.Contains(imageId, result.PreparedSnapshot.Arguments);
            Assert.Contains("docker-tag|npipe:////./pipe/dockerDesktopLinuxEngine|registry.example/ci:latest", result.PreparedSnapshot.ResourceKeys);
            Assert.True(await result.IsCurrentAsync(result.PreparedSnapshot, CancellationToken.None));
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux",
                endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId, imageMissing = true }));
            var missing = await new ReadinessService(docker).CheckAsync(snapshot, CancellationToken.None);
            Assert.False(missing.CanRun);
            var error = Assert.Single(missing.Diagnostics);
            Assert.Contains("Образ «registry.example/ci:latest» отсутствует в Docker", error);
            Assert.DoesNotContain("desktop-linux", error);
            Assert.Contains(missing.TechnicalDiagnostics, line => line.Contains("docker --context desktop-linux image inspect") && line.Contains("код 1"));
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "tcp://changed.example:2376", imageId }));
            Assert.False(await result.IsCurrentAsync(result.PreparedSnapshot, CancellationToken.None));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstReadinessAfterApplyingImageRejectsRetagOrChangedEndpoint(bool changedEndpoint)
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            const string reference = "registry.example/ci:latest";
            const string endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
            var id = "sha256:" + new string('a', 64);
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "image"], reference);
            var settings = await V8Ci.Gui.Docker.ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.RecordAppliedImage("local", new(reference, id, 1, "desktop-linux", endpoint, "fingerprint"));
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(project, CancellationToken.None);
            await V8Ci.Gui.Docker.ImageSettings.LoadAsync(reloaded, CancellationToken.None);
            var env = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(root, "environment"), CancellationToken.None);
            await PolicyWorkspace.LoadAsync(reloaded, env, Path.Combine(root, "policies"), CancellationToken.None);
            var state = Path.Combine(root, "changed-docker.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux",
                endpoint = changedEndpoint ? "tcp://changed.example:2376" : endpoint, imageId = changedEndpoint ? id : "sha256:" + new string('b', 64) }));
            var snapshot = new CommandBuilder(TestExecutable).Create(project, reloaded, new RunRequest(new("local", "ci", false)), new Dictionary<string, string>());
            var result = await new ReadinessService(new DockerRuntime(TestExecutable,
                new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state })).CheckAsync(snapshot, CancellationToken.None);
            Assert.False(result.CanRun);
            if (changedEndpoint)
            {
                Assert.Null(result.UpdatedDockerImage);
                Assert.Contains(result.Diagnostics, message => message.Contains("подключение Docker", StringComparison.Ordinal));
            }
            else
            {
                Assert.Equal("sha256:" + new string('b', 64), result.UpdatedDockerImage?.ImageId);
                Assert.Contains(result.Diagnostics, message => message.Contains("новой сборки", StringComparison.Ordinal));
            }
        });
    }

    [Fact]
    public async Task ChangesDuringValidationCannotBecomeReady()
    {
        await WithReadyProject(async (project, documents, _) =>
        {
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false)),
                new Dictionary<string, string> { ["V8CI_TEST_MUTATE_PATH"] = documents.ConfigurationPath });
            var result = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.False(result.CanRun);
        });
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    [InlineData("retag")]
    [InlineData("endpoint")]
    [InlineData("save-failed")]
    public async Task ExternalRebuildCanBeConfirmedDuringNormalCheck(string scenario)
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            const string reference = "registry.example/ci:latest";
            const string endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
            var oldId = "sha256:" + new string('a', 64); var newId = "sha256:" + new string('b', 64);
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "image"], reference);
            var settings = await V8Ci.Gui.Docker.ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.RecordAppliedImage("local", new(reference, oldId, 1, "desktop-linux", endpoint, "fingerprint"));
            documents.HostPolicy!.SelectProfile("local");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            var saver = new SaveCoordinator(Path.Combine(root, "backups"));
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(project, CancellationToken.None);
            await V8Ci.Gui.Docker.ImageSettings.LoadAsync(reloaded, CancellationToken.None);
            var env = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(root, "environment"), CancellationToken.None);
            await PolicyWorkspace.LoadAsync(reloaded, env, Path.Combine(root, "policies"), CancellationToken.None);
            var state = Path.Combine(root, "rebuilt-docker.json");
            Task SetState(string id, string host) => File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = host, imageId = id }));
            await SetState(newId, endpoint);
            var calls = Path.Combine(root, "calls.jsonl");
            using var model = new V8Ci.Gui.Views.RunViewModel(reloaded, env, TestExecutable,
                new ReadinessService(new DockerRuntime(TestExecutable, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state })),
                () => new Dictionary<string, string> { ["V8CI_TEST_CALLS"] = calls });
            model.SelectedProfile = model.Profiles.Single(profile => profile.Name == "local"); model.SelectedPipeline = "ci";
            var prompts = 0;
            model.ConfirmUpdatedDockerImage = async message =>
            {
                prompts++; Assert.Contains(reference, message); Assert.False(model.CanCheck);
                if (scenario == "retag") await SetState("sha256:" + new string('c', 64), endpoint);
                if (scenario == "endpoint") await SetState(newId, "tcp://changed.example:2376");
                return scenario != "decline";
            };
            model.SaveUpdatedDockerImage = async ct => scenario != "save-failed" && (await saver.SaveAsync(reloaded, new HashSet<string>(), ct)).Success;
            Assert.Equal(scenario == "accept", await model.CheckAsync(CancellationToken.None));
            Assert.Equal(1, prompts);
            Assert.Equal(scenario == "accept", model.CanRun);
            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(settings.Document.Path));
            Assert.Equal(scenario == "accept" ? newId : oldId, saved.RootElement.GetProperty("appliedImages")[0].GetProperty("imageId").GetString());
            if (scenario == "accept")
            {
                Assert.True(await model.CheckAsync(CancellationToken.None)); Assert.Equal(1, prompts);
                var validation = (await File.ReadAllLinesAsync(calls)).Select(line => JsonSerializer.Deserialize<string[]>(line)!).First(args => args.Contains("validate") && !args.Contains("--help"));
                Assert.Equal(newId, validation[Array.IndexOf(validation, "--expected-docker-image-id") + 1]);
            }
        });
    }

    [Fact]
    public async Task ExternalRebuildOfCurrentPcImageUpdatesUserStoreWithoutLegacy()
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            const string reference = "local/project:8.5.4.2072_no-edt_dt";
            const string endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
            var oldId = "sha256:" + new string('a', 64); var newId = "sha256:" + new string('b', 64);
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "local", "executor", "image"], reference);
            documents.HostPolicy!.SelectProfile("local");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), default)).Success);
            var reloaded = await DocumentSet.LoadAsync(project, default);
            var environment = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(root, "environment"), default);
            await PolicyWorkspace.LoadAsync(reloaded, environment, Path.Combine(root, "policies"), default);
            var store = new V8Ci.Gui.Servers.LocalImageSettingsStore(Path.Combine(root, "local-preferences"));
            await store.SaveAsync(V8Ci.Gui.Servers.LocalProjectKey.From(reloaded), new(new(), [new("local", new(reference, oldId, 1, "desktop-linux", endpoint, "fingerprint"), "desktop-engine")]), default);
            var state = Path.Combine(root, "rebuilt.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint, imageId = newId }));
            using var model = new V8Ci.Gui.Views.RunViewModel(reloaded, environment, TestExecutable,
                new ReadinessService(new DockerRuntime(TestExecutable, new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"] = state })),
                () => new Dictionary<string,string>(), localImages: store);
            model.SelectedProfile = model.Profiles.Single(value => value.Name == "local"); model.SelectedPipeline = "ci";
            model.ConfirmUpdatedDockerImage = _ => Task.FromResult(true);
            model.SaveUpdatedDockerImage = _ => throw new InvalidOperationException("Legacy saving must not be called");
            Assert.True(await model.CheckAsync(default), model.Error);
            Assert.Equal(newId, store.Read(V8Ci.Gui.Servers.LocalProjectKey.From(reloaded))!.WorkingImage!.Image.Id);
            Assert.Equal(oldId, store.Read(V8Ci.Gui.Servers.LocalProjectKey.From(reloaded))!.PreviousImage!.Image.Id);
            Assert.DoesNotContain(reloaded.Documents, document => document.Role == DocumentRole.DockerPreferences);
        });
    }

    [Fact]
    public async Task StagedPreflightDoesNotStartRun()
    {
        await WithReadyProject(async (project, documents, root) =>
        {
            var calls = Path.Combine(root, "calls.jsonl");
            var context = Path.Combine(project.RepositoryPath, "context.json"); await File.WriteAllTextAsync(context, "{}");
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false), new StagedOptions("v8.cleanup", context, null, null, "handoff")),
                new Dictionary<string, string> { ["V8CI_TEST_CALLS"] = calls });
            var result = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.True(result.CanRun, string.Join("\n", result.Diagnostics));
            var validation = Assert.Single((await File.ReadAllLinesAsync(calls)).Select(line => JsonSerializer.Deserialize<string[]>(line)!), args => args.Contains("validate") && !args.Contains("--help"));
            Assert.Contains("--staged", validation);
            Assert.Contains("--pipeline", validation);
            await File.WriteAllTextAsync(context, "{\"changed\":true}");
            Assert.False(await result.IsCurrentAsync(snapshot, CancellationToken.None));
        });
    }

    [Theory]
    [InlineData("2")]
    [InlineData("3")]
    public async Task FailedValidationCannotEnableRun(string exit)
    {
        await WithReadyProject(async (project, documents, _) =>
        {
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new RunSelection("local", "ci", false)), new Dictionary<string, string> { ["V8CI_TEST_VALIDATE_EXIT"] = exit });
            var result = await new ReadinessService().CheckAsync(snapshot, CancellationToken.None);
            Assert.False(result.CanRun);
            Assert.NotEmpty(result.Diagnostics);
        });
    }

    private static async Task WithReadyProject(Func<ProjectIdentity, DocumentSet, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-readiness-" + Guid.NewGuid());
        var repository = Path.Combine(root, "project"); Directory.CreateDirectory(repository);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(repository, "v8ci.yaml"), "version: 2\ninfobase: {type: file}\nprofiles:\n  local:\n    executor: {type: local}\npipelines: {ci: [v8.prepare, v8.cleanup]}\n");
            await File.WriteAllTextAsync(Path.Combine(repository, "v8project.yaml"), "basePath: .\nworkPath: build\ninfobase:\n  connection: File=placeholder\n");
            var project = ProjectCatalog.Resolve(repository);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), CancellationToken.None);
            var policy = await PolicyWorkspace.LoadAsync(documents, environment, Path.Combine(root, "policies"), CancellationToken.None);
            policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            var saved = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(saved.Success, string.Join("\n", saved.Diagnostics));
            Assert.True(policy.IsTrusted); Assert.True(documents.CanExecute);
            await action(project, documents, root);
        }
        finally { Directory.Delete(root, true); }
    }
}
