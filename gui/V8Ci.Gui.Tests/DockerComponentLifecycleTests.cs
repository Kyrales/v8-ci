using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class DockerComponentLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetTagRemainsReservedThroughBuildAndFinalVerification(bool verificationFails)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-reserved-build-").FullName;
        try
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var workspace = ComponentImageRecipe.CreateWorkspace(root);
            var context = Path.Combine(workspace, "context"); Directory.CreateDirectory(context);
            await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"), "FROM fixture");
            var state = Path.Combine(root, "docker.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "fixture-context", endpoint = Endpoint, imageId = Id('b'),
                images = new[] { new { reference = "fixture-ci:candidate", id = Id('b'), size = 123L } } }));
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerBuild, Fixture, [], root, new Dictionary<string, string>(), [], [],
                dockerImageReference: "fixture-ci:candidate", resourceKeys: [Key("fixture-ci:target"), Key("fixture-ci:candidate")], dockerEndpoint: Endpoint, dockerContext: "fixture-context");
            registry.Reserve(owner);
            var checkpoint = new ComponentBuildCheckpoint(workspace, "fixture-ci:candidate", "fixture-ci:target", Id('a'), null, ComponentBuildPhase.Building, []);
            registry.RecordComponentCheckpoint(owner.Id, checkpoint);
            using var operation = new DockerOperation(Fixture, registry, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            var finalized = false;
            var result = await operation.BuildReservedAsync(owner, "fixture-context", new("fixture-ci:candidate", context, Path.Combine(context, "Dockerfile")), (image, _) =>
            {
                finalized = true;
                Assert.Single(registry.Active);
                Assert.Throws<IOException>(() => File.WriteAllText(Path.Combine(context, "Dockerfile"), "changed"));
                Assert.Throws<ResourceBusyException>(() => registry.Reserve(owner.WithOperation(Guid.NewGuid())));
                registry.RecordComponentCheckpoint(owner.Id, checkpoint with { CandidateId = image.Id, Phase = ComponentBuildPhase.Promoting });
                if (verificationFails) throw new IOException("fixture final verification failed");
                registry.RecordComponentCheckpoint(owner.Id, checkpoint with { CandidateId = image.Id, Phase = ComponentBuildPhase.Promoted });
                return Task.FromResult(image with { Reference = "fixture-ci:target" });
            }, CancellationToken.None);
            Assert.True(finalized);
            Assert.Equal(!verificationFails, result.Succeeded);
            Assert.Single(registry.Active); // The caller still owns cleanup, rollback and final release.
            registry.FinishComponentOperation(owner.Id, result.Succeeded ? 0 : 1, result.Uncertain);
            if (verificationFails)
            {
                Assert.Equal(OperationState.Unknown, Assert.Single(registry.Active).State);
                Assert.True(Directory.Exists(context)); registry.Detach(owner.Id);
            }
            else { Assert.Empty(registry.Active); Assert.Equal("fixture-ci:target", result.Image!.Reference); }
            await BuildContext.ClearPreparedAsync(workspace, registry.GetLockedPaths(), CancellationToken.None);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task CrashAfterPromotionKeepsTargetCandidateAndContextReservation()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-lifecycle-").FullName;
        try
        {
            var project = ProjectCatalog.Resolve(root); var executable = Fixture;
            var workspace = ComponentImageRecipe.CreateWorkspace(root);
            var keys = new[] { Key("fixture-ci:target"), Key("fixture-ci:candidate") };
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.DockerBuild, executable, [], root, new Dictionary<string, string>(), [], [],
                dockerImageReference: "fixture-ci:candidate", resourceKeys: keys, dockerEndpoint: Endpoint, dockerContext: "fixture-context");
            using (var registry = new OperationRegistry(Path.Combine(root, "operations")))
            {
                registry.Reserve(snapshot);
                registry.RecordComponentCheckpoint(snapshot.Id, new(workspace, "fixture-ci:candidate", "fixture-ci:target", Id('a'), Id('b'), ComponentBuildPhase.Promoted, []));
                var config = Path.Combine(workspace, "Dockerfile"); await File.WriteAllTextAsync(config, "FROM fixture");
                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(config)));
                await registry.AddComponentInputLeasesAsync(snapshot.Id, new Dictionary<string, string?> { [config] = hash }, CancellationToken.None);
                Assert.Throws<IOException>(() => File.WriteAllText(config, "changed"));
                Assert.Throws<ResourceBusyException>(() => registry.Reserve(snapshot.WithOperation(Guid.NewGuid())));
            }
            using var reopened = new OperationRegistry(Path.Combine(root, "operations"));
            var record = Assert.Single(await new OperationRecovery(reopened, _ => Task.FromResult(ProcessObservation.Exited)).ReconcileAsync(CancellationToken.None));
            Assert.Equal(OperationState.Unknown, record.State);
            Assert.Equal(Id('a'), record.ComponentBuild!.OldTargetId); Assert.Equal(Id('b'), record.ComponentBuild.CandidateId);
            Assert.Equal(ComponentBuildPhase.Promoted, record.ComponentBuild.Phase);
            Assert.Equal(keys, record.ResourceKeys);
            Assert.False(reopened.CanUseProject(project));
            await Assert.ThrowsAsync<IOException>(() => BuildContext.ClearPreparedAsync(workspace, reopened.GetLockedPaths(), CancellationToken.None));
            reopened.Detach(record.Id);
            await BuildContext.ClearPreparedAsync(workspace, reopened.GetLockedPaths(), CancellationToken.None);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ComponentSeedAndDockerStagesShareOneReservationAndKnownFailureReleasesIt()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-stages-").FullName;
        try
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var workspace = ComponentImageRecipe.CreateWorkspace(root); Directory.CreateDirectory(Path.Combine(workspace, "source"));
            await File.WriteAllTextAsync(Path.Combine(workspace, "source", "1Cv8.1CD"), "success");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerBuild, Fixture, [], root, new Dictionary<string, string>(), [], [],
                resourceKeys: [Key("fixture-ci:target"), Key("fixture-ci:candidate")], dockerEndpoint: Endpoint, dockerContext: "fixture-context");
            registry.Reserve(owner);
            registry.RecordComponentCheckpoint(owner.Id, new(workspace, "fixture-ci:candidate", "fixture-ci:target", null, null, ComponentBuildPhase.Preparing, []));
            Assert.Throws<IOException>(() => registry.FinishComponentOperation(owner.Id, 0, false));
            var stage = new OperationSnapshot(owner.Id, owner.Project, OperationKind.SeedPreparation, Fixture,
                ["DESIGNER", "/F", Path.Combine(workspace, "source"), "/DumpIB", Path.Combine(workspace, "base.dt"), "/Out", Path.Combine(workspace, "designer.log")], root, owner.Environment, [], []);
            var child = await new CliClient().StartAsync(stage, CancellationToken.None);
            registry.AttachComponentProcess(owner.Id, stage, child.Identity);
            await foreach (var _ in child.Output.ReadAllAsync()) { }
            Assert.Equal(0, await child.Completion);
            var active = Assert.Single(registry.Active); Assert.Equal(OperationKind.DockerBuild, active.Kind); Assert.Equal(child.Identity.ProcessId, active.ProcessId);
            Assert.Throws<IOException>(() => registry.AttachComponentProcess(owner.Id, stage.WithOperation(Guid.NewGuid()), child.Identity));
            registry.FinishComponentOperation(owner.Id, 1, false);
            Assert.Empty(registry.Active); Assert.Equal(OperationState.Failed, Assert.Single(registry.Records).State);
            await BuildContext.ClearPreparedAsync(workspace, registry.GetLockedPaths(), CancellationToken.None);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ObservedStageExitClearsPidWithoutReleasingReservationAndRejectsLiveOrPreviousChild()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-observed-exit-").FullName;
        var children = new List<CliInvocation>();
        try
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var workspace = ComponentImageRecipe.CreateWorkspace(root);
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerBuild, Fixture, [], root, new Dictionary<string, string>(), [], [],
                resourceKeys: [Key("fixture-ci:target"), Key("fixture-ci:candidate")], dockerEndpoint: Endpoint, dockerContext: "fixture-context");
            registry.Reserve(owner);
            registry.RecordComponentCheckpoint(owner.Id, new(workspace, "fixture-ci:candidate", "fixture-ci:target", null, null, ComponentBuildPhase.Preparing, []));
            var stage = new OperationSnapshot(owner.Id, owner.Project, OperationKind.SeedPreparation, Fixture, ["plan"], root,
                new Dictionary<string, string> { ["V8CI_TEST_PLAN_WAIT"] = Path.Combine(root, "started") }, [], []);
            for (var index = 0; index < 2; index++)
            {
                var child = await new CliClient().StartAsync(stage, CancellationToken.None); children.Add(child);
                registry.AttachComponentProcess(owner.Id, stage, child.Identity);
                Assert.Throws<IOException>(() => registry.ObserveComponentProcessExit(owner.Id, child));
                if (index == 1) Assert.Throws<IOException>(() => registry.ObserveComponentProcessExit(owner.Id, children[0]));
                await child.SendCancelAsync(); await child.Completion.WaitAsync(TimeSpan.FromSeconds(10));
                registry.ObserveComponentProcessExit(owner.Id, child);
                Assert.Null(Assert.Single(registry.Active).ProcessId);
                Assert.False(registry.CanUseProject(owner.Project));
            }
            registry.FinishComponentOperation(owner.Id, 1, false); Assert.Empty(registry.Active);
            await BuildContext.ClearPreparedAsync(workspace, registry.GetLockedPaths(), CancellationToken.None);
        }
        finally
        {
            foreach (var child in children.Where(child => !child.Completion.IsCompleted))
            { await child.SendCancelAsync(); await child.Completion.WaitAsync(TimeSpan.FromSeconds(10)); }
            Directory.Delete(root, true);
        }
    }

    private const string Endpoint = "npipe:////./pipe/fixture";
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
    private static string Id(char value) => "sha256:" + new string(value, 64);
    private static string Key(string reference) => "docker-tag|" + Endpoint + "|docker.io/library/" + reference;
}
