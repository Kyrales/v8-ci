using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class SelectedImageDeletionTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("selected-delete-").FullName;
    [Theory]
    [InlineData("")]
    [InlineData("GitLab")]
    [InlineData("GitFlic")]
    public void CurrentRemoteImageOffersDelete(string provider)
    {
        Sta.Run(()=>
        {
            var image=new ServerImage("local/project:current","sha256:"+new string('a',64),[],true);
            var row=new ServersView().ImageRow(new(){CiProvider=provider,WorkingImage=image.Reference},image,()=>Task.CompletedTask,()=>Task.CompletedTask);
            Assert.True(Walk(row).OfType<Button>().Single(button=>Equals(button.Content,"Удалить")).IsEnabled);
        });
    }
    [Theory]
    [InlineData("success")]
    [InlineData("stale")]
    [InlineData("delete-failure")]
    [InlineData("container")]
    public async Task RemovingSelectedLocalTagClearsMatchingProjectsOnlyAfterDockerSuccess(string scenario)
    {
        var fail=scenario!="success";
        const string reference="local/project:current",endpoint="npipe:////./pipe/dockerDesktopLinuxEngine";
        var id="sha256:"+new string('a',64);
        var state=Path.Combine(root,"docker.json");
        await File.WriteAllTextAsync(state,new JsonObject{["components"]=true,["context"]="desktop-linux",["endpoint"]=endpoint,
            ["targetReference"]=reference,["candidateId"]=id,["scenario"]=scenario,["imageContainer"]=scenario=="container",["images"]=new JsonArray(
                new JsonObject{["reference"]=reference,["id"]=id,["size"]=1L,["labels"]=new JsonObject()})}.ToJsonString());
        var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
        var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var project=ProjectCatalog.Resolve(root);var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],root,probe,[],[]);
        using var operations=new OperationRegistry(Path.Combine(root,"operations"));
        var desktop=await new LocalDesktop(executable,operations,probe).ProbeAsync(owner,default);
        var store=new LocalImageSettingsStore(Path.Combine(root,"preferences"));
        var key=new LocalProjectKey(project.Id,Path.Combine(root,"v8ci.yaml"));var other=key with{ProjectId="other"};var alias=key with{ProjectId="alias"};
        var image=new DockerImage(reference,id,1,"desktop-linux",endpoint,desktop.Identity.Fingerprint);
        await store.SaveAsync(key,new(new(),[]){WorkingImage=new(null,image,desktop.EngineId)},default);
        await store.SaveAsync(other,new(new(),[new("profile",image,desktop.EngineId)]),default);
        await store.SaveAsync(alias,new(new(),[]){WorkingImage=new(null,image with{Reference="local/project:alias"},desktop.EngineId)},default);
        var stale=store.Read(other)!;
        if(fail)
        {
            await Assert.ThrowsAsync<IOException>(()=>new LocalImageCatalog(executable,operations,store,probe).RemoveAsync(owner,desktop,reference,scenario=="stale"?"sha256:"+new string('b',64):id,default));
        }
        else await new LocalImageCatalog(executable,operations,store,probe).RemoveAsync(owner,desktop,reference,id,default);
        if(!fail)await Assert.ThrowsAsync<IOException>(()=>store.SaveAsync(other,stale,default));
        Assert.Equal(fail,store.Read(key)!.WorkingImage is not null);
        Assert.Equal(fail,store.Read(other)!.WorkingImage is not null);
        Assert.Equal(fail?1:0,store.Read(other)!.Bindings.Count);
        Assert.NotNull(store.Read(alias)!.WorkingImage);
        Assert.Equal(fail?1:0,JsonNode.Parse(await File.ReadAllTextAsync(state))!["images"]!.AsArray().Count);
        Assert.Empty(operations.Active);
    }
    [Fact]
    public async Task DeletingWorkingImageDoesNotSelectUnrelatedLegacyBinding()
    {
        var key=new LocalProjectKey("project",Path.Combine(root,"v8ci.yaml"));
        var desktop=new LocalDesktopInfo(new("desktop-linux","endpoint","fingerprint"),"engine","version");
        var selected=new DockerImage("local/project:selected","sha256:"+new string('a',64),1,"desktop-linux","endpoint","fingerprint");
        var legacy=selected with{Reference="local/project:legacy",Id="sha256:"+new string('b',64)};
        var store=new LocalImageSettingsStore(root);
        await store.SaveAsync(key,new(new(),[new("legacy",legacy,"engine")]){WorkingImage=new(null,selected,"engine")},default);
        await store.ClearDeletedImageAsync(desktop,selected,default);
        var refreshed=new LocalImageSettingsStore(root);
        var saved=refreshed.Read(key)!;
        Assert.Null(saved.WorkingImage);
        Assert.Equal(legacy,Assert.Single(saved.Bindings).Image);
        await refreshed.SaveAsync(key,saved with{WorkingImage=new(null,legacy,"engine")},default);
        Assert.Equal(legacy,refreshed.Read(key)!.WorkingImage!.Image);
        Assert.False(refreshed.Read(key)!.SuppressLegacySelection);
    }
    [Fact]
    public void RemovingUntaggedImageByIdClearsStaleSelectionsAndApprovalsForThatId()
    {
        var key=new LocalProjectKey("project",Path.Combine(root,"v8ci.yaml"));
        var id="sha256:"+new string('a',64);var image=new ServerImage("local/project:old",id,[],false);
        var profile=ServerRunImages.WithApproval(new(),key,image,true);
        profile=ServerRunImages.WithSelection(profile,key,image.Reference,id);
        var deleted=image with{Reference=id};
        Assert.Single(ServerRunImages.RemovalProjects(profile,deleted));
        var result=ServerRunImages.WithoutDeletedImage(profile,deleted);
        Assert.Null(ServerRunImages.Direct(result,key));
        Assert.Empty(result.ImageApprovals[ServerProjectProfiles.Key(key)]);
    }
    [Theory]
    [InlineData("", "success")]
    [InlineData("GitLab", "success")]
    [InlineData("GitFlic", "success")]
    [InlineData("", "docker-failure")]
    [InlineData("", "container")]
    [InlineData("", "pending")]
    [InlineData("", "rollback")]
    public async Task RemoteHostRemovalCleansDirectSelectionsOnlyOnSuccess(string provider,string scenario)
    {
        var key=new LocalProjectKey("project",Path.Combine(root,"v8ci.yaml"));
        var id="sha256:"+new string('a',64);var image=new ServerImage("local/project:current",id,[],true);
        var profile=ServerRunImages.WithApproval(new(){Host="server"},key,image,true);
        profile=ServerRunImages.WithSelection(profile,key,image.Reference,id) with{CiProvider=provider,WorkingImage=image.Reference};
        if(scenario=="pending")profile=profile with{ImageOperationId=Guid.NewGuid()};
        if(scenario=="rollback")profile=profile with{RollbackImage=image.Reference};
        var store=new ServerProfileStore(root);store.Save([profile]);
        var ssh=new RemovalSsh(image,scenario);
        async Task Remove()
        {
            await ServerRunImages.RemoveAsync(profile,image,ssh,default);
            store.UpdateConnected(profile,key,current=>ServerRunImages.WithoutDeletedImage(current,image));
        }
        if(scenario=="success")await Remove();else await Assert.ThrowsAnyAsync<Exception>(Remove);
        var saved=Assert.Single(store.Load());
        Assert.Equal(scenario!="success",ServerRunImages.Direct(saved,key) is not null);
        Assert.Equal(scenario=="success"?0:1,saved.ImageApprovals[ServerProjectProfiles.Key(key)].Length);
        Assert.Equal(image.Reference,saved.WorkingImage); // External CI selection remains untouched.
        Assert.Equal(scenario is "success" or "docker-failure",ssh.Commands.Any(command=>command.Contains(" image rm ")));
        Assert.DoesNotContain(ssh.Commands,command=>command.Contains("--force")||command.Contains("manifest")||command.Contains("curl"));
    }
    private sealed class RemovalSsh(ServerImage image,string scenario):IServerSsh
    {
        public List<string> Commands {get;}=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Commands.Add(command);
            var output=command.Contains("'{{.Id}}'")?image.Id:
                command.Contains("image inspect")?System.Text.Json.JsonSerializer.Serialize(new{Id=image.Id,RepoDigests=Array.Empty<string>()}):
                command.Contains("ps -aq")&&scenario=="container"?"fixture-container":
                command.Contains("container inspect")?image.Id:"";
            return Task.FromResult(new ServerCommandResult(command.Contains(" image rm ")&&scenario=="docker-failure"?1:0,output,""));
        }
        public Task UploadAsync(Stream source,string path,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string path,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    private static IEnumerable<DependencyObject> Walk(DependencyObject node)
    {yield return node;for(var i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)foreach(var child in Walk(VisualTreeHelper.GetChild(node,i)))yield return child;}
    public void Dispose()=>Directory.Delete(root,true);
}

