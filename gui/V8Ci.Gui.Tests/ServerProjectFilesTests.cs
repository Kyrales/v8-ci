using System.IO;
using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.ProjectFiles;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerProjectFilesTests
{
    private static readonly LocalProjectKey Project = new("project-id", "C:\\repo\\v8ci.yaml");
    private static ServerProfile Profile => new() { StateRoot = "/custom/state", BinaryPath = "/opt/bin/v8-ci", PolicyPath = "/policy/current.yaml" };

    [Fact]
    [Trait("Category","Workstation")]
    public async Task ActualServerImageSizeMatchesImagesPageListing()
    {
        var host=Environment.GetEnvironmentVariable("V8CI_IMAGE_SIZE_SERVER")??throw new InvalidOperationException("Set saved server host");
        var reference=Environment.GetEnvironmentVariable("V8CI_IMAGE_SIZE_REFERENCE")??throw new InvalidOperationException("Set image reference");
        var store=new ServerProfileStore();var profile=Assert.Single(store.Load(),value=>value.Host==host);
        var ssh=new ServerSsh(profile,store);
        var script=V8Ci.Gui.Docker.DockerRecipeTemplate.Render("project-files-images.py",new Dictionary<string,string>(),false);
        async Task<JsonDocument> Probe(object data)
        {
            var payload=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(data));
            var response=await ssh.RunAsync("python3 - "+ServerSsh.Quote(payload),default,script);
            Assert.Equal(0,response.ExitCode);return JsonDocument.Parse(response.Output);
        }
        var page=await new ServerRegistry(ssh,profile.Registry,reference,profile.DockerConfigPath).ListImagesAsync(default);
        var selected=Assert.Single(page,image=>image.Reference==reference);
        using var listed=await Probe(new{Mode="list",Config=profile.DockerConfigPath});
        var engine=listed.RootElement.GetProperty("EngineId").GetString();
        var sizes=listed.RootElement.GetProperty("ListedSizes").EnumerateObject().ToDictionary(pair=>pair.Name,pair=>V8Ci.Gui.Docker.DockerImageSize.Parse(pair.Value.GetString()));
        using var inspected=await Probe(new{Mode="inspect",Config=profile.DockerConfigPath,Ids=new[]{selected.Id},EngineId=engine});
        var rows=ProjectFilesImages.Read(inspected.RootElement.GetProperty("Images").GetRawText(),"project",
            new Dictionary<string,IReadOnlyList<ProjectImageBinding>>{["project"]=[new(reference,selected.Id,true)]},new Dictionary<string,string>(),[],listedSizes:sizes);
        var actual=Assert.Single(rows,image=>image.Path==reference);
        Assert.Equal(V8Ci.Gui.Docker.DockerImageSize.Parse(selected.SizeDisplay),actual.Bytes);
        Assert.True(actual.Bytes>11_000_000_000L,$"Unexpected list size: {actual.Bytes}");
        Assert.True(inspected.RootElement.GetProperty("Images")[0].GetProperty("Size").GetInt64()<5_000_000_000L);
    }

    [Fact]
    public async Task RemoteManagerUsesImageListSizeInsteadOfInspectSize()
    {
        var id="sha256:"+new string('a',64);
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.Contains("docker-inspect"))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var list=json.RootElement.GetProperty("Mode").GetString()=="list";
            var rows=list?Array.Empty<object>():new object[]{new{Id=id,RepoTags=new[]{"repo:tag"},Size=4052066939L}};
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{EngineId="engine",Ids=new[]{id},SharedIds=new[]{id},Images=rows,Partial=false,
                ListedSizes=list?new Dictionary<string,string>{{id,"11.8GB"}}:null}),""));
        });
        var source=new ServerProjectFiles(Profile,Project,ssh);var snapshot=source.KnownPaths();
        await foreach(var value in source.ReadAsync(default))snapshot=value;
        Assert.Equal(11800000000L,Assert.Single(Assert.Single(snapshot.Roots,node=>node.Kind==ProjectFileKind.Images).Children).Bytes);
    }

    [Fact]
    public void OverlappingProjectNamesAndDigestSelectionKeepWorkingTaggedImage()
    {
        const string data="""[{"Id":"sha256:a","RepoTags":["registry/foo-bar:tag"],"RepoDigests":["registry/foo-bar@sha256:a"],"Size":100}]""";
        var bindings=new Dictionary<string,IReadOnlyList<ProjectImageBinding>>{["current"]=[new("registry/foo-bar@sha256:a","",true,false)]};
        var rows=ProjectFilesImages.Read(data,"current",bindings,new Dictionary<string,string>(),[],
            new Dictionary<string,string>{["current"]="foo-bar",["other"]="foo"});
        var image=Assert.Single(rows);Assert.True(image.IsWorkingImage);Assert.Equal("current",image.Owner);Assert.Equal("registry/foo-bar:tag",image.Path);
    }

    [Fact]
    public async Task RefreshInputsPreservesExplicitBaseWithoutDiscoveryMarker()
    {
        const string file="/srv/v8-ci/inputs/base.dt";
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read\n",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            if(json.RootElement.GetProperty("Mode").GetString()=="discover")return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            var path=json.RootElement.GetProperty("Path").GetString()!;
            var node=new ProjectFileNode(path.Split('/').Last(),path,path==file?ProjectFileKind.File:ProjectFileKind.Directory){Bytes=path==file?12:0,Measurement=ProjectFileMeasurement.Complete};
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{Nodes=new[]{node},NextOffset=(int?)null}),""));
        });
        var source=new ServerProjectFiles(Profile with{ImageInputs=new(){Base=new("base.dt",file)}},Project,ssh);
        var initial=source.KnownPaths();await foreach(var value in source.ReadAsync(default))initial=value;
        var updated=await source.RefreshDirectoryAsync(initial,Assert.Single(Flatten(initial.Roots),node=>node.Path=="/srv/v8-ci/inputs"),default);
        Assert.Equal(12,Assert.Single(Flatten(updated.Roots),node=>node.Path==file).Bytes);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task ActualSavedServerWorkingImageMatchesImageListAndFolderRefreshIsScoped()
    {
        var host=Environment.GetEnvironmentVariable("V8CI_FILE_MANAGER_SAVED_SERVER")??throw new InvalidOperationException("Set saved server host");
        var identity=V8Ci.Gui.Projects.ProjectCatalog.Resolve("F:\\1C\\Projects\\v8_ci_gitlab");
        var key=new LocalProjectKey(identity.Id,Path.Combine(identity.RepositoryPath,"v8ci.yaml"));
        var store=new ServerProfileStore();var profile=Assert.Single(store.Load(key),value=>value.Host==host);
        var transport=new ServerSsh(profile,store);
        var commands=new List<string>();
        var ssh=new RecordingSsh(transport,commands);
        var source=new ServerProjectFiles(profile,key,ssh,projectName:identity.Name);
        ProjectFilesSnapshot snapshot=source.KnownPaths();
        await foreach(var value in source.ReadAsync(default))snapshot=value;
        var images=Assert.Single(snapshot.Roots,node=>node.Kind==ProjectFileKind.Images).Children;
        var working=ServerRunImages.Get(profile,key);
        Assert.False(string.IsNullOrEmpty(working));
        Assert.Contains(images,image=>image.Path==working&&image.IsWorkingImage);
        Assert.Single(images,image=>image.Path=="sonarsource/sonar-scanner-cli:latest");
        Assert.DoesNotContain(images,image=>image.Path!.StartsWith("sonarsource/sonar-scanner-cli@",StringComparison.Ordinal));
        var expected=await new ServerRegistry(transport,profile.Registry,working,profile.DockerConfigPath).ListImagesAsync(default);
        foreach(var image in expected.Where(image=>ProjectImages.Matches(image,identity.Name,[working])))
            Assert.Contains(images,row=>row.Path==image.Reference);
        commands.Clear();
        var directory=Assert.Single(Flatten(snapshot.Roots),node=>node.Path=="/srv/v8-ci/inputs/software/platform");
        await source.RefreshDirectoryAsync(snapshot,directory,default);
        Assert.All(commands,command=>Assert.StartsWith("# v8-ci-project-files-read\n",command));
        foreach(var command in commands)
        {
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            Assert.StartsWith(directory.Path!,json.RootElement.GetProperty("Path").GetString());
        }
    }

    private sealed class RecordingSsh(IServerSsh transport,List<string> commands):IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {lock(commands)commands.Add(command);return transport.RunAsync(command,ct,standardInput,timeout);}
        public Task UploadAsync(Stream source,string path,CancellationToken ct)=>throw new InvalidOperationException("Read-only");
        public Task DownloadAsync(string path,Stream target,CancellationToken ct)=>throw new InvalidOperationException("Read-only");
    }

    [Fact]
    public void WorkingTagUsesSameProjectMatchingAsServerImageList()
    {
        const string reference="registry.example/v8_ci_gitlab:current";
        const string data="""[{"Id":"sha256:actual","RepoTags":["registry.example/v8_ci_gitlab:current"],"Size":100}]""";
        var rows=ProjectFilesImages.Read(data,"project",new Dictionary<string,IReadOnlyList<ProjectImageBinding>>
            { ["project"]=[new(reference,"sha256:old",true,false)] },new Dictionary<string,string>(),[],
            new Dictionary<string,string>{["project"]="v8_ci_gitlab"});
        var image=Assert.Single(rows);Assert.True(image.IsWorkingImage);Assert.Equal(reference,image.Path);
    }

    [Fact]
    public async Task DirectoryRefreshDoesNotReadDockerPolicyOrOtherBranches()
    {
        const string directory="/srv/v8-ci/inputs/software/platform";
        var version=1;
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read\n",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            if(json.RootElement.GetProperty("Mode").GetString()=="discover")return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            var path=json.RootElement.GetProperty("Path").GetString()!;
            var node=new ProjectFileNode(path.Split('/').Last(),path,ProjectFileKind.Directory){Measurement=ProjectFileMeasurement.Complete,Bytes=0};
            if(path==directory)node=node with{Bytes=null,Children=[new("file"+version,directory+"/file"+version,ProjectFileKind.File){Bytes=version,Measurement=ProjectFileMeasurement.Complete}]};
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{Nodes=new[]{node},NextOffset=(int?)null}),""));
        });
        var source=new ServerProjectFiles(Profile,Project,ssh);
        ProjectFilesSnapshot snapshot=source.KnownPaths();
        await foreach(var value in source.ReadAsync(default))snapshot=value;
        ssh.Commands.Clear();version=2;
        var updated=await source.RefreshDirectoryAsync(snapshot,Assert.Single(Flatten(snapshot.Roots),node=>node.Path==directory),default);
        Assert.Single(ssh.Commands);
        using var request=JsonDocument.Parse(Convert.FromBase64String(ssh.Commands[0].Split('\n')[1].Split(' ').Last().Trim('\'')));
        Assert.Equal(directory,request.RootElement.GetProperty("Path").GetString());
        var branch=Assert.Single(Flatten(ProjectFilesTree.Build(updated,false).Roots),node=>node.Path==directory);
        Assert.Equal(2,branch.Bytes);Assert.Single(branch.Children);Assert.Equal("file2",branch.Children[0].Name);
    }

    [Fact]
    public void SameImageTagAndDigestAreOneRowWhileDistinctTagsRemain()
    {
        const string data = """
        [{"Id":"sha256:a","RepoTags":["scanner:latest","scanner:latest"],"RepoDigests":["scanner@sha256:a"],"Size":5},
         {"Id":"sha256:a","RepoTags":[],"RepoDigests":["scanner@sha256:a"],"Size":5},
         {"Id":"sha256:b","RepoTags":["repo:one","repo:two"],"Size":6}]
        """;
        var result = ProjectFilesImages.Read(data,"current",new Dictionary<string,IReadOnlyList<ProjectImageBinding>>
            { ["current"] = [new("repo:one","sha256:b",true)] },new Dictionary<string,string>(),["sha256:a"]);
        Assert.Equal(3,result.Count);
        Assert.Single(result,node=>node.Path=="scanner:latest");
        Assert.DoesNotContain(result,node=>node.Path!.Contains('@'));
        Assert.Contains(result,node=>node.Path=="repo:two");
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ActualServerTreeReadsContainersAndLockContentsWithoutMutations()
    {
        var host = Environment.GetEnvironmentVariable("V8CI_FILE_MANAGER_SSH_HOST") ?? throw new InvalidOperationException("Set explicit SSH host");
        var key = Environment.GetEnvironmentVariable("V8CI_FILE_MANAGER_SSH_KEY") ?? throw new InvalidOperationException("Set SSH identity");
        var known = Environment.GetEnvironmentVariable("V8CI_FILE_MANAGER_SSH_KNOWN_HOSTS") ?? throw new InvalidOperationException("Set pinned known hosts");
        Assert.True(File.Exists(key)); Assert.True(File.Exists(known));
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var ssh = new FakeSsh(async (command, ct) =>
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32/OpenSSH/ssh.exe"))
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = new System.Text.UTF8Encoding(false), StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            foreach (var arg in new[] { "-F", "NUL", "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "IdentitiesOnly=yes",
                "-o", "IdentityAgent=none", "-o", "PreferredAuthentications=publickey", "-o", "GlobalKnownHostsFile=NUL", "-o", "UserKnownHostsFile=" + known.Replace('\\','/'),
                "-o", "UpdateHostKeys=no", "-o", "ConnectTimeout=10", "-i", key, host, command }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(ct); var error = process.StandardError.ReadToEndAsync(ct);
            var script = command.StartsWith("# v8-ci-project-files-timers", StringComparison.Ordinal) ? "project-files-timers.py"
                : command.StartsWith("# v8-ci-project-files-docker-inspect", StringComparison.Ordinal) ? "project-files-images.py" : "project-files.py";
            try { await process.StandardInput.WriteAsync(V8Ci.Gui.Docker.DockerRecipeTemplate.Render(script, new Dictionary<string,string>(), false)); }
            catch (IOException failure) { failures.Enqueue(failure.Message + " " + await error); throw; }
            process.StandardInput.Close(); await process.WaitForExitAsync(ct);
            var stdout = await output; var stderr = await error;
            if (process.ExitCode != 0) failures.Enqueue(stderr);
            return new ServerCommandResult(process.ExitCode, stdout, stderr);
        });
        var profile = new ServerProfile { StateRoot = "/srv/v8-ci", BinaryPath = "/usr/local/bin/v8-ci", PolicyPath = "/srv/v8-ci/policy.yaml", Username = "root" };
        var identity = V8Ci.Gui.Projects.ProjectCatalog.Resolve("F:\\1C\\Projects\\v8_ci_gitlab");
        ProjectFilesSnapshot? last = null;
        await foreach (var snapshot in new ServerProjectFiles(profile, new(identity.Id, Path.Combine(identity.RepositoryPath,"v8ci.yaml")), ssh).ReadAsync(default)) last = snapshot;
        var rows = Flatten(ProjectFilesTree.Build(last!, false).Roots).ToArray();
        Assert.Empty(failures);
        foreach (var path in new[] { "/srv/v8-ci/direct", "/srv/v8-ci/ci-image-builds", "/srv/gitflic-runner/locks/v8-ci" })
            Assert.True(Assert.Single(rows, row => row.Path == path).Measurement == ProjectFileMeasurement.Complete,
                path + ": " + Assert.Single(rows, row => row.Path == path).SizeText);
        Assert.DoesNotContain(rows, row => row.Kind == ProjectFileKind.Group);
        Assert.Contains(last!.CleanupPaths, item => item.Path == "/srv/v8-ci/direct");
        Assert.Contains(last.CleanupPaths, item => item.Path == "/srv/v8-ci/ci-image-builds");
    }

    [Fact]
    public void KnownPathsRespectSeparateRootsSavedInputsAndConditionalCleanup()
    {
        var profile = Profile with { DoNotStoreDistributions = true, ServerWithoutInternet = true, DoNotStoreSystemDistributions = true,
            ImageInputs = new() { Base = new("base.dt", "/srv/v8-ci/inputs/my project/base/base.dt") } };
        var ssh = new FakeSsh((_, _) => throw new InvalidOperationException("Known paths must not use SSH"));
        var snapshot = new ServerProjectFiles(profile, Project, ssh).KnownPaths();
        var nodes = Flatten(snapshot.Roots).ToArray();
        Assert.Contains(nodes, node => node.Path == "/opt/bin/v8-ci");
        Assert.Contains(nodes, node => node.Path == "/custom/state/direct");
        Assert.Contains(nodes, node => node.Path == "/srv/v8-ci/inputs/my project/base/base.dt");
        Assert.Contains(nodes, node => node.Path == "/srv/v8-ci/inputs/software/system" && node.Cleanup != ProjectFileCleanup.None);
        Assert.Contains(nodes, node => node.Path == "/srv/v8-ci/locks/inputs.lock");
        Assert.Contains(nodes, node => node.Path == "/srv/v8-ci/locks/scanners/sonarsource/sonar-scanner-cli/latest.lock");
        Assert.Equal(4, snapshot.CleanupRules.Count);
        Assert.Empty(ssh.Commands);
        Assert.DoesNotContain(nodes, node => node.Name == "Отдельные пути" || node.Kind == ProjectFileKind.Group);
        var binaryParent = Assert.Single(nodes, node => node.Path == "/opt/bin");
        Assert.Contains(binaryParent.Children, node => node.Path == "/opt/bin/v8-ci");
    }

    [Fact]
    public async Task EmptyProjectContainersAreMeasuredAndCleanupPathsAreCopyableDirectories()
    {
        var ssh = new FakeSsh((command, _) =>
        {
            if (!command.StartsWith("# v8-ci-project-files-read\n", StringComparison.Ordinal)) throw new IOException();
            using var json = JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var data = json.RootElement;
            if (data.GetProperty("Mode").GetString() == "discover") return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            var path = data.GetProperty("Path").GetString()!;
            var node = new ProjectFileNode(path.Split('/').Last(), path, ProjectFileKind.Directory) { Measurement = ProjectFileMeasurement.Complete,
                Bytes = data.GetProperty("Scan").GetBoolean() ? 0 : null };
            return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new { Nodes = new[] { node }, NextOffset = (int?)null }), ""));
        });
        ProjectFilesSnapshot? last = null;
        await foreach (var snapshot in new ServerProjectFiles(Profile with { DoNotStoreDistributions = true }, Project, ssh).ReadAsync(default)) last = snapshot;
        var measured = Flatten(ProjectFilesTree.Build(last!, false).Roots).ToArray();
        foreach (var path in new[] { "/srv/v8-ci/ci-image-builds", "/custom/state/direct" })
        {
            var node = Assert.Single(measured, node => node.Path == path);
            Assert.Equal(0, node.Bytes);
            Assert.Equal(ProjectFileMeasurement.Complete, node.Measurement);
        }
        Assert.Contains(last!.CleanupPaths, item => item.Path == "/srv/v8-ci/inputs/software/platform" && item.Label == item.Path);
        Assert.Contains(last.CleanupPaths, item => item.Path == "/srv/v8-ci/ci-image-builds");
        Assert.All(last.CleanupPaths, item => Assert.Equal("", item.Explanation));
    }

    [Fact]
    public void MissingBaseBindingDoesNotCreateSyntheticFileRow()
    {
        var source=new ServerProjectFiles(Profile,Project,new FakeSsh((_,_)=>throw new IOException()));
        Assert.DoesNotContain(Flatten(source.KnownPaths().Roots),node=>node.Name=="База проекта"
            || node.Kind==ProjectFileKind.File&&node.Path is null);
    }

    [Fact]
    public async Task DockerResultArrivesWhileFilesystemIsStillWaitingAndDeadlineKeepsIt()
    {
        var wait = new TaskCompletionSource<ServerCommandResult>();
        var ssh = new FakeSsh((command, _) => command.Contains("docker-inspect")
            ? Task.FromResult(new ServerCommandResult(0, "{\"EngineId\":\"engine\",\"Ids\":[],\"SharedIds\":[],\"Images\":[],\"Partial\":false}", ""))
            : wait.Task);
        var source = new ServerProjectFiles(Profile, Project, ssh, TimeSpan.FromMilliseconds(150));
        var results = new List<ProjectFilesSnapshot>();
        await foreach (var snapshot in source.ReadAsync(default)) results.Add(snapshot);
        Assert.NotEmpty(results);
        Assert.Contains(results, snapshot => snapshot.Roots.Any(node => node.Kind == ProjectFileKind.Images && node.Measurement == ProjectFileMeasurement.Complete));
        Assert.DoesNotContain(Flatten(results[^1].Roots), node => node.Measurement == ProjectFileMeasurement.Pending);
        wait.SetResult(new(0, "[]", ""));
    }

    [Fact]
    public async Task BrokenConnectionPreservesKnownPathsAndUsesOnlyReadCommands()
    {
        var ssh = new FakeSsh((_, _) => throw new IOException("connection lost"));
        ProjectFilesSnapshot? last = null;
        await foreach (var snapshot in new ServerProjectFiles(Profile, Project, ssh).ReadAsync(default)) last = snapshot;
        Assert.NotNull(last);
        Assert.Contains(Flatten(last.Roots), node => node.Path == "/opt/bin/v8-ci");
        Assert.All(ssh.Commands, command => Assert.DoesNotContain("mkdir", command));
        Assert.All(ssh.Commands, command => Assert.DoesNotContain("clean --dry-run", command));
        Assert.All(ssh.Commands, command => Assert.DoesNotContain("systemctl start", command));
    }

    [Fact]
    public void ImageOwnershipRequiresExactIdOrUniqueLabelAndKeepsAliases()
    {
        var known = new Dictionary<string, IReadOnlyList<ProjectImageBinding>>
        { ["current"] = [new("repo:working", "sha256:a", true)], ["other"] = [new("repo:old", "sha256:b", false)] };
        const string data = """
        [{"Id":"sha256:a","RepoTags":["repo:working","repo:alias"],"Size":1234567,"Created":"2026-01-01T10:00:00Z"},
         {"Id":"sha256:b","RepoTags":["repo:old"],"Size":100,"Metadata":{"LastTagTime":"2026-12-01T10:00:00Z"}},
         {"Id":"sha256:replaced","RepoTags":["repo:working"],"Size":500},
         {"Id":"sha256:unrelated","RepoTags":["other-project:latest"],"Size":600}]
        """;
        var nodes = ProjectFilesImages.Read(data, "current", known, new Dictionary<string,string>(), []).ToArray();
        Assert.Equal(3, nodes.Length);
        Assert.Single(nodes, node => node.IsWorkingImage);
        Assert.Contains(nodes, node => node.Path == "repo:alias" && node.Bytes == 1234567);
        Assert.Contains(nodes, node => node.Owner == "other");
        Assert.DoesNotContain(nodes, node => node.Path == "other-project:latest");
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ActualMetadataScriptRejectsLinksAndMountsAndPaginatesReadOnly()
    {
        var source = V8Ci.Gui.Docker.DockerRecipeTemplate.Render("project-files.py", new Dictionary<string, string>(), false);
        var harness = "source=" + JsonSerializer.Serialize(source) + "\n" + """
import base64,contextlib,io,json,os,pathlib,subprocess,sys,tempfile
with tempfile.TemporaryDirectory() as temp:
 root=pathlib.Path(temp);folder=root/'run';folder.mkdir();outside=root/'outside';outside.mkdir();(outside/'secret').write_text('private')
 for index in range(140): (folder/str(index)).write_bytes(b'123')
 (folder/'linked').symlink_to(outside,target_is_directory=True)
 (root/'redirect').symlink_to(folder,target_is_directory=True)
 def probe(path,offset=0,inject_mount=False,mounted_path=None,allowed=None):
  payload=base64.b64encode(json.dumps(dict(Mode='metadata',Path=str(path),Scan=True,Offset=offset,AllowedRoots=allowed or [str(root)])).encode()).decode()
  code=source
  if inject_mount: code=code.replace('def open_physical(',"mounts.add("+repr(str(folder/'0'))+")\n\ndef open_physical(")
  if mounted_path: code=code.replace('def open_physical(',"mounts.add("+repr(str(mounted_path))+")\n\ndef open_physical(")
  output=io.StringIO();sys.argv=['project-files',payload]
  with contextlib.redirect_stdout(output): exec(code,{'__name__':'__main__'})
  return json.loads(output.getvalue())
 before={str(item):item.read_bytes() for item in folder.iterdir() if item.is_file()}
 first=probe(folder);assert first['NextOffset']==128
 second=probe(folder,128);assert second['NextOffset'] is None
 children=first['Nodes'][0]['Children']+second['Nodes'][0]['Children']
 assert len(children)==141
 linked=next(row for row in children if row['Name']=='linked');assert linked['Measurement']==3
 assert probe(root/'redirect'/'0')['Nodes'][0]['Measurement']==3
 assert probe(folder/'missing')['Nodes'][0]['Measurement']==4
 mounted=probe(folder,inject_mount=True)['Nodes'][0]['Children']
 assert next(row for row in mounted if row['Name']=='0')['Measurement']==3
 assert before=={str(item):item.read_bytes() for item in folder.iterdir() if item.is_file()}
 nested=folder/'nested';nested.mkdir();(nested/'file').write_text('inside')
 assert probe(nested/'file',mounted_path=nested)['Nodes'][0]['Measurement']==3
 assert probe(nested/'file',mounted_path=nested,allowed=[str(nested)])['Nodes'][0]['Bytes']==6
 print('metadata read-only, links, mount boundaries and pagination verified')
""";
        using var process = Process.Start(new ProcessStartInfo("wsl.exe", "-d Ubuntu --exec python3 -")
        { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error + await output);
    }

    [Fact]
    public async Task TimerRulesUseSeparateConfirmedRootsAndActualCalendars()
    {
        const string data = """
        [{"Unit":"ci.timer","Retention":"72h","Calendar":"*-*-* 06:00:00 UTC","Next":"Fri 2026-12-11 06:00:00 UTC","Active":true,
          "Root":null,"RootId":"ci","Policy":"continuation:\n  managed_state_roots:\n    ci: /ci-data\n    other: /other-data\n"},
         {"Unit":"ssh.timer","Retention":"5 дн.","Calendar":"*-*-* 18:00:00 Europe/Moscow","Next":"Thu 2026-12-10 18:00:00 MSK","Active":true,
          "Root":"/custom/state/direct","RootId":null,"Policy":null}]
        """;
        var ssh = new FakeSsh((_, _) => Task.FromResult(new ServerCommandResult(0, data, "")));
        var text = await ServerProjectFilesTimers.ReadAsync(ssh, Profile, TimeSpan.FromSeconds(1), default);
        Assert.Contains("72h", text);
        Assert.Contains("5 дн.", text);
        Assert.Contains("06:00:00 UTC", text);
        Assert.Contains("18:00:00 Europe/Moscow", text);
        Assert.Contains("/ci-data", text);
        Assert.Contains("/custom/state/direct", text);
        Assert.DoesNotContain("/other-data", text);
    }

    [Fact]
    public void SharedAndUntaggedImagesSurviveMissingConfigAndMalformedNeighbor()
    {
        const string data = """
        [{"Id":"sha256:shared","RepoTags":["sonarsource/sonar-scanner-cli:latest"],"Config":null,"Size":50},
         {"unexpected":true},
         {"Id":"sha256:untagged","RepoTags":null,"Config":null,"Size":100}]
        """;
        var known = new Dictionary<string, IReadOnlyList<ProjectImageBinding>>
        { ["current"] = [new("sha256:untagged", "sha256:untagged", false)] };
        var nodes = ProjectFilesImages.Read(data, "current", known, new Dictionary<string,string>(), ["sha256:shared"]);
        Assert.Equal(2, nodes.Count);
        Assert.Contains(nodes, node => node.Owner is null && node.Path == "sonarsource/sonar-scanner-cli:latest");
        Assert.Contains(nodes, node => node.IsUntaggedImage && node.CopyValue == "sha256:untagged");
    }

    [Fact]
    public async Task CompletedMetadataPackageSurvivesLaterFailureAndIsCountedOnce()
    {
        var measured = new ProjectFileNode("v8-ci", "/opt/bin/v8-ci", ProjectFileKind.File)
        { Bytes = 345, Measurement = ProjectFileMeasurement.Complete, Modified = DateTimeOffset.UnixEpoch };
        var ssh = new FakeSsh((command, _) =>
        {
            if (!command.Contains("project-files-read")) throw new IOException();
            var encoded = command.Split('\n')[1].Split(' ').Last().Trim('\'');
            using var payload = JsonDocument.Parse(Convert.FromBase64String(encoded));
            var data = payload.RootElement;
            return Task.FromResult(data.GetProperty("Mode").GetString() == "discover"
                ? new ServerCommandResult(0, "{\"Nodes\":[],\"NextOffset\":null}", "")
                : data.GetProperty("Path").GetString() == measured.Path
                ? new ServerCommandResult(0, JsonSerializer.Serialize(new { Nodes = new[] { measured }, NextOffset = (int?)null }), "")
                : throw new IOException());
        });
        ProjectFilesSnapshot? last = null;
        await foreach (var snapshot in new ServerProjectFiles(Profile, Project, ssh).ReadAsync(default)) last = snapshot;
        var actual = Assert.Single(Flatten(last!.Roots), node => node.Path == measured.Path);
        Assert.Equal(345, actual.Bytes);
        Assert.Equal(measured.Modified, actual.Modified);
        var tree = ProjectFilesTree.Build(last, false);
        Assert.Equal(345, tree.TotalBytes);
        Assert.Equal(ProjectFileMeasurement.Partial, tree.Measurement);
    }

    [Fact]
    public async Task FailedNextMetadataPagePreservesKnownFilesAndIncompleteSize()
    {
        const string path = "/srv/v8-ci/inputs/software";
        var nextPageRequested = false;
        var ssh = new FakeSsh((command, _) =>
        {
            if (!command.Contains("project-files-read")) throw new IOException();
            var encoded = command.Split('\n')[1].Split(' ').Last().Trim('\'');
            using var payload = JsonDocument.Parse(Convert.FromBase64String(encoded));
            var data = payload.RootElement;
            if (data.GetProperty("Mode").GetString() == "discover")
                return Task.FromResult(new ServerCommandResult(0, "{\"Nodes\":[],\"NextOffset\":null}", ""));
            var requestedPath = data.GetProperty("Path").GetString()!;
            var paged = requestedPath == path && data.GetProperty("Scan").GetBoolean();
            if (paged && data.GetProperty("Offset").GetInt32() > 0)
            {
                nextPageRequested = true;
                throw new IOException("SSH connection lost on next page");
            }
            var node = new ProjectFileNode(requestedPath.Split('/').Last(), requestedPath, ProjectFileKind.Directory)
            { Measurement = ProjectFileMeasurement.Complete };
            if (paged) node = node with
            {
                Children = [new("known.run", path + "/known.run", ProjectFileKind.File)
                { Bytes = 200, Measurement = ProjectFileMeasurement.Complete }]
            };
            return Task.FromResult(new ServerCommandResult(0,
                JsonSerializer.Serialize(new { Nodes = new[] { node }, NextOffset = paged ? (int?)128 : null }), ""));
        });
        ProjectFilesSnapshot? last = null;
        await foreach (var snapshot in new ServerProjectFiles(Profile, Project, ssh).ReadAsync(default)) last = snapshot;

        Assert.True(nextPageRequested);
        var directory = Assert.Single(Flatten(last!.Roots), node => node.Path == path);
        Assert.Contains(directory.Children, node => node.Path == path + "/known.run" && node.Bytes == 200);
        var tree = ProjectFilesTree.Build(last, false);
        var measured = Assert.Single(Flatten(tree.Roots), node => node.Path == path);
        Assert.Equal(200, measured.Bytes);
        Assert.Equal(ProjectFileMeasurement.Partial, measured.Measurement);
        Assert.False(directory.ChildrenComplete);
        Assert.Equal(200, tree.TotalBytes);
        Assert.Equal(ProjectFileMeasurement.Partial, tree.Measurement);
    }

    [Fact]
    public async Task MetadataOnlyVisitIsUpgradedToSoftwareTraversal()
    {
        var requests=new List<(string Path,bool Scan)>();
        var platform="/srv/v8-ci/inputs/software/platform";
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read\n",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var value=json.RootElement;
            if(value.GetProperty("Mode").GetString()=="discover")return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            var path=value.GetProperty("Path").GetString()!;
            var scan=value.GetProperty("Scan").GetBoolean();requests.Add((path,scan));
            var node=new ProjectFileNode(path.Split('/').Last(),path,ProjectFileKind.Directory){Measurement=ProjectFileMeasurement.Complete};
            if(path=="/srv/v8-ci/inputs/software")node=node with{Children=[new("platform",platform,ProjectFileKind.Directory){Measurement=ProjectFileMeasurement.Complete}]};
            if(path==platform&&scan)node=node with{Children=[new("platform.run",platform+"/platform.run",ProjectFileKind.File){Bytes=12345,Measurement=ProjectFileMeasurement.Complete}]};
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{Nodes=new[]{node},NextOffset=(int?)null}),""));
        });
        ProjectFilesSnapshot? last=null;
        await foreach(var snapshot in new ServerProjectFiles(Profile,Project,ssh).ReadAsync(default))last=snapshot;
        Assert.Contains((platform,true),requests);
        Assert.Contains(Flatten(last!.Roots),node=>node.Path==platform+"/platform.run"&&node.Bytes==12345);
    }

    [Fact]
    public async Task DirectDiscoveryUsesRepositoryProjectIdentityAndNotConfigurationPath()
    {
        var repository="C:\\repo";
        var projectId=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(repository.ToUpperInvariant())));
        JsonElement discovery=default;
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read\n",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            if(json.RootElement.GetProperty("Mode").GetString()=="discover")discovery=json.RootElement.Clone();
            return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
        });
        await foreach(var unused in new ServerProjectFiles(Profile,new(projectId,"C:\\external\\v8ci.yaml"),ssh).ReadAsync(default)){}
        var known=discovery.GetProperty("Projects")[0];
        Assert.Equal(projectId,known.GetProperty("ProjectId").GetString());
        Assert.Equal("/custom/state/direct/"+projectId,known.GetProperty("LegacyDirect").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryFollowsEmptyPageAndKeepsFoundProjectsIfNextPageFails(bool interrupted)
    {
        const string direct = "/custom/state/direct";
        var firstPath = direct + "/first";
        var lastPath = direct + "/last";
        var offsets = new List<int>();
        var ssh = new FakeSsh((command, _) =>
        {
            if (!command.StartsWith("# v8-ci-project-files-read\n", StringComparison.Ordinal)) throw new IOException();
            using var json = JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var request = json.RootElement;
            var offset = request.GetProperty("Offset").GetInt32();
            ProjectFileNode Directory(string path) => new(path.Split('/').Last(), path, ProjectFileKind.Directory)
                { Owner = Project.ProjectId, Measurement = ProjectFileMeasurement.Complete, Bytes = 20 };
            if (request.GetProperty("Mode").GetString() == "discover")
            {
                offsets.Add(offset);
                if (offset == 256 && interrupted) throw new IOException();
                ProjectFileNode[] nodes = offset switch { 0 => [Directory(firstPath)], 256 => [Directory(lastPath)], _ => [] };
                return Reply(nodes, offset < 256 ? offset + 128 : null);
            }
            var path = request.GetProperty("Path").GetString()!;
            return Reply([Directory(path)], null);
        });
        static Task<ServerCommandResult> Reply(ProjectFileNode[] nodes, int? next) => Task.FromResult(
            new ServerCommandResult(0, JsonSerializer.Serialize(new { Nodes = nodes, NextOffset = next }), ""));

        var source = new ServerProjectFiles(Profile, Project, ssh);
        var result = source.KnownPaths();
        await foreach (var snapshot in source.ReadAsync(default)) result = snapshot;
        AssertDiscovery(result);
        offsets.Clear();
        var directory = Assert.Single(Flatten(result.Roots), node => node.Path == direct);
        AssertDiscovery(await source.RefreshDirectoryAsync(result, directory, default));

        void AssertDiscovery(ProjectFilesSnapshot snapshot)
        {
            Assert.Equal(new[] { 0, 128, 256 }, offsets);
            var branch = Assert.Single(Flatten(ProjectFilesTree.Build(snapshot, false).Roots), node => node.Path == direct);
            Assert.Equal(interrupted ? 20 : 40, branch.Bytes);
            Assert.Equal(interrupted ? ProjectFileMeasurement.Partial : ProjectFileMeasurement.Complete, branch.Measurement);
            Assert.Contains(branch.Children, node => node.Path == firstPath);
            Assert.Equal(!interrupted, branch.Children.Any(node => node.Path == lastPath));
        }
    }

    [Fact]
    public void DifferentConfigurationsOfSameRepositoryHaveSameProjectOwnership()
    {
        var alternate=new LocalProjectKey(Project.ProjectId,"C:\\configs\\alternate.yaml");
        var alternateKey=ServerProjectProfiles.Key(alternate);
        var binding=new System.Text.Json.Nodes.JsonObject
        {
            [nameof(ServerProfile.ImageInputs)]=JsonSerializer.SerializeToNode(new RemoteImageInputs
            { Base=new("base.dt","/srv/v8-ci/inputs/alternate/base.dt") })
        };
        var profile=Profile with { ProjectBindings=new(){[alternateKey]=binding} };
        var source=new ServerProjectFiles(profile,Project,new FakeSsh((_,_)=>throw new IOException()));
        var snapshot=source.KnownPaths();
        var currentView=ProjectFilesTree.Build(snapshot,false);
        Assert.Contains(Flatten(currentView.Roots),node=>node.Path=="/srv/v8-ci/inputs/alternate/base.dt"&&!node.IsOtherProject);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task ActualTimerScriptAcceptsInstalledMultiRootOneshotWithoutExecutingIt()
    {
        var source=V8Ci.Gui.Docker.DockerRecipeTemplate.Render("project-files-timers.py",new Dictionary<string,string>(),false);
        var harness="source="+JsonSerializer.Serialize(source)+"\n"+"""
import base64,contextlib,io,json,pathlib,subprocess,sys,tempfile,types
with tempfile.TemporaryDirectory() as temp:
 policy=pathlib.Path(temp)/'policy.yaml';policy.write_text('continuation:\n  managed_state_roots:\n    first: /data/first\n    second: /data/second\n')
 service='[Service]\nType=oneshot\n'+''.join('ExecStart="/usr/local/bin/v8-ci" "--policy" "'+str(policy)+'" "clean" "--older-than" "72h" "--root-id" "'+name+'"\n' for name in ['first','second'])
 calls=[]
 def run(args,**kwargs):
  calls.append(args)
  assert args[0] in ['systemctl','timedatectl'],args
  if args[0]=='timedatectl': output='Europe/Moscow'
  elif 'list-unit-files' in args: output='v8-ci-clean.timer enabled enabled'
  elif '--property=Triggers' in args: output='v8-ci-clean.service'
  elif 'is-enabled' in args: output='enabled'
  elif 'is-active' in args: output='active'
  elif '--property=NextElapseUSecRealtime' in args: output='Fri 2026-12-11 06:00:00 MSK'
  elif 'cat' in args: output=service if args[2].endswith('.service') else '[Timer]\nOnCalendar=*-*-* 06,18:00:00 Europe/Moscow\n'
  else: raise AssertionError(args)
  return types.SimpleNamespace(returncode=0,stdout=output,stderr='')
 subprocess.run=run
 payload=dict(BinaryPath='/usr/local/bin/v8-ci',PolicyPath=str(policy),StateRoot='/srv/v8-ci',Sweep='unused')
 sys.argv=['probe',base64.b64encode(json.dumps(payload).encode()).decode()]
 output=io.StringIO()
 with contextlib.redirect_stdout(output):exec(source,{'__name__':'__main__'})
 rows=json.loads(output.getvalue())
 assert len(rows)==2,rows
 assert {row['RootId'] for row in rows}=={'first','second'}
 assert all(row['Calendar']=='*-*-* 06,18:00:00 Europe/Moscow' and row['Retention']=='72h' for row in rows)
 active_run=run
 def disabled_timer(args,**kwargs):
  if 'is-enabled' in args: return types.SimpleNamespace(returncode=1,stdout='disabled',stderr='')
  if '--property=NextElapseUSecRealtime' in args: return types.SimpleNamespace(returncode=0,stdout='n/a',stderr='')
  return active_run(args,**kwargs)
 subprocess.run=disabled_timer
 payload['Strict']=True
 sys.argv=['probe',base64.b64encode(json.dumps(payload).encode()).decode()]
 output=io.StringIO()
 with contextlib.redirect_stdout(output):exec(source,{'__name__':'__main__'})
 report=json.loads(output.getvalue())
 assert not report['Errors'],report
 assert len(report['Timers'])==2,report
 assert all(not row['Active'] and row['Service']=='v8-ci-clean.service' for row in report['Timers'])
 assert len({row['Evidence'] for row in report['Timers']})==1
 assert len(report['Timers'][0]['Evidence'])==64
 service+='ExecStart=/usr/bin/true\n'
 output=io.StringIO()
 with contextlib.redirect_stdout(output):exec(source,{'__name__':'__main__'})
 report=json.loads(output.getvalue())
 assert report['Errors'] and not report['Timers'],report
 print('multi-root timer inspected without running cleanup')
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","-d Ubuntu --exec python3 -")
        {RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode==0,await error+await output);
    }

    [Fact]
    public async Task ExternalManagedRootKeepsDescendantsInsideItsProjectBranch()
    {
        const string url="https://git.example/team/repo";
        var ciPath="/external/ci/"+Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)));
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var data=json.RootElement;var mode=data.GetProperty("Mode").GetString();
            if(mode=="policy")return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize("continuation:\n  managed_state_roots:\n    primary: /external/ci\n"),""));
            if(mode=="discover")return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            var path=data.GetProperty("Path").GetString()!;
            if(path!=ciPath)throw new IOException();
            var node=new ProjectFileNode("repo",path,ProjectFileKind.Directory){Measurement=ProjectFileMeasurement.Complete,
                Children=[new("artifact",path+"/artifact",ProjectFileKind.File){Bytes=250,Measurement=ProjectFileMeasurement.Complete}]};
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{Nodes=new[]{node},NextOffset=(int?)null}),""));
        });
        ProjectFilesSnapshot? last=null;
        await foreach(var snapshot in new ServerProjectFiles(Profile with{ProjectUrl=url},Project,ssh).ReadAsync(default))last=snapshot;
        var branch=Assert.Single(Flatten(last!.Roots),node=>node.Path=="/external/ci");
        var project=Assert.Single(branch.Children,node=>node.Path==ciPath);
        Assert.Contains(project.Children,node=>node.Path==ciPath+"/artifact");
        Assert.DoesNotContain(branch.Children,node=>node.Path==ciPath+"/artifact");
        Assert.Equal(250,Assert.Single(Flatten(ProjectFilesTree.Build(last,false).Roots),node=>node.Path=="/external/ci").Bytes);
        Assert.Equal(ProjectFileKind.Images, last.Roots.Last().Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalArtifactOrOldDirectSelectionDoesNotProveRemoteEngineOwnership(bool direct)
    {
        var id="sha256:"+new string('a',64);const string reference="public/image:tag";
        var artifact=new LocalServerImageArtifact(Guid.NewGuid(),new(new("desktop-linux","local-endpoint","fingerprint"),"local-engine","1"),
            new(reference,id,100,"desktop-linux","local-endpoint","fingerprint"),new(),"fingerprint");
        var profile=Profile with {LastLocalImage=direct?null:artifact,DirectImages=direct?new(){[ServerProjectProfiles.Key(Project)]=new(reference,id)}:[]};
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.Contains("docker-inspect"))throw new IOException();
            using var payload=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var list=payload.RootElement.GetProperty("Mode").GetString()=="list";
            var rows=list?Array.Empty<object>():new object[]{new{Id=id,RepoTags=new[]{reference},Size=100}};
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{EngineId="remote-engine",Ids=new[]{id},SharedIds=Array.Empty<string>(),Images=rows,Partial=false}),""));
        });
        ProjectFilesSnapshot? last=null;
        await foreach(var snapshot in new ServerProjectFiles(profile,Project,ssh).ReadAsync(default))last=snapshot;
        Assert.DoesNotContain(Flatten(last!.Roots),node=>node.Kind==ProjectFileKind.Image&&node.Path==reference);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task RemoteDockerProbeProjectsMetadataBeforeCrossingSsh()
    {
        var source=V8Ci.Gui.Docker.DockerRecipeTemplate.Render("project-files-images.py",new Dictionary<string,string>(),false);
        var harness="source="+JsonSerializer.Serialize(source)+"\n"+"""
import base64,contextlib,io,json,subprocess,sys,types
identity='sha256:'+'a'*64
def run(args,**kwargs):
 if 'info' in args: text='engine'
 else: text=json.dumps([dict(Id=identity,RepoTags=['repo:tag'],RepoDigests=[],Size=100,Created='2026-01-01T00:00:00Z',Metadata={'LastTagTime':'2026-01-02T00:00:00Z'},Config={'Env':['PASSWORD=must-stay-remote'],'Labels':{'v8-ci.project':'known','unrelated.secret':'must-stay-remote'}},History=[{'CreatedBy':'sensitive-command'}])])
 return types.SimpleNamespace(returncode=0,stdout=text,stderr='')
subprocess.run=run
sys.argv=['probe',base64.b64encode(json.dumps(dict(Mode='inspect',Ids=[identity],EngineId='engine',Config=None)).encode()).decode()]
output=io.StringIO()
with contextlib.redirect_stdout(output):exec(source,{'__name__':'__main__'})
text=output.getvalue();rows=json.loads(text)['Images']
assert len(rows)==1 and rows[0]['Size']==100
assert rows[0]['Config']['Labels']['v8-ci.project']=='known'
assert 'must-stay-remote' not in text and 'History' not in text and 'sensitive-command' not in text,text
print('remote metadata projection verified')
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","-d Ubuntu --exec python3 -")
        {RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);process.StandardInput.Close();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode==0,await error+await output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedTimerMarksOnlyRunsOlderThanItsActualRetention(bool old)
    {
        var path="/custom/state/direct/project/run";
        var timestamp=DateTimeOffset.UtcNow.AddDays(old?-10:-1);
        var run=new ProjectFileNode("run",path,ProjectFileKind.Directory){Owner=Project.ProjectId,Bytes=0,
            Measurement=ProjectFileMeasurement.Complete,RetentionRoot="/custom/state/direct",RetentionTimestamp=timestamp};
        var eligible = true;
        var ssh=new FakeSsh((command,_)=>
        {
            if(command.Contains("project-files-timers"))return Task.FromResult(new ServerCommandResult(0,
                "[{\"Unit\":\"direct.timer\",\"Retention\":\"3 дн.\",\"Calendar\":\"*-*-* 06:00:00 UTC\",\"Next\":\"2026-12-11 06:00:00 UTC\",\"Active\":true,\"Root\":\"/custom/state/direct\"}]",""));
            if(!command.StartsWith("# v8-ci-project-files-read\n",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var mode=json.RootElement.GetProperty("Mode").GetString();
            if(mode=="discover"||json.RootElement.GetProperty("Path").GetString()==path)
                return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new
                {
                    Nodes = new[] { eligible ? run : run with { RetentionRoot = null, RetentionTimestamp = null } },
                    NextOffset = (int?)null
                }),""));
            throw new IOException();
        });
        ProjectFilesSnapshot? last=null;
        var source = new ServerProjectFiles(Profile, Project, ssh);
        await foreach(var snapshot in source.ReadAsync(default))last=snapshot;
        var initial = Assert.Single(Flatten(last!.Roots), node => node.Path == path);
        Assert.Equal(old ? ProjectFileCleanup.Directory : ProjectFileCleanup.None, initial.Cleanup);

        eligible = false;
        var refreshed = await source.RefreshDirectoryAsync(last, initial, default);
        var updated = Assert.Single(Flatten(refreshed.Roots), node => node.Path == path);
        Assert.Equal(ProjectFileMeasurement.Complete, updated.Measurement);
        Assert.Equal(ProjectFileCleanup.None, updated.Cleanup);
        Assert.Empty(updated.CleanupRule);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task ActualRetentionProbeRejectsNestedLookalikeAndValidatesSubmission()
    {
        var source=V8Ci.Gui.Docker.DockerRecipeTemplate.Render("project-files.py",new Dictionary<string,string>(),false);
        var harness="source="+JsonSerializer.Serialize(source)+"\n"+"""
import base64,contextlib,fcntl,hashlib,io,json,pathlib,sys,tempfile,uuid
with tempfile.TemporaryDirectory() as temp:
 root=pathlib.Path(temp);owner=hashlib.sha256(b'C:\\REPO').hexdigest();project=root/'direct'/owner
 run=project/'2020-01-01_06-00-00';(run/'workspace').mkdir(parents=True)
 config=run/'workspace/v8ci.yaml';config.write_text('version: 2');policy=run/'policy.json';policy.write_text('{}')
 data=dict(Version=1,Id=str(uuid.uuid4()),Root=str(run),SubmittedUnixMs=0,ConfigurationPath=str(config),PolicyPath=str(policy))
 (run/'submission.json').write_text(json.dumps(data));(run/'exit.txt').write_text('0')
 def probe(path):
  payload=dict(Mode='metadata',Path=str(path),Scan=False,Offset=0,State=str(root),ExpectedOwner=owner,CiProjects=[],ManagedRoots=[],AllowedRoots=[str(root)])
  sys.argv=['probe',base64.b64encode(json.dumps(payload).encode()).decode()];output=io.StringIO()
  with contextlib.redirect_stdout(output):exec(source,{'__name__':'__main__'})
  return json.loads(output.getvalue())['Nodes'][0]
 assert probe(run).get('RetentionRoot')==str(root/'direct')
 with open(run/'worker.lock','w') as worker:
  fcntl.flock(worker,fcntl.LOCK_EX|fcntl.LOCK_NB)
  assert probe(run).get('RetentionRoot') is None
 lookalike=run/'nested';lookalike.mkdir();(lookalike/'exit.txt').write_text('0')
 (lookalike/'submission.json').write_text(json.dumps(dict(Version=1,Root=str(lookalike))))
 assert probe(lookalike).get('RetentionRoot') is None
 data['Id']='invalid';(run/'submission.json').write_text(json.dumps(data))
 assert probe(run).get('RetentionRoot') is None
 print('retention eligibility verified')
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","-d Ubuntu --exec python3 -")
        {RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);process.StandardInput.Close();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode==0,await error+await output);
    }

    [Fact]
    public async Task MetadataPacketPublishesItsChildrenTogether()
    {
        var path="/srv/v8-ci/inputs/software";
        var children=Enumerable.Range(0,128).Select(index=>new ProjectFileNode("batch-"+index,path+"/batch-"+index,ProjectFileKind.File)
            {Bytes=1,Measurement=ProjectFileMeasurement.Complete}).ToArray();
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read\n",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            if(json.RootElement.GetProperty("Mode").GetString()=="discover")return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            if(json.RootElement.GetProperty("Path").GetString()!=path)throw new IOException();
            var node=new ProjectFileNode("software",path,ProjectFileKind.Directory){Children=children,Measurement=ProjectFileMeasurement.Complete};
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{Nodes=new[]{node},NextOffset=(int?)null}),""));
        });
        await foreach(var snapshot in new ServerProjectFiles(Profile,Project,ssh).ReadAsync(default))
        {
            var found=Flatten(snapshot.Roots).Count(node=>node.Name.StartsWith("batch-",StringComparison.Ordinal));
            Assert.True(found is 0 or 128,"One SSH packet was split across "+found+" visible rows");
        }
    }

    [Fact]
    public async Task PolicyDurableLocksIncludeDirectoryContents()
    {
        var scanned=false;
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            var data=json.RootElement;
            if(data.GetProperty("Mode").GetString()=="policy")return Task.FromResult(new ServerCommandResult(0,
                JsonSerializer.Serialize("continuation:\n  managed_state_roots: {primary: /data/ci}\n  durable_lock_root: /data/shared-locks\n"),""));
            if(data.GetProperty("Mode").GetString()=="discover")return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            if(data.GetProperty("Path").GetString()=="/data/shared-locks")scanned=data.GetProperty("Scan").GetBoolean();
            throw new IOException();
        });
        ProjectFilesSnapshot? last=null;
        await foreach(var snapshot in new ServerProjectFiles(Profile,Project,ssh).ReadAsync(default))last=snapshot;
        Assert.Contains(Flatten(last!.Roots),node=>node.Path=="/data/shared-locks"&&node.Description.Contains("Блокировки"));
        Assert.True(scanned);
    }

    [Fact]
    public async Task ConfirmedTimerReturnsItsActualScriptAndServiceStoragePaths()
    {
        const string data="""
        [{"Unit":"ci.timer","Retention":"72h","Calendar":"*-*-* 06:00:00 UTC","Next":"2026-12-11 06:00:00 UTC","Active":true,
          "RootId":"ci","Policy":"continuation:\n  managed_state_roots: {ci: /srv/v8-ci}\n  durable_lock_root: /srv/v8-ci/auto-clean/locks\n"},
         {"Unit":"ssh.timer","Retention":"3 дн.","Calendar":"*-*-* 18:00:00 Europe/Moscow","Next":"2026-12-10 18:00:00 MSK","Active":true,
          "Root":"/srv/v8-ci/direct","ScriptPath":"/etc/v8-ci/direct-clean.py"}]
        """;
        var ssh=new FakeSsh((_,_)=>Task.FromResult(new ServerCommandResult(0,data,"")));
        var status=await ServerProjectFilesTimers.ReadStatusAsync(ssh,new(),TimeSpan.FromSeconds(1),default);
        Assert.Contains(status.ServicePaths,node=>node.Path=="/srv/v8-ci/auto-clean");
        Assert.Contains(status.ServicePaths,node=>node.Path=="/etc/v8-ci/direct-clean.py"&&node.Kind==ProjectFileKind.File);
    }

    [Fact]
    public async Task MissingServerDirectoryKeepsDirectoryKindAndSpecificStatus()
    {
        const string path="/srv/v8-ci/inputs/software/system";
        var ssh=new FakeSsh((command,_)=>
        {
            if(!command.StartsWith("# v8-ci-project-files-read\n",StringComparison.Ordinal))throw new IOException();
            using var json=JsonDocument.Parse(Convert.FromBase64String(command.Split('\n')[1].Split(' ').Last().Trim('\'')));
            if(json.RootElement.GetProperty("Mode").GetString()=="discover")return Task.FromResult(new ServerCommandResult(0,"{\"Nodes\":[],\"NextOffset\":null}",""));
            if(json.RootElement.GetProperty("Path").GetString()!=path)throw new IOException();
            return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new{Nodes=new[]{new ProjectFileNode("system",path,ProjectFileKind.File)
                {Measurement=ProjectFileMeasurement.Missing}},NextOffset=(int?)null}),""));
        });
        ProjectFilesSnapshot? last=null;
        await foreach(var snapshot in new ServerProjectFiles(Profile,Project,ssh).ReadAsync(default))last=snapshot;
        var node=Assert.Single(Flatten(last!.Roots),node=>node.Path==path);
        Assert.Equal(ProjectFileKind.Directory,node.Kind);
        Assert.Equal("Каталог отсутствует",node.SizeText);
    }

    private static IEnumerable<ProjectFileNode> Flatten(IEnumerable<ProjectFileNode> roots) =>
        roots.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));

    private sealed class FakeSsh(Func<string, CancellationToken, Task<ServerCommandResult>> run) : IServerSsh
    {
        public List<string> Commands { get; } = [];
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        { Commands.Add(command); return run(command, ct); }
        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new InvalidOperationException("Read-only");
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new InvalidOperationException("Metadata only");
    }
}
