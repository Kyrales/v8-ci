using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class ComponentBuildRecoveryTests
{
    [Fact]
    public async Task LivePrePromotionProcessCannotReleaseReservation()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-recover-live-").FullName;
        try
        {
            using var process = Process.GetCurrentProcess();
            var executable = process.MainModule!.FileName;
            var project = ProjectCatalog.Resolve(root);
            const string endpoint = "npipe:////./pipe/fixture";
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.DockerBuild, executable, [], root,
                new Dictionary<string, string>(), [], [], dockerContext: "fixture-context", dockerEndpoint: endpoint,
                resourceKeys: ["docker-tag|" + endpoint + "|fixture-ci:target", "docker-tag|" + endpoint + "|fixture-ci:candidate"]);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            registry.Reserve(owner);
            var workspace = ComponentImageRecipe.CreateWorkspace(root);
            registry.RecordComponentCheckpoint(owner.Id, new(workspace, "fixture-ci:candidate", "fixture-ci:target", null, null, ComponentBuildPhase.Building, []));
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable)));
            registry.AttachComponentProcess(owner.Id, owner, new(process.Id, new DateTimeOffset(process.StartTime.ToUniversalTime()), executable, hash));
            await new OperationRecovery(registry, _ => Task.FromResult(ProcessObservation.Unknown)).ReconcileAsync(CancellationToken.None);
            var asked = false;
            await Assert.ThrowsAsync<IOException>(() => new ComponentBuildRecovery(registry).RestorePreviousTargetAsync(owner.Id,
                _ => { asked = true; return Task.FromResult(true); }, CancellationToken.None));
            Assert.False(asked); Assert.Equal(OperationState.Unknown, Assert.Single(registry.Active).State);
            Assert.False(registry.CanUseProject(project));
            registry.Detach(owner.Id);
            await BuildContext.ClearPreparedAsync(workspace, registry.GetLockedPaths(), CancellationToken.None);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("candidate", true)]
    [InlineData("candidate", false)]
    [InlineData("old", true)]
    [InlineData("external", true)]
    [InlineData("candidate-absent", true)]
    public async Task RecoveryRestoresOnlyOwnCandidateAndKeepsLeaseUntilExplicitDetach(string targetState, bool approve)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-recover-target-").FullName;
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var state = Path.Combine(root, "docker.json");
            string Id(char value) => "sha256:" + new string(value, 64);
            const string endpoint = "npipe:////./pipe/fixture";
            const string target = "fixture-ci:target";
            var originalId = Id(targetState == "old" ? 'c' : targetState == "external" ? 'e' : 'd');
            JsonObject Image(string reference, string id) => new() { ["reference"] = reference, ["id"] = id, ["size"] = 123L, ["labels"] = new JsonObject() };
            await File.WriteAllTextAsync(state, new JsonObject { ["components"] = true, ["context"] = "fixture-context", ["endpoint"] = endpoint,
                ["targetReference"] = target, ["candidateId"] = Id('d'), ["scenario"] = "success",
                ["images"] = new JsonArray(Image(target, originalId), Image("fixture-ci:old", Id('c')), Image("fixture-ci:candidate", Id('d'))) }.ToJsonString());
            var environment = new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state };
            var project = ProjectCatalog.Resolve(root);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.DockerBuild, fixture, ["context", "show"], root,
                environment, [], [], dockerContext: "fixture-context", dockerEndpoint: endpoint,
                resourceKeys: new[] { target, "fixture-ci:candidate" }.Select(reference => "docker-tag|" + endpoint + "|" + reference).ToArray());
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            registry.Reserve(owner);
            var workspace = ComponentImageRecipe.CreateWorkspace(root);
            var client = new DockerClient(fixture, owner, environment);
            var identity = await client.InspectContextAsync("fixture-context", CancellationToken.None);
            registry.RecordComponentCheckpoint(owner.Id, new(workspace, "fixture-ci:candidate", target, targetState == "candidate-absent" ? null : Id('c'), Id('d'), ComponentBuildPhase.Promoting, [])
                { ContextFingerprint = identity.Fingerprint });
            var child = await new CliClient().StartAsync(owner, CancellationToken.None);
            registry.AttachComponentProcess(owner.Id, owner, child.Identity);
            await foreach (var _ in child.Output.ReadAllAsync()) { }
            Assert.Equal(0, await child.Completion);
            await new OperationRecovery(registry).ReconcileAsync(CancellationToken.None);
            var recovery = new ComponentBuildRecovery(registry, environment);
            var asked = false;
            Task<bool> Confirm(ComponentBuildCheckpoint _) { asked = true; return Task.FromResult(approve); }
            if (targetState == "external")
                await Assert.ThrowsAsync<IOException>(() => recovery.RestorePreviousTargetAsync(owner.Id, Confirm, CancellationToken.None));
            else
                Assert.Equal(targetState == "old" || approve, await recovery.RestorePreviousTargetAsync(owner.Id, Confirm, CancellationToken.None));
            Assert.Equal(targetState.StartsWith("candidate", StringComparison.Ordinal), asked);
            var expected = targetState == "candidate-absent" ? null : targetState == "candidate" && approve ? Id('c') : originalId;
            Assert.Equal(expected, (await client.FindTagAsync("fixture-context", target, CancellationToken.None))?.Id);
            Assert.Equal(OperationState.Unknown, Assert.Single(registry.Active).State);
            Assert.False(registry.CanUseProject(project));
            registry.Detach(owner.Id);
            await BuildContext.ClearPreparedAsync(workspace, registry.GetLockedPaths(), CancellationToken.None);
        }
        finally { Directory.Delete(root, true); }
    }
}
