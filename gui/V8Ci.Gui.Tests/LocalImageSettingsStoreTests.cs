using System.IO;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageSettingsStoreTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-image-settings-").FullName;
    private string Settings => Path.Combine(root, ".v8-ci");
    private LocalProjectKey Key(string project = "one", string config = "v8ci.yaml") => new(project, Path.Combine(root, project, config));
    private static LocalImagePreferences Preferences(string seed = "base.dt") => new(new()
    { Base = new(seed), PlatformVersion = "8.5.4.2072", EdtVersion = "" }, []);
    private static DockerImage Image(string reference = "local/project:8.5.4.2072_no-edt_dt") =>
        new(reference, "sha256:" + new string('a', 64), 10, "desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", "desktop-fingerprint");

    [Fact]
    public async Task PendingApplySurvivesRestartAndBlocksRunIdentityUntilReconciled()
    {
        var store = new LocalImageSettingsStore(Settings);
        var image = Image();
        var binding = new LocalImageBinding("server", image, "engine-one");
        var pending = new LocalApplyCheckpoint(Guid.NewGuid(), Key(), "server", new(new(image.Context, image.Endpoint, image.ContextFingerprint), "engine-one", "29.1"),
            image.Reference, LocalApplyPhase.Prepared, image with { Reference = "v8-ci-current-pc:candidate" }, "sha256:" + new string('b', 64),
            null, binding, new Dictionary<string, string?> { [Key().ConfigurationPath] = "file-hash" }, ["resource"], "encrypted-recovery.bin");
        await store.SaveAsync(Key(), Preferences() with { Bindings = [binding], PendingApply = pending }, default);
        var reopened = new LocalImageSettingsStore(Settings);
        Assert.Equal(pending.OperationId, reopened.Read(Key())!.PendingApply!.OperationId);
        Assert.Throws<IOException>(() => reopened.FindBinding(Key(), "server", image.Reference));
        Assert.Throws<IOException>(() => reopened.FindBinding(Key(), "server", "local/other:tag"));
        Assert.Contains(reopened.ProtectedBindings(includeSelections:false,includeRollback:false),item=>item.Image.Id==pending.OldFinalImageId);
        await reopened.SaveAsync(Key(), reopened.Read(Key())! with { PendingApply = null }, default);
        Assert.Equal(image.Id, reopened.FindBinding(Key(), "server", image.Reference)!.Image.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdPinnedSelectionsFollowActualImageRemoval(bool imageIdRemoved)
    {
        var image=Image();var desktop=new LocalDesktopInfo(new(image.Context,image.Endpoint,image.ContextFingerprint),"engine-one","29.1");
        var pinned=new LocalImageBinding(null,image with{Reference=image.Id},desktop.EngineId);
        var store=new LocalImageSettingsStore(Settings);
        await store.SaveAsync(Key(),Preferences() with{WorkingImage=pinned,PreviousImage=pinned},default);
        await store.ClearDeletedImageAsync(desktop,image,default,imageIdRemoved);
        Assert.Equal(!imageIdRemoved,store.Read(Key())!.WorkingImage is not null);
        Assert.Equal(!imageIdRemoved,store.Read(Key())!.PreviousImage is not null);
    }

    [Fact]
    public async Task PersistsPerProjectConfigurationAndProfile()
    {
        Directory.CreateDirectory(Settings);
        var serverFile = Path.Combine(Settings, "servers.json");
        await File.WriteAllTextAsync(serverFile, "unrelated SSH preferences");
        var store = new LocalImageSettingsStore(Settings);
        var image = Image();
        await store.SaveAsync(Key(), Preferences() with { Bindings = [new("server", image, "engine-one"), new("file", image with { Id = "sha256:" + new string('b', 64) }, "engine-one")] }, default);
        await store.SaveAsync(Key(config: "other.yaml"), Preferences("other.dt"), default);
        await store.SaveAsync(Key("two"), Preferences("two.dt"), default);
        var reopened = new LocalImageSettingsStore(Settings);
        Assert.Equal(image.Id, reopened.FindBinding(Key(), "server", image.Reference)!.Image.Id);
        Assert.Equal("sha256:" + new string('b', 64), reopened.FindBinding(Key(), "file", image.Reference)!.Image.Id);
        Assert.Null(reopened.FindBinding(Key(), "server", "local/project:other"));
        Assert.Equal("other.dt", reopened.Read(Key(config: "other.yaml"))!.Composition.Base.LocalPath);
        Assert.Equal("two.dt", reopened.Read(Key("two"))!.Composition.Base.LocalPath);
        Assert.Equal("unrelated SSH preferences", await File.ReadAllTextAsync(serverFile));
        Assert.True(File.Exists(Path.Combine(Settings, "local-images.json")));
    }

    [Fact]
    public async Task AtomicFailureKeepsPreviousFile()
    {
        var store = new LocalImageSettingsStore(Settings);
        await store.SaveAsync(Key(), Preferences(), default);
        var path = Path.Combine(Settings, "local-images.json");
        var before = await File.ReadAllBytesAsync(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync(Key(), Preferences("replacement.dt"), default));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.EnumerateFiles(Settings, "*.tmp"));
    }

    [Fact]
    public async Task ConcurrentStoresPreserveOtherProjectsAndRejectStaleSameProject()
    {
        var first = new LocalImageSettingsStore(Settings);
        await first.SaveAsync(Key(), Preferences(), default);
        var second = new LocalImageSettingsStore(Settings);
        second.Read(Key());
        await first.SaveAsync(Key(), Preferences("new.dt"), default);
        await second.SaveAsync(Key("two"), Preferences("two.dt"), default);
        await Assert.ThrowsAsync<IOException>(() => second.SaveAsync(Key(), Preferences("stale.dt"), default));
        Assert.Equal("new.dt", new LocalImageSettingsStore(Settings).Read(Key())!.Composition.Base.LocalPath);
        Assert.Equal("two.dt", new LocalImageSettingsStore(Settings).Read(Key("two"))!.Composition.Base.LocalPath);
    }

    [Fact]
    public async Task InitialImportCopiesOnlyWhitelistedFields()
    {
        var docs = await Documents();
        var legacy = Path.Combine(docs.Project.RepositoryPath, ".v8-ci", "gui", "docker.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await File.WriteAllTextAsync(legacy, """
        {"version":1,"onecVersion":"8.5.4.2072","edtVersion":"2026.2.2","seed":"server",
         "distributions":{"seed":"build/seed/base.dt","platform":"distr/platform.zip","edt":"distr/edt.tar.gz"},
         "script":{"runnerRepository":"https://github.com/example/runner","runnerRevision":"develop","path":"do-not-run.ps1"},
         "dockerContext":"remote-production","postPush":{"path":"do-not-run-either.ps1"},"password":"do-not-import"}
        """);
        var store = new LocalImageSettingsStore(Settings);
        var key = LocalProjectKey.From(docs);
        var imported = await store.InitializeAsync(key, docs, default);
        Assert.Equal(RemoteBaseFormat.Dump, imported.Composition.BaseFormat);
        Assert.Equal(Path.Combine(docs.Project.RepositoryPath, "build", "seed", "base.dt"), imported.Composition.Base.LocalPath);
        Assert.Equal("8.5.4.2072", imported.Composition.PlatformVersion);
        Assert.Equal("2026.2.2", imported.Composition.EdtVersion);
        Assert.Equal("https://github.com/example/runner", imported.Composition.RunnerRepository);
        Assert.Null(imported.Composition.Base.ExistingServerPath);
        Assert.DoesNotContain(docs.Documents, document => document.Role == DocumentRole.DockerPreferences);
        var json = await File.ReadAllTextAsync(Path.Combine(Settings, "local-images.json"));
        foreach (var forbidden in new[] { "remote-production", "do-not-run", "do-not-import", "postPush" }) Assert.DoesNotContain(forbidden, json);
        Assert.Contains("do-not-run.ps1", await File.ReadAllTextAsync(legacy));
    }

    [Fact]
    public async Task ExistingLocalPreferencesWinOverChangedLegacy()
    {
        var docs = await Documents();
        var key = LocalProjectKey.From(docs);
        var store = new LocalImageSettingsStore(Settings);
        await store.InitializeAsync(key, docs, default);
        await store.SaveAsync(key, Preferences("chosen.dt"), default);
        var legacy = Path.Combine(docs.Project.RepositoryPath, ".v8-ci", "gui", "docker.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await File.WriteAllTextAsync(legacy, "{malformed and changed after initialization");
        Assert.Equal("chosen.dt", (await new LocalImageSettingsStore(Settings).InitializeAsync(key, docs, default)).Composition.Base.LocalPath);
        File.Delete(legacy);
        Assert.Equal("chosen.dt", (await new LocalImageSettingsStore(Settings).InitializeAsync(key, docs, default)).Composition.Base.LocalPath);
    }

    [Fact]
    public async Task MissingLegacyIsValid()
    {
        var docs = await Documents();
        var result = await new LocalImageSettingsStore(Settings).InitializeAsync(LocalProjectKey.From(docs), docs, default);
        Assert.Empty(result.Bindings);
        Assert.Empty(result.Composition.Base.LocalPath);
        Assert.Empty(result.Composition.PlatformVersion);
        Assert.Equal(RemoteImageInputs.DefaultRunnerRepository, result.Composition.RunnerRepository);
        Assert.False(Directory.Exists(Path.Combine(docs.Project.RepositoryPath, ".v8-ci", "gui")));
    }

    [Fact]
    public async Task CorruptStoreIsNotOverwritten()
    {
        Directory.CreateDirectory(Settings);
        var file = Path.Combine(Settings, "local-images.json");
        await File.WriteAllTextAsync(file, "{broken");
        await Assert.ThrowsAsync<IOException>(() => new LocalImageSettingsStore(Settings).SaveAsync(Key(), Preferences(), default));
        Assert.Equal("{broken", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task SecretsAreNotSerialized()
    {
        var store = new LocalImageSettingsStore(Settings, new SecretStore(Path.Combine(root, "secrets")));
        await store.SaveAsync(Key(), Preferences() with { Composition = Preferences().Composition with
        { Base = new("base.dt", "/srv/stale/base.dt") { StorageScope = "ssh-scope" }, RunnerServerPath = "/srv/runner", ServerWithoutInternet = true, ImageFilesDirectory = "stale-offline" } }, default);
        await store.SaveBasePasswordAsync(Key(), "synthetic-base-secret-137");
        Assert.Equal("synthetic-base-secret-137", await store.ReadBasePasswordAsync(Key()));
        Assert.Null(await store.ReadBasePasswordAsync(Key("two")));
        var json = await File.ReadAllTextAsync(Path.Combine(Settings, "local-images.json"));
        foreach (var forbidden in new[] { "synthetic-base-secret-137", "/srv/", "ssh-scope", "stale-offline" }) Assert.DoesNotContain(forbidden, json);
        Assert.False(store.Read(Key())!.Composition.ServerWithoutInternet);
    }

    private async Task<DocumentSet> Documents()
    {
        var repository = Path.Combine(root, "project");
        Directory.CreateDirectory(repository);
        await File.WriteAllTextAsync(Path.Combine(repository, "v8ci.yaml"), "version: 2\n");
        return await DocumentSet.LoadAsync(ProjectCatalog.Resolve(repository), default);
    }

    public void Dispose() => Directory.Delete(root, true);
}
