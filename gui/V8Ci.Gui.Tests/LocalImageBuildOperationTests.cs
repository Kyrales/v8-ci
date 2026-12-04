using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageBuildOperationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-build-operation-").FullName;
    [Theory]
    [InlineData("success")]
    [InlineData("build-failure")]
    [InlineData("layout")]
    [InlineData("apply-success")]
    [InlineData("apply-cleanup-failure")]
    [InlineData("cancel")]
    [InlineData("file-password")]
    [InlineData("http-failure")]
    [InlineData("rate-limit")]
    [InlineData("timeout")]
    [InlineData("reuse")]
    [InlineData("reuse-changed")]
    [InlineData("reuse-save")]
    public async Task CandidateIsVerifiedUnderOneReservationWithoutReplacingFinalTag(string scenario)
    {
        var cleanupFailure=scenario=="apply-cleanup-failure";
        if(cleanupFailure)scenario="apply-success";
        var project = ProjectCatalog.Resolve(root);
        var config = Path.Combine(root, "v8ci.yaml"); await File.WriteAllTextAsync(config, "version: 2\nexecutor: {type: docker, image: 'local/previous:tag'}\n");
        var platform = Path.Combine(root, "platform.run"); await File.WriteAllTextAsync(platform, "installer");
        var fileBase = scenario == "file-password";
        var seed = Path.Combine(root, fileBase ? "1Cv8.1CD" : "base.dt"); await File.WriteAllTextAsync(seed, "dump");
        var runner = Path.Combine(root, "v8-runner"); await File.WriteAllTextAsync(runner, "linux runner fixture");
        var runnerHash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(runner)));
        var final = "local/fixture:8.5.4.2072_no-edt_" + (fileBase ? "1cd" : "dt");
        var oldId = "sha256:" + new string('a', 64);
        var statePath = Path.Combine(root, "state.json");
        var state = new JsonObject { ["components"] = true, ["context"] = "desktop-linux",
            ["endpoint"] = "npipe:////./pipe/dockerDesktopLinuxEngine", ["engineId"] = "fixture-engine", ["targetReference"] = final,
            ["scenario"] = scenario, ["candidateId"] = "sha256:" + new string('d', 64), ["images"] = new JsonArray(
                new JsonObject { ["reference"] = final, ["id"] = oldId, ["size"] = 1L, ["labels"] = new JsonObject() }) };
        state["temporaryCleanupFailure"]=cleanupFailure;
        var marker = Path.Combine(root, "build-started");
        if (scenario == "cancel") state["buildWait"] = marker;
        await File.WriteAllTextAsync(statePath, state.ToJsonString());
        var calls = Path.Combine(root, "calls.jsonl");
        var probe = new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"] = statePath, ["V8CI_TEST_DOCKER_CALLS"] = calls };
        var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.DockerBuild, executable, [], root, probe, [config], [],
            new Dictionary<string,string?> { [config] = await ReadinessService.HashAsync(config, default) });
        var identity = await new DockerClient(executable, owner, probe).InspectContextAsync("desktop-linux", default);
        var target = new LocalBuildTarget(new(project.Id, config), null, new(identity, "fixture-engine", "29.1.1"), owner, final, oldId);
        var inputs = new RemoteImageInputs { Base = new(seed), BaseFormat = fileBase ? RemoteBaseFormat.File : RemoteBaseFormat.Dump, Platform = new(platform), PlatformVersion = "8.5.4.2072", EdtVersion = "" };
        inputs = inputs with { RunnerCommit = new string('c', 40), RunnerVersion = "0.11.3", RunnerSha256 = runnerHash };
        var docs = await DocumentSet.LoadAsync(project, default);
        var environment = await EnvironmentWorkspace.LoadAsync(docs, Path.Combine(root, "environment"), default);
        var store = new LocalImageSettingsStore(Path.Combine(root, "local-preferences"));
        await store.SaveAsync(target.Project, new(inputs, []), default);
        var invoked = false;
        var operation = new LocalImageBuild(executable, registry, probe, (selection, _, _) =>
        {
            Assert.Equal(inputs.RunnerCommit, selection.RunnerRevision);
            return scenario switch
            {
            "http-failure" => throw new System.Net.Http.HttpRequestException("download unavailable"),
            "rate-limit" => throw new IOException("Исчерпан лимит запросов GitHub"),
            "timeout" => throw new TimeoutException("probe timed out"),
            _ => Task.FromResult(new RunnerDownload(runner, new string('c', 40), "0.11.3", runnerHash))
            };
        });
        var output=new List<CliOutput>();operation.Output+=output.Add;
        const string password = "synthetic-local-base-password-912";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        LocalServerImageArtifact? reusable = null;
        if (scenario is "reuse" or "reuse-changed" or "reuse-save")
        {
            var prepared = await LocalImageBuild.PrepareContextAsync(project, inputs, runner, "0.11.3", default);
            try
            {
                reusable = new(Guid.NewGuid(), target.Desktop, new(final, oldId, 1, identity.Context, identity.Endpoint, identity.Fingerprint),
                    inputs, await LocalServerImageArtifact.FingerprintAsync(prepared, default, inputs));
            }
            finally { await BuildContext.ClearPreparedAsync(prepared, new HashSet<string>(), default); }
            if (scenario == "reuse-changed") await File.WriteAllTextAsync(seed, "changed base must be rebuilt");
        }
        var building = operation.BuildAndApplyAsync(target, inputs, fileBase ? password : null, new Progress<LocalBuildProgress>(), (candidate, _) =>
        {
            invoked = true;
            Assert.Equal(owner.Id, Assert.Single(registry.Active).Id);
            Assert.True(candidate.Verified);
            Assert.Equal(inputs.RunnerCommit, candidate.Composition!.RunnerCommit);
            Assert.Equal(runnerHash, candidate.Composition.RunnerSha256);
            Assert.Contains(DockerResourceIdentity.Key(identity.Endpoint, final), candidate.Target!.Owner.ResourceKeys);
            if (fileBase)
            {
                var workspace = Assert.Single(registry.Active).ComponentBuild!.WorkspaceDirectory;
                Assert.Contains(password, File.ReadAllText(Path.Combine(workspace, "base-check.args")));
                var context = Directory.GetDirectories(workspace).Single();
                Assert.DoesNotContain(Directory.GetFiles(context, "*", SearchOption.AllDirectories), path => Path.GetFileName(path) == "base-check.args");
            }
            if (scenario == "apply-success") return new LocalImageApplication(store, registry, executable, new SaveCoordinator(Path.Combine(root, "recovery")), probe)
                .ApplyAsync(candidate.Target, candidate, docs, environment, default);
            if (scenario == "reuse-save") return new LocalImageApplication(store, registry, executable, probeEnvironment: probe)
                .SaveTagAsync(candidate.Target, candidate, default);
            return Task.FromResult(new LocalApplyResult(false, false, "Fixture leaves the verified candidate unapplied."));
        }, cancellation.Token, reusable);
        if (scenario == "cancel")
        {
            while (!File.Exists(marker)) { cancellation.Token.ThrowIfCancellationRequested(); await Task.Delay(30, cancellation.Token); }
            cancellation.Cancel();
        }
        var result = await building;
        Assert.True((scenario is "success" or "apply-success" or "file-password" or "reuse" or "reuse-changed" or "reuse-save")==invoked,result.Error);
        Assert.True((scenario is "success" or "apply-success" or "file-password" or "reuse" or "reuse-changed" or "reuse-save")==result.Verified,result.Error);
        Assert.True((scenario == "cancel") == result.Uncertain, result.Error);
        Assert.Single(registry.Records);
        if (scenario == "cancel") Assert.Single(registry.Active); else Assert.Empty(registry.Active);
        Assert.Equal(scenario == "apply-success" ? "sha256:" + new string('d', 64) : oldId, (await new DockerClient(executable, owner, probe).FindTagAsync("desktop-linux", final, default))!.Id);
        var commands = await File.ReadAllTextAsync(calls);
        if(scenario=="apply-success")
        {
            var images=JsonNode.Parse(await File.ReadAllTextAsync(statePath))!["images"]!.AsArray();
            Assert.Equal(cleanupFailure,images.Any(row=>row!["reference"]!.GetValue<string>().StartsWith("v8-ci-current-pc:",StringComparison.Ordinal)));
            if(cleanupFailure)Assert.Contains(output,line=>line.Text.Contains("не очищен",StringComparison.Ordinal));
            Assert.Contains(images,row=>row!["reference"]!.GetValue<string>()==final);
        }
        if(scenario is "rate-limit" or "http-failure" or "timeout" or "reuse" or "reuse-save")
        {
            Assert.DoesNotContain("\"build\"",commands);
            Assert.DoesNotContain("\"run\"",commands);
        }
        if (scenario == "reuse") Assert.Equal(reusable!.BuildOperationId, result.BuildOperationId);
        if (scenario == "reuse-changed")
        {
            Assert.Equal(owner.Id, result.BuildOperationId);
            Assert.Contains("\"build\"", commands);
        }
        Assert.DoesNotContain("push", commands);
        Assert.DoesNotContain("postPush", commands);
        Assert.DoesNotContain("ssh", commands);
        Assert.DoesNotContain(password, commands);
        if (scenario == "cancel")
        {
            var workspace = Assert.Single(registry.Active).ComponentBuild!.WorkspaceDirectory;
            registry.Dispose();
            await BuildContext.ClearPreparedAsync(workspace, new HashSet<string>(), default);
        }
    }
    public void Dispose() => Directory.Delete(root, true);
}
