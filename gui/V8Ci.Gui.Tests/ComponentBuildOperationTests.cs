using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ComponentBuildOperationTests
{
    [Fact]
    public async Task DefaultWorkspaceUsesCanonicalPrivateDirectory()
    {
        var workspace = ComponentImageRecipe.CreateWorkspace();
        try { Assert.Equal(workspace, ProjectCatalog.Resolve(workspace).RepositoryPath, ignoreCase: true); }
        finally { await BuildContext.ClearPreparedAsync(workspace, new HashSet<string>(), CancellationToken.None); }
    }
    [Theory]
    [InlineData("success", true)]
    [InlineData("layout", true)]
    [InlineData("success", false)]
    public async Task GuiComponentBuildAppliesOnlyVerifiedImageToSelectedProfile(string scenario, bool edt)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-gui-").FullName;
        try
        {
            var seed = Path.Combine(root, "1Cv8.1CD"); await File.WriteAllTextAsync(seed, "source unchanged");
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nprofiles:\n  file:\n    executor: {type: docker, image: '${CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "format: " + (edt ? "EDT" : "DESIGNER") + "\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n");
            var env = Path.Combine(root, ".env"); await File.WriteAllTextAsync(env, "CI_IMAGE=old:tag\n");
            var state = Path.Combine(root, "docker.json"); var calls = Path.Combine(root, "calls.jsonl");
            await File.WriteAllTextAsync(state, new JsonObject { ["components"] = true, ["context"] = "fixture-context", ["endpoint"] = Endpoint,
                ["targetReference"] = "fixture-ci:target", ["candidateId"] = Id('d'), ["scenario"] = scenario,
                ["images"] = new JsonArray(Image("platform:fixture", Id('a'), "onec.version", "8.3.27.1859"), Image("edt:fixture", Id('b'), "edt.version", "2026.1.2"), Image("fixture-ci:target", Id('c'))) }.ToJsonString());
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            await environment.UsePlainFileAsync(env, CancellationToken.None); environment.AcceptPlaintextPaths([env]);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            foreach (var pair in new Dictionary<string, string> { ["mode"] = "components", ["dockerContext"] = "fixture-context", ["profile"] = "file",
                ["components.platformImage"] = "platform:fixture", ["components.edtImage"] = "edt:fixture", ["components.onecVersion"] = "8.3.27.1859", ["components.edtVersion"] = "2026.1.2",
                ["distributions.seed"] = seed, ["seed"] = "file", ["repository"] = "fixture-ci", ["tag"] = "target" }) settings.Set(pair.Key, pair.Value);
            settings.Set("applyAfterBuild", true);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            async Task<bool> Save(CancellationToken token)
            {
                foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
                return (await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), token)).Success;
            }
            Assert.True(await Save(CancellationToken.None));
            using var model = new DockerViewModel(documents, environment, settings, registry, Fixture, inheritedEnvironment: () => new Dictionary<string, string>(),
                probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls }, buildEnvironmentRoot: Path.Combine(root, "build-protected"));
            model.ResolveBeforeOperation = Save; model.SaveAfterSuccess = Save; model.ConfirmImageApplication = _ => Task.FromResult(true);
            model.Reference = model.BuildReference; // Explicit confirmation of the recipe target.
            Assert.True(model.CanBuild);
            var succeeded = await model.BuildAsync(CancellationToken.None);
            Assert.True((scenario == "success") == succeeded, model.Error);
            Assert.Empty(model.PreparedContexts); Assert.False(model.HasPreparedContexts);
            if (!succeeded)
            {
                Assert.Contains(model.Log, line => line.Text.Contains("Итог: Сборка не выполнена") && line.Text.Contains(model.Error!));
                Assert.False(model.ImageReady); Assert.False(model.EnvironmentApplied);
                Assert.Equal("old:tag", environment.ReadValue("CI_IMAGE"));
                Assert.Equal("CI_IMAGE=old:tag\n", await File.ReadAllTextAsync(env));
                Assert.Empty(registry.Active); Assert.NotNull(model.Error); return;
            }
            Assert.True(model.ImageReady); Assert.True(model.EnvironmentApplied); Assert.Equal("fixture-ci:target", environment.ReadValue("CI_IMAGE"));
            Assert.Null(model.ActiveOperationId);
            Assert.Equal(Assert.Single(registry.Records).Id, model.DisplayOperationId);
            Assert.Contains("fixture-ci:target", await File.ReadAllTextAsync(env)); Assert.Empty(registry.Active);
            Assert.Equal(Id('d'), Assert.Single(registry.Records).DockerImageId);
            Assert.Contains(model.Log, line => line.Text.Contains("Итог: Образ собран") && line.Text.Contains("fixture-ci:target") && line.Text.Contains(Id('d')));
            Assert.Contains("FROM platform:fixture", model.DockerfilePreview);
            Assert.Equal(edt ? 2 : 1, Assert.Single(registry.Records).ComponentBuild!.ComponentImageIds.Count);
            if (!edt) Assert.DoesNotContain("edt", await File.ReadAllTextAsync(calls), StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledBuildRetainsCandidateAliasesContextAndTargetReservation(bool edt)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-cancel-").FullName;
        try
        {
            var seed = Path.Combine(root, "1Cv8.1CD"); await File.WriteAllTextAsync(seed, "source unchanged");
            var state = Path.Combine(root, "docker.json"); var marker = Path.Combine(root, "build-started");
            var fixture = new JsonObject { ["components"] = true, ["context"] = "fixture-context", ["endpoint"] = Endpoint,
                ["targetReference"] = "fixture-ci:target", ["candidateId"] = Id('d'), ["scenario"] = "success", ["buildWait"] = marker,
                ["images"] = new JsonArray(Image("platform:fixture", Id('a'), "onec.version", "8.3.27.1859"), Image("edt:fixture", Id('b'), "edt.version", "2026.1.2"), Image("fixture-ci:target", Id('c'))) };
            await File.WriteAllTextAsync(state, fixture.ToJsonString());
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, Fixture, [], root, new Dictionary<string, string>(), [], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new ComponentBuildOperation(Fixture, registry, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state }, storageRoot: root);
            var running = operation.BuildAsync(owner, new DockerBuildSettings { RequiresEdt = edt, Method = "components", Context = "fixture-context",
                ComponentPlatformImage = "platform:fixture", ComponentEdtImage = "edt:fixture", OnecVersion = "8.3.27.1859", EdtVersion = "2026.1.2", Repository = "fixture-ci", Tag = "target", SeedPath = seed }, CancellationToken.None);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (!File.Exists(marker)) await Task.Delay(20, deadline.Token);
            Assert.NotNull(operation.ActiveOperationId); await operation.CancelAsync();
            var result = await running.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(result.Succeeded); Assert.True(result.Uncertain);
            var record = Assert.Single(registry.Active); Assert.Equal(OperationState.Unknown, record.State);
            Assert.Equal(Id('c'), record.ComponentBuild!.OldTargetId); Assert.Equal(edt ? 2 : 1, record.ComponentBuild.ComponentImageIds.Count);
            Assert.True(Directory.Exists(operation.WorkspaceDirectory));
            await Assert.ThrowsAsync<IOException>(() => BuildContext.ClearPreparedAsync(operation.WorkspaceDirectory!, registry.GetLockedPaths(), CancellationToken.None));
            Assert.Equal("source unchanged", await File.ReadAllTextAsync(seed));
            registry.Detach(record.Id); await BuildContext.ClearPreparedAsync(operation.WorkspaceDirectory!, registry.GetLockedPaths(), CancellationToken.None);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveCiBlocksTargetRebuildWithoutOverride(bool anotherProject)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-busy-").FullName;
        try
        {
            var seed = Path.Combine(root, "1Cv8.1CD"); await File.WriteAllTextAsync(seed, "unchanged");
            var state = Path.Combine(root, "docker.json"); var calls = Path.Combine(root, "calls.jsonl");
            await File.WriteAllTextAsync(state, new JsonObject { ["components"] = true, ["context"] = "fixture-context", ["endpoint"] = Endpoint,
                ["targetReference"] = "fixture-ci:target", ["candidateId"] = Id('d'), ["scenario"] = "success",
                ["images"] = new JsonArray(Image("fixture-ci:target", Id('c'))) }.ToJsonString());
            var project = ProjectCatalog.Resolve(root);
            var runningProject = anotherProject ? ProjectCatalog.Resolve(Directory.CreateDirectory(Path.Combine(root, "other-project")).FullName) : project;
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var running = new OperationSnapshot(Guid.NewGuid(), runningProject, OperationKind.Run, Fixture, [], runningProject.RepositoryPath,
                new Dictionary<string, string>(), [], [], resourceKeys: ["docker-tag|" + Endpoint + "|fixture-ci:target"]);
            registry.Reserve(running);
            using var operation = new ComponentBuildOperation(Fixture, registry,
                new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls }, storageRoot: root);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, Fixture, [], root, new Dictionary<string, string>(), [], []);
            var result = await operation.BuildAsync(owner, new DockerBuildSettings { Method = "components", Context = "fixture-context",
                ComponentPlatformImage = "platform:fixture", ComponentEdtImage = "edt:fixture", OnecVersion = "8.3.27.1859", EdtVersion = "2026.1.2",
                Repository = "fixture-ci", Tag = "target", SeedPath = seed }, CancellationToken.None);
            Assert.False(result.Succeeded); Assert.False(result.Uncertain); Assert.Equal(running.Id, Assert.Single(registry.Active).Id);
            Assert.Contains("используется", operation.Error); Assert.False(Directory.Exists(operation.WorkspaceDirectory));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(seed));
            Assert.DoesNotContain(await File.ReadAllLinesAsync(calls), line => line.Contains("\"build\"") || line.Contains("\"tag\"") || line.Contains("\"pull\""));
            registry.Release(running.Id, 0);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("success")]
    [InlineData("layout")]
    [InlineData("build-failure")]
    [InlineData("promotion-inspect")]
    [InlineData("external-target")]
    [InlineData("digest-present")]
    [InlineData("digest-missing")]
    [InlineData("cleanup")]
    [InlineData("cached")]
    public async Task ComponentsBuildUsesOwnedCandidateAndPreservesWorkingTargetOnFailure(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-operation-").FullName;
        try
        {
            var seed = Path.Combine(root, "1Cv8.1CD"); await File.WriteAllTextAsync(seed, "source unchanged");
            var state = Path.Combine(root, "docker.json"); var calls = Path.Combine(root, "calls.jsonl");
            var platformReference = scenario.StartsWith("digest-") ? "platform@sha256:" + new string('f', 64) : "platform:fixture";
            var platform = Image(platformReference, Id('a'), "onec.version", "8.3.27.1859");
            var fixture = new JsonObject { ["components"] = true, ["context"] = "fixture-context", ["endpoint"] = Endpoint,
                ["targetReference"] = "fixture-ci:target", ["candidateId"] = Id(scenario == "cached" ? 'c' : 'd'), ["scenario"] = scenario,
                ["images"] = new JsonArray(platform, Image("edt:fixture", Id('b'), "edt.version", "2026.1.2"), Image("fixture-ci:target", Id('c'))) };
            if (scenario == "digest-missing") { fixture["images"]!.AsArray().Remove(platform); fixture["pullImages"] = new JsonArray(platform); }
            await File.WriteAllTextAsync(state, fixture.ToJsonString());
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, Fixture, [], root, new Dictionary<string, string>(), [], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new ComponentBuildOperation(Fixture, registry,
                new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls }, storageRoot: root);
            var result = await operation.BuildAsync(owner, new DockerBuildSettings { Method = "components", Context = "fixture-context",
                ComponentPlatformImage = platformReference, ComponentEdtImage = "edt:fixture", OnecVersion = "8.3.27.1859", EdtVersion = "2026.1.2",
                Repository = "fixture-ci", Tag = "target", SeedPath = seed, SeedMode = "file" }, CancellationToken.None);
            var expectedSuccess = scenario is "success" or "cached" || scenario.StartsWith("digest-");
            Assert.True(expectedSuccess == result.Succeeded, operation.Error + " | " + operation.Status);
            Assert.Equal("source unchanged", await File.ReadAllTextAsync(seed));
            var images = JsonNode.Parse(await File.ReadAllTextAsync(state))!["images"]!.AsArray();
            var target = images.Single(image => image!["reference"]!.GetValue<string>() == "fixture-ci:target")!;
            Assert.Equal(scenario == "cached" ? Id('c') : expectedSuccess ? Id('d') : scenario == "external-target" ? Id('e') : Id('c'), target["id"]!.GetValue<string>());
            if (scenario == "cleanup")
            {
                Assert.True(result.Uncertain); Assert.Null(result.Image);
                Assert.Equal(OperationState.Unknown, Assert.Single(registry.Active).State);
                Assert.True(Directory.Exists(operation.WorkspaceDirectory));
                registry.Detach(result.OperationId!.Value);
                await BuildContext.ClearPreparedAsync(operation.WorkspaceDirectory!, registry.GetLockedPaths(), CancellationToken.None);
            }
            else { Assert.False(result.Uncertain, operation.Error); Assert.Empty(registry.Active); Assert.False(Directory.Exists(operation.WorkspaceDirectory)); }
            if (scenario == "build-failure")
            {
                Assert.False(result.Uncertain); Assert.Equal(OperationState.Failed, Assert.Single(registry.Records).State);
                Assert.Null(Assert.Single(registry.Records).ProcessId);
                Assert.DoesNotContain(images, image => image!["reference"]!.GetValue<string>().StartsWith("v8-ci-component-", StringComparison.Ordinal));
                Assert.Contains("кодом 1", operation.Error);
            }
            var invocations = (await File.ReadAllLinesAsync(calls)).Select(line => JsonNode.Parse(line)!["args"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray()).ToArray();
            Assert.DoesNotContain(invocations, args => args.Contains("push") || args.Contains("prune") || args.Contains("pwsh") || args.Contains("bash.exe"));
            Assert.All(invocations.Where(args => args[0] == "--context"), args => Assert.Equal("fixture-context", args[1]));
            if (scenario == "layout") Assert.DoesNotContain(invocations, args => args.Contains("build"));
            else
            {
                var build = Assert.Single(invocations, args => args.Contains("build"));
                Assert.NotEqual("fixture-ci:target", build[Array.IndexOf(build, "--tag") + 1]); Assert.DoesNotContain("--pull", build);
            }
            if (expectedSuccess) Assert.Equal("fixture-ci:target", result.Image!.Reference);
            else Assert.NotNull(operation.Error);
            if (scenario.StartsWith("digest-")) Assert.Equal(scenario == "digest-missing", invocations.Any(args => args.Contains("pull")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static JsonObject Image(string reference, string id, string? label = null, string? version = null) => new()
    { ["reference"] = reference, ["id"] = id, ["size"] = 123L, ["labels"] = label is null ? new JsonObject() : new JsonObject { [label] = version } };
    private const string Endpoint = "npipe:////./pipe/fixture";
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
    private static string Id(char value) => "sha256:" + new string(value, 64);
}
