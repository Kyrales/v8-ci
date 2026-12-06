using System.IO;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;
using System.Windows.Controls;
namespace V8Ci.Gui.Tests;
public sealed class ServerRunImagesTests
{
    [Fact]
    public void CheckedImagesSurviveSelectionChangesAndAreScopedToExactImageAndEndpoint()
    {
        var key = new LocalProjectKey("project", Path.Combine(Path.GetTempPath(), "v8ci-test.yaml"));
        var first = new ServerImage("local/project:one", "sha256:" + new string('a', 64), [], false);
        var second = new ServerImage("local/project:two", "sha256:" + new string('b', 64), [], false);
        var profile = new ServerProfile { Host = "server", HostKeyFingerprint = "original" };
        profile = ServerRunImages.WithApproval(profile, key, first, false);
        profile = ServerRunImages.WithApproval(profile, key, second, true);
        profile = ServerRunImages.WithSelection(profile, key, second.Reference, second.Id);

        Assert.True(ServerRunImages.IsApproved(profile, key, first, false));
        Assert.True(ServerRunImages.IsApproved(profile, key, second, true));
        Assert.False(ServerRunImages.IsApproved(profile, key, first, true));
        Assert.False(ServerRunImages.IsApproved(profile, key, first with { Id = second.Id }, false));
        Assert.False(ServerRunImages.IsApproved(profile with { HostKeyFingerprint = "changed" }, key, first, false));
        Assert.False(ServerRunImages.IsApproved(profile, key with { ProjectId = "other" }, first, false));
    }

    [Fact]
    public void SavingStaleServerFormKeepsNewApprovalsSelectionsAndBinaryPath()
    {
        using var directory = new TestStoreDirectory();
        var key = new LocalProjectKey("project", Path.Combine(directory.Path, "v8ci.yaml"));
        var image = new ServerImage("ci:old", "sha256:" + new string('a', 64), [], false);
        var server = new ServerProfile { Host = "server" };
        var store = new ServerProfileStore(directory.Path);
        store.Save([server]);
        var stale = Assert.Single(store.Load(key));
        store.UpdateConnected(stale, key, current => ServerRunImages.WithSelection(
            ServerRunImages.WithApproval(current, key, image, true), key, image.Reference, image.Id)
            with { LocalBinaryPath = @"C:\linux\v8-ci" });
        store.SaveOne(new ServerProfile { Host = "another" });
        store.SaveOne(stale with { Name = "Renamed" });

        Assert.Equal(2, store.Load().Count);
        var saved = store.Load(key).Single(item => item.Id == server.Id);
        Assert.Equal(@"C:\linux\v8-ci", saved.LocalBinaryPath);
        Assert.Equal(new ServerRunImage(image.Reference, image.Id), ServerRunImages.Direct(saved, key));
        Assert.True(ServerRunImages.IsApproved(saved, key, image, true));
    }

    private sealed class TestStoreDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
    [Fact] public void DirectSelectionIsScopedAndSurvivesProviderToggle()
    {
        var key=new LocalProjectKey("project",Path.Combine(Path.GetTempPath(),"v8ci-test.yaml"));
        var profile=ServerRunImages.WithSelection(new ServerProfile(),key,"local/project:one");
        Assert.Equal("local/project:one",ServerRunImages.Get(profile,key));
        Assert.Null(ServerRunImages.Get(profile,key with{ProjectId="other"}));
        Assert.Equal("registry/project:ci",ServerRunImages.Get(profile with{CiProvider="GitLab",WorkingImage="registry/project:ci"},key));
        Assert.Null(ServerRunImages.Get(profile with{CiProvider="GitLab",WorkingImage=null},key));
        Assert.Equal("local/project:one",ServerRunImages.Get(profile with{CiProvider=""},key));
    }
    [Fact] public void ProviderlessImageOffersSelectionWithoutPublishedDigest()
    {
        Sta.Run(()=>{
            var row=new ServersView().ImageRow(new ServerProfile(),new("local/project:one","sha256:"+new string('a',64),[],true),()=>Task.CompletedTask,()=>Task.CompletedTask);
            Assert.True(Walk(row).OfType<Button>().Single(b=>Equals(b.Content,"Использовать для CI")).IsEnabled);
        });
    }
    [Fact] public void SavedSelectionRoundTripsAndProtectsAliasesInOtherProjects()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var key=new LocalProjectKey("project",Path.Combine(root,"v8ci.yaml"));var id="sha256:"+new string('a',64);
            var profile=ServerRunImages.WithSelection(new(),key,"local/project:one",id);
            var store=new ServerProfileStore(root);store.Save([profile]);var loaded=Assert.Single(store.Load());
            Assert.Equal(new ServerRunImage("local/project:one",id),ServerRunImages.Direct(loaded,key));
            Assert.True(ServerRunImages.IsProtected(loaded with{CiProvider="GitLab"},new("another:alias",id,[],true)));
            Assert.Null(ServerRunImages.Direct(loaded,key with{ConfigurationPath=Path.Combine(root,"other.yaml")}));
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact] public void BothLaunchScreensExposeImageControlsAndPicker()
    {
        Sta.Run(()=>
        {
            var direct=new DirectRunsView();var local=new RunView();var provider=new RemoteRunsView();
            Assert.NotNull(direct.FindName("RunImageSummary"));
            Assert.NotNull(provider.FindName("ProviderImageSummary"));
            Assert.IsType<ComboBox>(direct.FindName("Images"));Assert.IsType<ComboBox>(local.FindName("RunImagePicker"));
        });
    }
    [Theory]
    [InlineData(false,false)]
    [InlineData(false,false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(false,false,true,true)]
    public async Task RemoteSelectionSavesOnlyAfterSuccessfulProbeAndTagRecheck(bool incompatible,bool retagged,bool persist=true,bool customDockerConfig=false)
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var shell=new V8Ci.Gui.Shell.ShellViewModel(environmentRoot:Path.Combine(root,"env"));
                try
                {
                    var project=Path.Combine(root,"project");Directory.CreateDirectory(project);
                    await File.WriteAllTextAsync(Path.Combine(project,"v8project.yaml"),"format: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: src}]\n");
                    Assert.True(await shell.SelectProjectAsync(V8Ci.Gui.Projects.ProjectCatalog.Resolve(project),default));
                    var key=LocalProjectKey.From(shell.Documents!);var id="sha256:"+new string('a',64);
                    var profile=ServerRunImages.WithSelection(new(){Host="test",Username="ci",
                        DockerConfigPath=customDockerConfig?"/srv/registry settings":null},key,"local/project:old","sha256:"+new string('b',64));
                    var store=new ServerProfileStore(Path.Combine(root,"servers"));store.Save([profile]);
                    var ssh=new ProbeSsh(id,incompatible,retagged);shell.SetConnectedWorkspace(new(profile,ssh,default));
                    var selection=shell.SelectRemoteImageAsync(new("local/project:new",id,[],true),default,store,persist);
                    if(incompatible)await Assert.ThrowsAsync<InvalidOperationException>(()=>selection);
                    else if(retagged)await Assert.ThrowsAsync<IOException>(()=>selection);
                    else await selection;
                    var saved=ServerRunImages.Direct(Assert.Single(store.Load()),key)!;
                    Assert.Equal(incompatible||retagged||!persist?"local/project:old":"local/project:new",saved.Reference);
                    var docker=ServerRegistry.DockerCommand(profile.DockerConfigPath);
                    Assert.All(ssh.Commands,c=>Assert.StartsWith(docker+" ",c));
                    Assert.Contains(ssh.Commands,c=>c.StartsWith(docker+" rm -f"));
                }
                finally{shell.DisposeOperations();}
            });
        }
        finally{Directory.Delete(root,true);}
    }
    private sealed class ProbeSsh(string id,bool incompatible,bool retagged):IServerSsh
    {
        internal List<string> Commands=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Commands.Add(command);
            var output=command.Contains(" run --rm")?(incompatible?"V8CI_INCOMPATIBLE:runner-missing":"V8CI_COMPATIBLE"):
                command.Contains("'{{.Id}}'")?(retagged?"sha256:"+new string('c',64):id):
                command.Contains(" image inspect")?System.Text.Json.JsonSerializer.Serialize(new{Id=id,Os="linux",Architecture="amd64"}):"";
            return Task.FromResult(new ServerCommandResult(0,output,""));
        }
        public Task UploadAsync(Stream source,string path,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string path,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    private static IEnumerable<System.Windows.DependencyObject> Walk(System.Windows.DependencyObject root)
    {yield return root;for(var i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);i++)foreach(var child in Walk(System.Windows.Media.VisualTreeHelper.GetChild(root,i)))yield return child;}
}
