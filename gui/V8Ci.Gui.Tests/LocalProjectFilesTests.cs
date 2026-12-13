using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;
using V8Ci.Gui.ProjectFiles;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class LocalProjectFilesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "v8-ci-file-manager-" + Guid.NewGuid().ToString("N"));
    public LocalProjectFilesTests() => Directory.CreateDirectory(root);
    private string Write(string relative, string text = "")
    {
        var path = Path.GetFullPath(Path.Combine(root, relative)); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); return path;
    }
    private LocalProjectFiles Source(Func<CancellationToken,Task<IReadOnlyList<ProjectFileNode>>>? docker = null, TimeSpan? timeout = null)
        => new(new LocalProjectFilesProject(new ProjectIdentity("current", Path.GetFullPath(Path.Combine(root, "repo"))), Path.GetFullPath(Path.Combine(root, "repo/v8ci.yaml"))), [],
            Path.GetFullPath(Path.Combine(root, "user/.v8-ci")), [], docker, timeout);
    private static IEnumerable<ProjectFileNode> All(IEnumerable<ProjectFileNode> nodes) => nodes.SelectMany(node => new[] { node }.Concat(All(node.Children)));
    private static async Task<ProjectFilesSnapshot> Read(LocalProjectFiles source)
    { var last = source.KnownPaths(); await foreach (var snapshot in source.ReadAsync(default)) last = snapshot; return last; }

    [Theory]
    [InlineData("11.8GB",11800000000L)]
    [InlineData("unknown",null)]
    public async Task ImageManagerAndImagePageUseListedSizeInsteadOfInspectSize(string listedSize,long? expected)
    {
        Write("repo/v8ci.yaml");
        var id="sha256:"+new string('a',64);
        var state=Write("docker-state.json",new JsonObject{["components"]=true,["context"]="desktop-linux",["endpoint"]="npipe:////./pipe/dockerDesktopLinuxEngine",
            ["targetReference"]="repo:tag",["candidateId"]=id,["scenario"]="success",["images"]=new JsonArray(
                new JsonObject{["reference"]="repo:tag",["id"]=id,["size"]=4052066939L,["listedSize"]=listedSize,["labels"]=new JsonObject()})}.ToJsonString());
        var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
        var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var project=ProjectCatalog.Resolve(Path.Combine(root,"repo"));
        var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],project.RepositoryPath,probe,[],[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var desktop=await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var store=new LocalImageSettingsStore(Path.Combine(root,"settings"));
        await store.SaveAsync(new(project.Id,Path.Combine(project.RepositoryPath,"v8ci.yaml")),new(new(),[]),default);
        var rows=await LocalProjectFiles.ReadImagesAsync(executable,owner,desktop,[new(project,Path.Combine(project.RepositoryPath,"v8ci.yaml"))],project.Id,store,
            default,probeEnvironment:probe);
        Assert.Equal(expected,Assert.Single(rows).Bytes);
        var page=await new LocalImageCatalog(executable,registry,store,probe).ListAsync(owner,desktop,default);
        Assert.Equal(expected.HasValue?"10.99 GiB":null,Assert.Single(page).SizeDisplay?.Replace(',', '.'));
    }

    [Fact]
    public async Task ConfiguredImageAndCustomRepositoryAreShownBeforeTheyHaveBindings()
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\n");
        var id="sha256:"+new string('a',64);var configured="sha256:"+new string('b',64);
        var state=Write("docker-state.json",new JsonObject{["components"]=true,["context"]="desktop-linux",["endpoint"]="npipe:////./pipe/dockerDesktopLinuxEngine",
            ["targetReference"]="custom/target:one",["candidateId"]=id,["scenario"]="success",["images"]=new JsonArray(
                new JsonObject{["reference"]="custom/target:one",["id"]=id,["size"]=100,["labels"]=new JsonObject()},
                new JsonObject{["reference"]="other/run:active",["id"]=configured,["size"]=200,["labels"]=new JsonObject()})}.ToJsonString());
        var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
        var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var project=ProjectCatalog.Resolve(Path.Combine(root,"repo"));
        var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],project.RepositoryPath,probe,[],[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var desktop=await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var store=new LocalImageSettingsStore(Path.Combine(root,"settings"));
        await store.SaveAsync(new(project.Id,Path.Combine(project.RepositoryPath,"v8ci.yaml")),new(new(){TargetRepository="custom/target"},[]),default);
        var rows=await LocalProjectFiles.ReadImagesAsync(executable,owner,desktop,[new(project,Path.Combine(project.RepositoryPath,"v8ci.yaml"))],project.Id,store,
            default,probeEnvironment:probe,configuredImage:"other/run:active");
        Assert.Contains(rows,node=>node.Path=="custom/target:one");
        Assert.Contains(rows,node=>node.Path=="other/run:active"&&node.IsWorkingImage);
    }

    [Fact]
    public async Task RefreshFilteredSettingsBranchRetainsOtherConfiguredFiles()
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\nsyntax:\n  exception_file: tools/exceptions.txt\n");
        Write("repo/v8project.yaml","tests:\n  va:\n    params_path: tools/VAParams.json\n");
        Write("repo/tools/VAParams.json","{}");Write("repo/tools/exceptions.txt","known");Write("repo/tools/unrelated.txt","hidden");
        var source=Source();var initial=await Read(source);
        var branch=Assert.Single(All(initial.Roots),node=>node.Name=="tools");
        var updated=await source.RefreshDirectoryAsync(initial,branch with{Children=branch.Children.Take(1).ToArray()},default);
        Assert.Equal(2,Assert.Single(All(updated.Roots),node=>node.Name=="tools").Children.Count);
        Assert.DoesNotContain(All(updated.Roots),node=>node.Name=="unrelated.txt");
    }

    [Fact]
    public async Task RefreshDirectoryOnlyEnumeratesItsBranchAndRecalculatesParents()
    {
        Write("repo/v8ci.yaml");
        var old = Write("repo/build/one/old", "abc");
        Write("repo/build/two/unchanged", "12345");
        var enumerated = new List<string>(); var imageReads = 0;
        IEnumerable<string> Enumerate(string path) { enumerated.Add(path); return Directory.EnumerateFileSystemEntries(path); }
        var source = new LocalProjectFiles(new(new("current",Path.Combine(root,"repo")),Path.Combine(root,"repo/v8ci.yaml")), [],
            Path.Combine(root,"user/.v8-ci"), [], _ => { imageReads++; return Task.FromResult<IReadOnlyList<ProjectFileNode>>([]); }, enumerate: Enumerate);
        var initial = await Read(source);
        enumerated.Clear(); File.Delete(old); Write("repo/build/one/new", "abcdefg");
        var branch = Assert.Single(All(initial.Roots), node => node.Name == "one");
        var updated = await source.RefreshDirectoryAsync(initial, branch, default);
        Assert.All(enumerated, path => Assert.Equal(branch.Path,path));
        Assert.Equal(1,imageReads);
        Assert.DoesNotContain(All(updated.Roots),node=>node.Path==old);
        var view = ProjectFilesTree.Build(updated,false);
        Assert.Equal(12,Assert.Single(All(view.Roots),node=>node.Name=="build").Bytes);
        Assert.Equal(5,Assert.Single(All(view.Roots),node=>node.Name=="two").Bytes);
    }

    [Fact]
    public async Task DirectoryProgressIsCoalescedWithoutLosingFinalFilesOrBytes()
    {
        Write("repo/v8ci.yaml");
        for (var directory = 0; directory < 64; directory++)
            for (var file = 0; file < 32; file++) Write($"repo/build/{directory}/{file}", "ab");
        var updates = 0;
        var final = Source().KnownPaths();
        await foreach (var snapshot in Source().ReadAsync(default)) { updates++; final = snapshot; }
        Assert.True(updates < 64, $"Published {updates} redundant cumulative trees");
        Assert.Equal(4096, ProjectFilesTree.Build(final, false).TotalBytes);
        Assert.Equal(2048, All(final.Roots).Count(node => node.Kind == ProjectFileKind.File && node.Path!.Contains("build")));
    }

    [Fact]
    public async Task ConfigurationsAcrossProfilesExternalFilesAndBuildAreReadWithoutWriting()
    {
        Write("repo/v8ci.yaml", "project: v8project.yaml\nprofiles:\n  alternate:\n    project: configs/alternate.yaml\nsonar:\n  properties_file: sonar-project.properties\n");
        Write("repo/v8project.yaml", "tests:\n  va:\n    params_path: tools/VAParams.json\n");
        Write("repo/configs/alternate.yaml", "tests:\n  va:\n    params_path: ../../outside/params.json\n  yaxunit:\n    timeouts: {}\n");
        Write("repo/configs/v8project.local.yaml", "infobases: {}\n");
        Write("repo/tools/VAParams.json", "{}"); Write("outside/params.json", "{}"); Write("outside/unrelated.json", "private");
        Write("repo/sonar-project.properties"); Write("repo/unused.yaml"); Write("repo/source.bsl"); Write("repo/.env", "SECRET=hidden");
        Write("repo/.v8-ci/gui/docker.json", "{}"); Write("repo/build/hidden.bin", new string('a', 12345));
        var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllText);
        var snapshot = await Read(Source());
        var nodes = All(snapshot.Roots).ToArray();
        Assert.Contains(nodes, node => node.Path == Path.GetFullPath(Path.Combine(root, "repo/configs/alternate.yaml")));
        Assert.Contains(nodes, node => node.Path == Path.GetFullPath(Path.Combine(root, "repo/configs/v8project.local.yaml")));
        Assert.Contains(nodes, node => node.Path == Path.GetFullPath(Path.Combine(root, "repo/tools/VAParams.json")));
        Assert.Contains(nodes, node => node.Path == Path.GetFullPath(Path.Combine(root, "outside/params.json")));
        Assert.DoesNotContain(nodes, node => node.Path?.EndsWith("unused.yaml") == true || node.Path?.EndsWith("source.bsl") == true || node.Path?.EndsWith("unrelated.json") == true);
        var build = Assert.Single(nodes, node => node.Path == Path.GetFullPath(Path.Combine(root, "repo/build")));
        Assert.Equal(12345, ProjectFilesTree.Build(new("current", [build]), false).TotalBytes);
        Assert.DoesNotContain("SECRET=hidden", System.Text.Json.JsonSerializer.Serialize(snapshot));
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order());
        Assert.All(before, pair => Assert.Equal(pair.Value, File.ReadAllText(pair.Key)));
    }

    [Fact]
    public async Task UserStoreKeepsDescriptionsAndHidesSecretEntriesWhileDockerIsUnavailable()
    {
        Write("repo/v8ci.yaml", "project: missing.yaml\n");
        Write("user/.v8-ci/projects.json", "[]"); Write("user/.v8-ci/security/secrets/private-name", "secret");
        Write("user/.v8-ci/cache/temporary/unowned-file", "residue");
        var snapshot = await Read(Source(_ => throw new IOException("Docker offline")));
        var nodes = All(snapshot.Roots).ToArray();
        Assert.Contains(nodes, node => node.Name == "projects.json" && node.Description.Length > 0);
        Assert.Contains(nodes, node => node.Path == Path.GetFullPath(Path.Combine(root, "user/.v8-ci/security/secrets")));
        Assert.DoesNotContain(nodes, node => node.Name == "private-name");
        Assert.Contains(nodes, node => node.Name == "unowned-file" && node.Cleanup == ProjectFileCleanup.None);
        Assert.Contains(nodes, node => node.Name == "build" && node.Measurement == ProjectFileMeasurement.Missing);
        Assert.Contains(snapshot.Roots, node => node.Kind == ProjectFileKind.Images && node.Measurement == ProjectFileMeasurement.Unavailable);
        Assert.False(Directory.Exists(Path.GetFullPath(Path.Combine(root, "repo/build"))));
        Assert.Equal(2, snapshot.CleanupRules.Count);
    }

    [Fact]
    public async Task HiddenSecretStoreContributesExactSizeWithoutExposingEntries()
    {
        Write("repo/v8ci.yaml");
        Write("user/.v8-ci/security/secrets/private-name", "secret");
        var snapshot = await Read(Source());
        var view = ProjectFilesTree.Build(snapshot, false);
        var user = Assert.Single(view.Roots, node => node.Path == Path.GetFullPath(Path.Combine(root, "user/.v8-ci")));
        Assert.Equal(6, user.Bytes);
        Assert.Equal(ProjectFileMeasurement.Complete, user.Measurement);
        Assert.DoesNotContain("private-name", System.Text.Json.JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public async Task WorkspaceDescriptionsAreSpecificAndCleanupMentionsOnlyExistingPaths()
    {
        Write("repo/v8ci.yaml");
        Write("user/.v8-ci/service/workspaces/docker-operations/old/context/Dockerfile");
        var manifest = Write("user/.v8-ci/cache/downloads/05_v8-runner/.v8-ci-manifest.json",
            "{\"Identity\":\"" + new string('a',64) + "\",\"Files\":[{\"RelativePath\":\"runner\"}],\"Derived\":[],\"Retired\":[]}");
        Write("user/.v8-ci/cache/downloads/05_v8-runner/runner", "binary");
        var snapshot = await Read(Source());
        var nodes = All(snapshot.Roots).ToArray();
        Assert.Contains(nodes, node => node.Name == "workspaces" && node.Description.Contains("Рабочие каталоги"));
        Assert.Contains(nodes, node => node.Name == "docker-operations" && node.Description.Contains("Docker"));
        Assert.DoesNotContain(nodes, node => node.Description == "Пользовательские данные v8-ci");
        Assert.DoesNotContain(snapshot.CleanupRules, rule => rule.Contains("01_AstraLinux") || rule.Contains("06_SonarScanner"));
        Assert.Contains(snapshot.CleanupPaths, item => item.Label == ".v8-ci\\cache\\downloads\\05_v8-runner"
            && item.Path == Path.GetDirectoryName(manifest));
        Assert.DoesNotContain(snapshot.CleanupPaths, item => File.Exists(item.Path));
        Assert.All(snapshot.CleanupPaths, item => Assert.Equal("", item.Explanation));
        Assert.DoesNotContain(snapshot.CleanupRules, rule => rule.Contains("Ниже перечислены") || rule.Contains("нажмите путь"));
        Assert.All(snapshot.CleanupPaths, item => Assert.True(File.Exists(item.Path) || Directory.Exists(item.Path)));
        Assert.DoesNotContain(snapshot.CleanupPaths, item => item.Label.Contains("01_AstraLinux") || item.Label.Contains("06_SonarScanner"));
    }

    [Fact]
    public async Task UnresolvedRunnerPathStaysUnknownAndDoesNotEnumerateArbitraryFiles()
    {
        Write("repo/v8ci.yaml", "project: ${RUNNER_CONFIG}\n"); Write("repo/v8project.yaml", "tests: {}\n");
        var nodes = All((await Read(Source())).Roots).ToArray();
        Assert.Contains(nodes, node => node.Measurement == ProjectFileMeasurement.Unknown && node.Description.Contains("runner"));
        Assert.DoesNotContain(nodes, node => node.Name == "v8project.yaml");
    }

    [Fact]
    public async Task DeadlineEndsWaitingForNonCooperativeDocker()
    {
        Write("repo/v8ci.yaml", "project: v8project.yaml\n");
        var blocked = new TaskCompletionSource<IReadOnlyList<ProjectFileNode>>();
        var result = await Read(Source(_ => blocked.Task, TimeSpan.FromMilliseconds(100))).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(result.Roots, node => node.Kind == ProjectFileKind.Images && node.Measurement == ProjectFileMeasurement.Unavailable);
        blocked.SetResult([]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedEnumerationPreservesMeasuredLowerBoundAndEndsAtDeadline(bool nested)
    {
        Write("repo/v8ci.yaml", "project: v8project.yaml\n");
        var first = Write(nested ? "repo/build/group/first.bin" : "repo/build/first.bin", new string('a', 100));
        using var release = new ManualResetEventSlim();
        IEnumerable<string> Enumerate(string path)
        {
            if (path == Path.GetDirectoryName(first))
            {
                yield return first;
                release.Wait();
            }
            else foreach (var item in Directory.EnumerateFileSystemEntries(path)) yield return item;
        }
        var source = new LocalProjectFiles(new(new("current", Path.GetFullPath(Path.Combine(root, "repo"))), Path.GetFullPath(Path.Combine(root, "repo/v8ci.yaml"))),
            [], Path.GetFullPath(Path.Combine(root, "user/.v8-ci")), [], timeout: TimeSpan.FromMilliseconds(300), enumerate: Enumerate);
        try
        {
            var snapshot = await Read(source).WaitAsync(TimeSpan.FromSeconds(3));
            var build = Assert.Single(All(ProjectFilesTree.Build(snapshot, false).Roots), node => node.Path == Path.GetDirectoryName(first));
            Assert.Equal(100, build.Bytes);
            Assert.Equal(ProjectFileMeasurement.Partial, build.Measurement);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ActiveEnumerationCanExceedTheIdleTimeout()
    {
        var config = Write("repo/v8ci.yaml", "project: v8project.yaml\n");
        var entries = Enumerable.Range(0, 7).Select(i => Write($"repo/build/{i}.bin", "x")).ToArray();
        var buildPath = Path.GetDirectoryName(entries[0]);
        IEnumerable<string> Enumerate(string path)
        {
            if (path == buildPath)
            {
                foreach (var entry in entries)
                {
                    Thread.Sleep(250);
                    yield return entry;
                }
            }
            else foreach (var entry in Directory.EnumerateFileSystemEntries(path)) yield return entry;
        }
        var source = new LocalProjectFiles(new(new("current", Path.Combine(root, "repo")), config),
            [], Path.Combine(root, "user/.v8-ci"), [], timeout: TimeSpan.FromSeconds(1), enumerate: Enumerate);
        var snapshot = await Read(source).WaitAsync(TimeSpan.FromSeconds(8));
        var build = Assert.Single(All(ProjectFilesTree.Build(snapshot, false).Roots), node => node.Path == buildPath);
        Assert.Equal(7, build.Bytes);
        Assert.Equal(ProjectFileMeasurement.Complete, build.Measurement);
    }

    [Fact]
    public async Task ServerDistributionsAreExcludedFromLocalBuildAndShowOnlyLatestScannerArchive()
    {
        var config = Write("repo/v8ci.yaml", "project: v8project.yaml\n");
        var project = new LocalProjectFilesProject(new("current", Path.Combine(root, "repo")), config);
        var distribution = Path.Combine(root, "repo", "build", "offline");
        var prefix = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(SonarScannerDownload.Reference)));
        var first = Write($"repo/build/offline/06_SonarScanner/{prefix}-{new string('a', 64)}.tar", "first");
        var latest = Write($"repo/build/offline/06_SonarScanner/{prefix}-{new string('b', 64)}.tar", "latest");
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(first + ".json", "{}");
        File.WriteAllText(latest + ".json", "{}");
        Write("repo/build/offline/06_SonarScanner/blob-data", "temporary");
        var user = Path.Combine(root, "user/.v8-ci");
        var local = new LocalProjectFiles(project, [], user, [], excludedDistributionRoots: [distribution]);
        Assert.DoesNotContain(All((await Read(local)).Roots), node => node.Path == distribution);

        var serverFiles = new LocalProjectFiles(project, [], user, [distribution]);
        var scanner = Assert.Single(serverFiles.ReadDistributionRoot(distribution, default).Children);
        var archive = Assert.Single(scanner.Children);
        Assert.Equal(latest, archive.Path);
        Assert.Equal(ProjectFileCleanup.Contents, scanner.Cleanup);
        Assert.Equal(ProjectFileCleanup.File, archive.Cleanup);
    }

    [Fact]
    public async Task OnlyConfiguredManagedComponentManifestAddsCleanupAnnotation()
    {
        Write("repo/v8ci.yaml", "project: v8project.yaml\n");
        Write("components/01_AstraLinux/.v8-ci-manifest.json", "{\"Identity\":\"" + new string('a',64) + "\",\"Files\":[],\"Derived\":[],\"Retired\":[]}");
        Write("components/05_v8-runner/runner", "binary");
        Write("components/06_SonarScanner/cache", "archive");
        var source = new LocalProjectFiles(new(new("current", Path.GetFullPath(Path.Combine(root,"repo"))),Path.GetFullPath(Path.Combine(root,"repo/v8ci.yaml"))),
            [], Path.GetFullPath(Path.Combine(root,"user/.v8-ci")), [Path.GetFullPath(Path.Combine(root,"components"))]);
        var nodes = All((await Read(source)).Roots).ToArray();
        Assert.Contains(nodes, node => node.Name == "01_AstraLinux" && node.Cleanup == ProjectFileCleanup.Contents);
        Assert.Contains(nodes, node => node.Name == "05_v8-runner" && node.Cleanup == ProjectFileCleanup.None);
        Assert.Contains(nodes, node => node.Name == "06_SonarScanner" && node.Cleanup == ProjectFileCleanup.None);
    }

    [Fact]
    public async Task ExternalConfigurationResolvesSonarAndSyntaxRelativeToItsOwnDirectory()
    {
        var config=Write("external/v8ci.yaml","project: v8project.yaml\nsonar:\n  properties_file: sonar-project.properties\nsyntax:\n  exception_file: known.txt\n");
        var sonar=Write("external/sonar-project.properties");var syntax=Write("external/known.txt");
        var source=new LocalProjectFiles(new(new("current",Path.GetFullPath(Path.Combine(root,"repo"))),config),[],Path.GetFullPath(Path.Combine(root,"user/.v8-ci")),[]);
        var nodes=All((await Read(source)).Roots).ToArray();
        Assert.Contains(nodes,node=>node.Path==sonar);
        Assert.Contains(nodes,node=>node.Path==syntax);
        Assert.DoesNotContain(nodes,node=>node.Path==Path.GetFullPath(Path.Combine(root,"repo/known.txt")));
    }

    [Fact]
    public async Task ExplicitConfigurationReferenceCannotExposeProtectedEntryNames()
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\n");
        var secret=Write("user/.v8-ci/security/secrets/private-entry-name","{}");
        Write("repo/v8project.yaml","tests:\n  va:\n    params_path: '"+secret.Replace("'","''")+"'\n");
        var snapshot=await Read(Source());
        Assert.DoesNotContain("private-entry-name",System.Text.Json.JsonSerializer.Serialize(snapshot));
        Assert.Contains(All(snapshot.Roots),node=>node.Name=="secrets");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComponentManifestRequiresConfiguredRootAndOverlappingBuildIsShownOnce(bool configured)
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\n");
        Write("repo/build/01_AstraLinux/.v8-ci-manifest.json","{\"Identity\":\""+new string('a',64)+"\",\"Files\":[],\"Derived\":[],\"Retired\":[]}");
        var build=Path.GetFullPath(Path.Combine(root,"repo/build"));
        var source=new LocalProjectFiles(new(new("current",Path.GetFullPath(Path.Combine(root,"repo"))),Path.GetFullPath(Path.Combine(root,"repo/v8ci.yaml"))),
            [],Path.GetFullPath(Path.Combine(root,"user/.v8-ci")),configured?[build]:[]);
        var nodes=All((await Read(source)).Roots).ToArray();
        Assert.Single(nodes,node=>node.Path==build);
        var component=Assert.Single(nodes,node=>node.Name=="01_AstraLinux");
        Assert.Equal(configured?ProjectFileCleanup.Contents:ProjectFileCleanup.None,component.Cleanup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalImageMetadataUsesActualTagsAndReportsFailedRowsAsPartial(bool failure)
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\n");
        var id="sha256:"+new string('a',64);var badId="sha256:"+new string('b',64);
        var state=Write("docker-state.json",new JsonObject{["components"]=true,["context"]="desktop-linux",["endpoint"]="npipe:////./pipe/dockerDesktopLinuxEngine",
            ["targetReference"]="repo:old",["candidateId"]=id,["scenario"]="success",["metadataFailId"]=failure?badId:null,
            ["images"]=new JsonArray(new JsonObject{["reference"]="repo:old",["id"]=id,["size"]=100,["labels"]=new JsonObject(),
                ["metadataTags"]=new JsonArray("repo:actual")},new JsonObject{["reference"]="repo:second",["id"]=badId,["size"]=200,["labels"]=new JsonObject()})}.ToJsonString());
        var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
        var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var project=ProjectCatalog.Resolve(Path.Combine(root,"repo"));
        var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],project.RepositoryPath,probe,[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var desktop=await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var store=new LocalImageSettingsStore(Path.Combine(root,"settings"));
        await store.SaveAsync(new(project.Id,Path.Combine(project.RepositoryPath,"v8ci.yaml")),new(new(),
            [new(null,new("repo:old",id,100,"desktop-linux",desktop.Identity.Endpoint,desktop.Identity.Fingerprint),desktop.EngineId),
             new("second",new("repo:second",badId,200,"desktop-linux",desktop.Identity.Endpoint,desktop.Identity.Fingerprint),desktop.EngineId)]),default);
        var updates=new List<ProjectFileNode>();
        var rows=await LocalProjectFiles.ReadImagesAsync(executable,owner,desktop,[new(project,Path.Combine(project.RepositoryPath,"v8ci.yaml"))],project.Id,store,
            default,progress:updates.Add,probeEnvironment:probe);
        Assert.Contains(rows,node=>node.Path=="repo:actual");
        Assert.DoesNotContain(rows,node=>node.Path=="repo:old");
        Assert.Equal(failure?ProjectFileMeasurement.Partial:ProjectFileMeasurement.Complete,updates[^1].Measurement);
        Assert.Contains(updates,node=>node.Children.Any(child=>child.Path=="repo:actual"));
        Assert.Empty(registry.Records);
    }

    [Theory]
    [InlineData("", "sonarsource/sonar-scanner-cli:latest")]
    [InlineData("sonar:\n  server_url: http://sonar\n", "sonarsource/sonar-scanner-cli:latest")]
    [InlineData("sonar:\n  scanner:\n    image: sonarsource/sonar-scanner-cli:fixed\n", "sonarsource/sonar-scanner-cli:fixed")]
    [InlineData("sonar:\n  scanner:\n    image: sonarsource/sonar-scanner-cli:fixed\nprofiles:\n  test:\n    run: {}\n", "sonarsource/sonar-scanner-cli:fixed")]
    public async Task ScannerImageFollowsTheEffectiveReference(string configuration, string expectedReference)
    {
        var config=Write("repo/v8ci.yaml",configuration);
        var id="sha256:"+new string('a',64);var second="sha256:"+new string('b',64);
        var state=Write("scanner-state.json",new JsonObject{["components"]=true,["context"]="desktop-linux",["endpoint"]="npipe:////./pipe/dockerDesktopLinuxEngine",
            ["targetReference"]="unused:tag",["candidateId"]=id,["scenario"]="success",["images"]=new JsonArray(
                new JsonObject{["reference"]="sonarsource/sonar-scanner-cli:latest",["id"]=id,["size"]=100,["labels"]=new JsonObject()},
                new JsonObject{["reference"]="sonarsource/sonar-scanner-cli:fixed",["id"]=second,["size"]=200,["labels"]=new JsonObject()})}.ToJsonString());
        var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
        var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var project=ProjectCatalog.Resolve(Path.Combine(root,"repo"));
        var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],project.RepositoryPath,probe,[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var desktop=await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var rows=await LocalProjectFiles.ReadImagesAsync(executable,owner,desktop,[new(project,config)],project.Id,new(Path.Combine(root,"settings")),default,probeEnvironment:probe);
        var scanner=Assert.Single(rows);
        Assert.Equal(expectedReference,scanner.Path);
        Assert.Null(scanner.Owner);
        Assert.Contains("проверяется и обновляется",scanner.Description);
    }

    [Fact]
    public async Task PartialImageSnapshotSurvivesDeadlineAndLateImageResultIsIgnored()
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\n");
        var blocked=new TaskCompletionSource();
        var node=new ProjectFileNode("repo:ready","repo:ready",ProjectFileKind.Image){Bytes=100,Measurement=ProjectFileMeasurement.Complete};
        async Task Images(Action<ProjectFileNode> progress,CancellationToken ct)
        {
            progress(new("Образы",null,ProjectFileKind.Images){Children=[node],Measurement=ProjectFileMeasurement.Pending});
            await blocked.Task;
            progress(new("Образы",null,ProjectFileKind.Images){Children=[],Measurement=ProjectFileMeasurement.Complete});
        }
        var source=new LocalProjectFiles(new(new("current",Path.GetFullPath(Path.Combine(root,"repo"))),Path.GetFullPath(Path.Combine(root,"repo/v8ci.yaml"))),
            [],Path.GetFullPath(Path.Combine(root,"user/.v8-ci")),[],timeout:TimeSpan.FromMilliseconds(200),readImageProgress:Images);
        var snapshot=await Read(source).WaitAsync(TimeSpan.FromSeconds(3));
        var images=Assert.Single(snapshot.Roots,root=>root.Kind==ProjectFileKind.Images);
        Assert.Single(images.Children);
        Assert.Equal(ProjectFileMeasurement.Partial,images.Measurement);
        blocked.SetResult();
        Assert.Single(images.Children);
    }

    [Fact]
    public async Task OnlyLiveRegisteredTemporaryObjectsReceiveCleanupMarks()
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\n");
        var temporary=Write("user/.v8-ci/cache/temporary/platform.run","binary");
        var folder=Path.GetFullPath(Path.Combine(root,"user/.v8-ci/cache/temporary/image-id"));
        Write("user/.v8-ci/cache/temporary/image-id/archive","binary");
        var scanner=Write("components/06_SonarScanner/archive.partial","partial");
        using(var fileScope=V8Ci.Gui.Storage.TemporaryCleanup.Track(temporary,ProjectFileCleanup.File,"1. Временный файл платформы, удаляется создавшей операцией"))
        using(var folderScope=V8Ci.Gui.Storage.TemporaryCleanup.Track(folder,ProjectFileCleanup.Directory,"1. Временная папка, удаляется создавшей операцией"))
        using(var scannerScope=V8Ci.Gui.Storage.TemporaryCleanup.Track(scanner,ProjectFileCleanup.File,"2. Временный файл подготовки SonarScanner"))
        {
            var source=new LocalProjectFiles(new(new("current",Path.GetFullPath(Path.Combine(root,"repo"))),Path.GetFullPath(Path.Combine(root,"repo/v8ci.yaml"))),
                [],Path.GetFullPath(Path.Combine(root,"user/.v8-ci")),[Path.GetFullPath(Path.Combine(root,"components"))]);
            var nodes=All((await Read(source)).Roots).ToArray();
            Assert.Contains(nodes,node=>node.Path==temporary&&node.Cleanup==ProjectFileCleanup.File);
            Assert.Contains(nodes,node=>node.Path==folder&&node.Cleanup==ProjectFileCleanup.Directory);
            Assert.DoesNotContain(nodes,node=>node.Path==scanner);
            Assert.Contains(nodes,node=>node.Name=="temporary"&&node.Cleanup==ProjectFileCleanup.Contents);
        }
        var after=All((await Read(Source())).Roots).ToArray();
        Assert.Contains(after,node=>node.Path==temporary&&node.Cleanup==ProjectFileCleanup.None);
    }

    [Fact]
    public async Task SelectedExternalEnvironmentAndPolicyShowMetadataWithoutEnumeratingParents()
    {
        Write("repo/v8ci.yaml","project: v8project.yaml\n");
        var env=Write("external/selected.env","TOKEN=hidden");var policy=Write("external/policy.yaml","{}");
        Write("external/unrelated.txt","ignored");
        var project=new LocalProjectFilesProject(new("current",Path.GetFullPath(Path.Combine(root,"repo"))),Path.GetFullPath(Path.Combine(root,"repo/v8ci.yaml")))
        { AdditionalSettings=new Dictionary<string,string>{{env,"Выбранный файл окружения"},{policy,"Действующая политика v8-ci"}} };
        var source=new LocalProjectFiles(project,[],Path.GetFullPath(Path.Combine(root,"user/.v8-ci")),[]);
        var snapshot=await Read(source);var nodes=All(snapshot.Roots).ToArray();
        Assert.Contains(nodes,node=>node.Path==env&&node.Description=="Выбранный файл окружения");
        Assert.Contains(nodes,node=>node.Path==policy);
        Assert.DoesNotContain(nodes,node=>node.Name=="unrelated.txt");
        Assert.DoesNotContain("TOKEN=hidden",System.Text.Json.JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public async Task WindowsJunctionInConfigurationChainAndBuildIsNotTraversed()
    {
        Write("repo/v8ci.yaml","project: linked/runner.yaml\n");
        var target=Path.GetFullPath(Path.Combine(root,"outside"));
        Write("outside/runner.yaml","tests:\n  va:\n    params_path: params.json\n");Write("outside/params.json","{}");
        var junction=Path.GetFullPath(Path.Combine(root,"repo/linked"));
        var build=Path.GetFullPath(Path.Combine(root,"repo/build"));Directory.CreateDirectory(build);
        var nested=Path.Combine(build,"foreign");
        using var process=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
            ArgumentList={"-NoProfile","-NonInteractive","-Command",
                "New-Item -ItemType Junction -Path '"+junction.Replace("'","''")+"' -Target '"+target.Replace("'","''")+"' | Out-Null; New-Item -ItemType Junction -Path '"+nested.Replace("'","''")+"' -Target '"+target.Replace("'","''")+"' | Out-Null"}})!;
        await process.WaitForExitAsync();Assert.Equal(0,process.ExitCode);
        try
        {
            var nodes=All((await Read(Source())).Roots).ToArray();
            Assert.Contains(nodes,node=>node.Path==Path.Combine(junction,"runner.yaml")&&node.Measurement==ProjectFileMeasurement.Unavailable);
            Assert.Contains(nodes,node=>node.Path==nested&&node.Measurement==ProjectFileMeasurement.Unavailable&&node.Children.Count==0);
            Assert.DoesNotContain(nodes,node=>node.Name=="params.json");
        }
        finally { Directory.Delete(junction);Directory.Delete(nested); }
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task ActualUserStoreHasExactAggregateWithoutExposingSecrets()
    {
        var store = Environment.GetEnvironmentVariable("V8CI_GUI_FILE_MANAGER_STORE") ?? throw new InvalidOperationException("Set user store path");
        var config = Write("repo/v8ci.yaml");
        var source = new LocalProjectFiles(new(new("current", Path.GetFullPath(Path.Combine(root, "repo"))), config), [], store, []);
        var snapshot = await Read(source);
        var user = Assert.Single(ProjectFilesTree.Build(snapshot, false).Roots, node => node.Path == Path.GetFullPath(store));
        Assert.Equal(ProjectFileMeasurement.Complete, user.Measurement);
        Assert.DoesNotContain(All(user.Children), node => node.Path is not null && node.Path.StartsWith(Path.Combine(store,"security","secrets") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.All(snapshot.CleanupPaths, item => Assert.True(File.Exists(item.Path) || Directory.Exists(item.Path)));
        Assert.DoesNotContain(snapshot.CleanupPaths, item => item.Label.Contains("01_AstraLinux") || item.Label.Contains("06_SonarScanner"));
        Assert.True(user.Bytes > 0);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task ActualDesktopFileManagerReadsRawImageMetadataWithoutOperations()
    {
        var executable=Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE")??throw new InvalidOperationException("Set Docker executable");
        var config=Write("repo/v8ci.yaml","project: v8project.yaml\n");
        var host=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(pair=>(string)pair.Key,pair=>(string)pair.Value!,StringComparer.OrdinalIgnoreCase);
        var project=ProjectCatalog.Resolve(Path.Combine(root,"repo"));
        var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],project.RepositoryPath,host,[],[]);
        using var operations=new OperationRegistry(Path.Combine(root,"operations"));
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var desktop=await new LocalDesktop(executable,operations).ProbeAsync(owner,stop.Token);
        var runtime=new DockerRuntime(executable);
        var listed=await new DockerClient(executable,owner).ListImageReferencesAsync(desktop.Identity.Context,stop.Token);
        if(listed.Count==0)return;
        var expected=listed[0];
        var store=new LocalImageSettingsStore(Path.Combine(root,"settings"));
        await store.SaveAsync(new(project.Id,config),new(new(),[]){WorkingImage=new(null,expected,desktop.EngineId)},stop.Token);
        var before=Directory.GetFiles(Path.Combine(root,"settings"),"*",SearchOption.AllDirectories).ToDictionary(path=>path,File.ReadAllBytes);
        var nodes=await LocalProjectFiles.ReadImagesAsync(executable,owner,desktop,[new(project,config)],project.Id,store,stop.Token);
        Assert.Contains(nodes,node=>node.IsWorkingImage&&node.Path==expected.Reference&&node.Bytes>=0);
        Assert.Empty(operations.Records);
        Assert.All(before,pair=>Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key)));
    }

    public void Dispose() => Directory.Delete(root, true);
}
