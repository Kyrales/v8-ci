using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageLifecycleTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-image-lifecycle-").FullName;
    private OperationRegistry? registry;
    private static string Id(char c) => "sha256:" + new string(c, 64);
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");

    [Fact]
    public async Task MissingRollbackJournalNeverRestoresAnotherRecoveryPacket()
    {
        var (target, built, docs, store, environment, probe) = await Setup();
        registry!.ReleaseTemporaryInputLeases(target.Owner.Id, [docs.ConfigurationPath]);
        var saver = new SaveCoordinator(Path.Combine(root, "recovery"));
        docs.SetYamlValue(docs.ConfigurationPath, ["executor", "image"], "local/user:edit");
        var foreign = await saver.PrepareOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default);
        var previous = store.Read(target.Project)!.Bindings.Single();
        var checkpoint = new LocalApplyCheckpoint(target.Owner.Id, target.Project, target.Profile, target.Desktop,
            target.FinalReference, LocalApplyPhase.RollingBack, built.Candidate!, target.OldFinalImageId, previous,
            previous with { Image = built.Candidate! }, target.Owner.FileHashes, target.Owner.ResourceKeys, Path.Combine(root, "missing-journal"));
        await store.SaveAsync(target.Project, store.Read(target.Project)! with { PendingApply = checkpoint }, default);
        var result = await new LocalImageApplication(store, registry, Fixture, saver, probe).ReconcileAsync(target.Project, docs, default);
        Assert.True(result.Uncertain);
        Assert.True(File.Exists(foreign));
        Assert.Equal(foreign, docs.RecoveryPath);
        Assert.Contains("local/user:edit", docs.Get(docs.ConfigurationPath).Draft);
        Assert.NotNull(store.Read(target.Project)!.PendingApply);
    }

    [Theory]
    [InlineData(LocalApplyPhase.Prepared, false)]
    [InlineData(LocalApplyPhase.Promoted, false)]
    [InlineData(LocalApplyPhase.ProfileWritten, false)]
    [InlineData(LocalApplyPhase.Committed, false)]
    [InlineData(LocalApplyPhase.RollingBack, false)]
    [InlineData(LocalApplyPhase.Promoted, true)]
    public async Task RestartReconcilesEachPhaseWithoutOverwritingExternalChanges(LocalApplyPhase phase, bool external)
    {
        var (target, built, docs, store, environment, probe) = await Setup();
        var saver = new SaveCoordinator(Path.Combine(root, "recovery"));
        var previous = store.Read(target.Project)!.Bindings.Single();
        registry!.ReleaseTemporaryInputLeases(target.Owner.Id, [docs.ConfigurationPath]);
        LocalImageApplication.PrepareProfile(docs, target.Profile, built.Candidate! with { Reference = target.FinalReference });
        var journal = await saver.PrepareOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default);
        var desired = previous with { Image = built.Candidate! with { Reference = target.FinalReference } };
        if (phase >= LocalApplyPhase.Promoted)
            await LocalDockerCommand.RunAsync(Fixture, registry, target.Owner, target.Desktop, ["image", "tag", Id('d'), target.FinalReference], default, probe);
        if (phase >= LocalApplyPhase.ProfileWritten) Assert.True((await saver.WritePreparedAsync(docs, default)).Success);
        var checkpoint = new LocalApplyCheckpoint(target.Owner.Id, target.Project, target.Profile, target.Desktop, target.FinalReference, phase,
            built.Candidate!, target.OldFinalImageId, previous, desired, target.Owner.FileHashes, target.Owner.ResourceKeys, journal)
            { DesiredConfigurationHash = ConfigurationDocument.Hash(docs.Get(docs.ConfigurationPath).EncodeDraft()) };
        var preferences = store.Read(target.Project)!;
        await store.SaveAsync(target.Project, preferences with { PendingApply = checkpoint, Bindings = [phase == LocalApplyPhase.Committed ? desired : previous] }, default);
        if (phase == LocalApplyPhase.RollingBack)
        {
            // Simulate an older interrupted rollback: disk restored, journal archived, preferences not yet saved.
            Assert.True((await saver.RestoreAsync(docs, new HashSet<string>(), default)).Success);
        }
        registry.Dispose();
        if (external) await File.AppendAllTextAsync(docs.ConfigurationPath, "# external during restart\n");
        registry = new OperationRegistry(Path.Combine(root, "operations"));
        var reopened = await DocumentSet.LoadAsync(docs.Project, docs.ConfigurationPath, default, recoveryRoot: Path.Combine(root, "recovery"));
        var result = await new LocalImageApplication(new LocalImageSettingsStore(Path.Combine(root, "user-settings")), registry, Fixture, saver, probe)
            .ReconcileAsync(target.Project, reopened, default);
        Assert.True(external == result.Uncertain, result.Message);
        if (external)
        {
            Assert.NotNull(store.Read(target.Project)!.PendingApply);
            Assert.Contains("external during restart", await File.ReadAllTextAsync(docs.ConfigurationPath));
            Assert.NotEmpty(registry.Active);
        }
        else
        {
            Assert.Equal(phase == LocalApplyPhase.Committed, result.Applied);
            Assert.Null(store.Read(target.Project)!.PendingApply);
            Assert.Equal(phase == LocalApplyPhase.Committed ? Id('d') : Id('a'), store.Read(target.Project)!.Bindings.Single().Image.Id);
            Assert.Empty(registry.Active);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameTagApplicationCoordinatesProfileAndExpectedIdOrRestoresOldImage(bool failSave)
    {
        var (target, built, docs, store, environment, probe) = await Setup();
        var saver = new SaveCoordinator(Path.Combine(root, "recovery"), failSave ? (_, _, _) => throw new IOException("injected save failure") : null);
        var original = await File.ReadAllTextAsync(docs.ConfigurationPath);
        var application = new LocalImageApplication(store, registry!, Fixture, saver, probe);
        var result = await application.ApplyAsync(target, built, docs, environment, default);
        Assert.False(result.Uncertain, result.Message);
        Assert.Equal(!failSave, result.Applied);
        var state = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "docker-state.json")))!;
        var final = state["images"]!.AsArray().Single(row => row!["reference"]!.GetValue<string>() == target.FinalReference)!;
        Assert.Equal(failSave ? Id('a') : Id('d'), final["id"]!.GetValue<string>());
        Assert.Null(store.Read(target.Project)!.PendingApply);
        Assert.Equal(failSave ? Id('a') : Id('d'), store.Read(target.Project)!.Bindings.Single().Image.Id);
        if (failSave)
        {
            Assert.Equal(original, await File.ReadAllTextAsync(docs.ConfigurationPath));
            Assert.False(docs.Get(docs.ConfigurationPath).IsDirty);
        }
        else Assert.Equal(target.FinalReference, docs.ReadYamlScalar(docs.ConfigurationPath, ["profiles", "server", "executor", "image"]));
        Assert.NotEmpty(registry!.Active); // The build owner still holds the reservation after the apply callback.
    }

    [Fact]
    public async Task ChangingBindingDuringBuildKeepsExternalBinding()
    {
        var (target, built, docs, store, environment, probe) = await Setup();
        var preferences = store.Read(target.Project)!;
        var external = preferences.Bindings.Single() with { Image = preferences.Bindings.Single().Image with { Id = Id('e') } };
        await store.SaveAsync(target.Project, preferences with { Bindings = [external] }, default);
        var result = await new LocalImageApplication(store, registry!, Fixture, new SaveCoordinator(Path.Combine(root, "recovery")), probe)
            .ApplyAsync(target, built, docs, environment, default);
        Assert.False(result.Applied);
        Assert.Equal(Id('e'), store.Read(target.Project)!.Bindings.Single().Image.Id);
    }

    [Fact]
    public async Task ExistingRecoveryPackageIsNotRestoredByFailedImageApplication()
    {
        var (target, built, docs, store, environment, probe) = await Setup();
        registry!.ReleaseTemporaryInputLeases(target.Owner.Id, [docs.ConfigurationPath]);
        docs.SetYamlValue(docs.ConfigurationPath, ["executor", "image"], "local/user:edit");
        var saver = new SaveCoordinator(Path.Combine(root, "recovery"));
        var journal = await saver.PrepareOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default);
        var result = await new LocalImageApplication(store, registry, Fixture, saver, probe).ApplyAsync(target, built, docs, environment, default);
        Assert.False(result.Applied);
        Assert.True(File.Exists(journal));
        Assert.True(docs.HasUnresolvedWrites);
    }

    [Fact]
    public async Task ApplyingWithUserDraftDoesNotDiscardIt()
    {
        var (target, built, docs, store, environment, probe) = await Setup();
        var draft = docs.Get(docs.ConfigurationPath).Draft + "# user unsaved draft\n";
        docs.SetDraft(docs.ConfigurationPath, draft);
        var result = await new LocalImageApplication(store, registry!, Fixture, new SaveCoordinator(Path.Combine(root, "recovery")), probe)
            .ApplyAsync(target, built, docs, environment, default);
        Assert.False(result.Applied);
        Assert.Equal(draft, docs.Get(docs.ConfigurationPath).Draft);
        Assert.True(docs.Get(docs.ConfigurationPath).IsDirty);
    }

    [Fact]
    public async Task ExternalConfigChangeKeepsCandidateUnappliedAndOldTagIntact()
    {
        var (target, built, docs, store, environment, probe) = await Setup();
        registry!.ReleaseTemporaryInputLeases(target.Owner.Id, [docs.ConfigurationPath]);
        await File.AppendAllTextAsync(docs.ConfigurationPath, "# external edit\n");
        var result = await new LocalImageApplication(store, registry!, Fixture, new SaveCoordinator(Path.Combine(root, "recovery")), probe)
            .ApplyAsync(target, built, docs, environment, default);
        Assert.False(result.Applied);
        Assert.False(result.Uncertain, result.Message);
        Assert.Null(store.Read(target.Project)!.PendingApply);
        Assert.Equal(Id('a'), (await new DockerClient(Fixture, target.Owner, probe).FindTagAsync("desktop-linux", target.FinalReference, default))!.Id);
        Assert.Contains("external edit", await File.ReadAllTextAsync(docs.ConfigurationPath));
    }

    private async Task<(LocalBuildTarget, LocalImageBuildResult, DocumentSet, LocalImageSettingsStore, EnvironmentWorkspace, Dictionary<string,string>)> Setup()
    {
        var config = Path.Combine(root, "v8ci.yaml");
        await File.WriteAllTextAsync(config, "version: 2\ndefault_profile: server\nexecutor: {type: docker, image: 'local/old:tag'}\nprofiles: {server: {}}\n");
        var project = ProjectCatalog.Resolve(root);
        var docs = await DocumentSet.LoadAsync(project, config, default, recoveryRoot: Path.Combine(root, "recovery"));
        var environment = await EnvironmentWorkspace.LoadAsync(docs, Path.Combine(root, "env"), default);
        const string final = "local/project:8.5.4.2072_no-edt_dt";
        const string candidate = "v8-ci-current-pc:candidate";
        var state = new JsonObject { ["components"] = true, ["context"] = "desktop-linux", ["endpoint"] = "npipe:////./pipe/dockerDesktopLinuxEngine",
            ["engineOs"] = "linux", ["engineArch"] = "amd64", ["engineId"] = "fixture-engine", ["serverVersion"] = "29.1.1",
            ["targetReference"] = final, ["candidateId"] = Id('d'), ["scenario"] = "success", ["images"] = new JsonArray(
                new JsonObject { ["reference"] = final, ["id"] = Id('a'), ["size"] = 1L, ["labels"] = new JsonObject() },
                new JsonObject { ["reference"] = candidate, ["id"] = Id('d'), ["size"] = 2L, ["labels"] = new JsonObject() }) };
        var statePath = Path.Combine(root, "docker-state.json"); await File.WriteAllTextAsync(statePath, state.ToJsonString());
        var probe = new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"] = statePath };
        registry = new OperationRegistry(Path.Combine(root, "operations"));
        var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.DockerBuild, Fixture, [], root, probe, [config], [],
            new Dictionary<string,string?> { [config] = await ReadinessService.HashAsync(config, default) }, dockerImageReference: candidate,
            resourceKeys: new[] { final, candidate }.Select(reference => DockerResourceIdentity.Key("npipe:////./pipe/dockerDesktopLinuxEngine", reference)).ToArray(),
            dockerEndpoint: "npipe:////./pipe/dockerDesktopLinuxEngine", dockerContext: "desktop-linux");
        var identity = await new DockerClient(Fixture, owner, probe).InspectContextAsync("desktop-linux", default);
        var desktop = new LocalDesktopInfo(identity, "fixture-engine", "29.1.1");
        await registry.ReserveAsync(owner, default);
        var workspace = ComponentImageRecipe.CreateWorkspace(Path.Combine(root, "workspaces"));
        registry.RecordComponentCheckpoint(owner.Id, new(workspace, candidate, final, Id('a'), Id('d'), ComponentBuildPhase.Checking, []) { ContextFingerprint = identity.Fingerprint });
        var key = LocalProjectKey.From(docs);
        var previous = new DockerImage(final, Id('a'), 1L, identity.Context, identity.Endpoint, identity.Fingerprint);
        var store = new LocalImageSettingsStore(Path.Combine(root, "user-settings"));
        await store.SaveAsync(key, new(new() { PlatformVersion = "8.5.4.2072", EdtVersion = "" }, [new("server", previous, desktop.EngineId)]), default);
        return (new LocalBuildTarget(key, "server", desktop, owner, final, Id('a')) { OriginalBinding = new("server", previous, desktop.EngineId) },
            new(new(candidate, Id('d'), 2L, identity.Context, identity.Endpoint, identity.Fingerprint), final, true, false, null, TimeSpan.Zero), docs, store, environment, probe);
    }
    public void Dispose() { registry?.Dispose(); Directory.Delete(root, true); }
}
