using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageCatalogTests : IDisposable
{
    [Fact]
    public async Task SelectExistingImageRejectsStaleIdAndAllowsDeletingRollbackImage()
    {
        const string endpoint="npipe:////./pipe/dockerDesktopLinuxEngine";const string reference="local/project:new";
        var id="sha256:"+new string('a',64);var oldId="sha256:"+new string('b',64);
        var state=Path.Combine(root,"select-state.json");
        JsonObject Row(string name,string value)=>new(){["reference"]=name,["id"]=value,["size"]=1024L,["labels"]=new JsonObject()};
        await File.WriteAllTextAsync(state,new JsonObject{["components"]=true,["context"]="desktop-linux",["endpoint"]=endpoint,["targetReference"]=reference,
            ["candidateId"]=id,["scenario"]="success",["images"]=new JsonArray(Row(reference,id),Row("local/project:old",oldId))}.ToJsonString());
        var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
        var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");var project=ProjectCatalog.Resolve(root);
        var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],root,probe,[],[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var desktop=await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var store=new LocalImageSettingsStore(Path.Combine(root,"preferences"));var key=new LocalProjectKey(project.Id,Path.Combine(root,"v8ci.yaml"));
        var original=new DockerImage("local/project:old",oldId,1024,"desktop-linux",endpoint,desktop.Identity.Fingerprint);
        await store.SaveAsync(key,new(new(),[]){WorkingImage=new(null,original,desktop.EngineId)},default);
        var catalog=new LocalImageCatalog(executable,registry,store,probe);var selected=original with{Reference=reference,Id=id};
        await Assert.ThrowsAsync<IOException>(()=>catalog.SelectAsync(owner,desktop,key,selected with{Id=oldId},default));
        Assert.Equal(oldId,store.Read(key)!.WorkingImage!.Image.Id);
        await catalog.SelectAsync(owner,desktop,key,selected,default);
        Assert.Equal(id,store.Read(key)!.WorkingImage!.Image.Id);Assert.Equal(oldId,store.Read(key)!.PreviousImage!.Image.Reference);
        await catalog.RemoveAsync(owner,desktop,original.Reference,oldId,default);
        Assert.Null(store.Read(key)!.PreviousImage);
        Assert.Equal(id,store.Read(key)!.WorkingImage!.Image.Id);
        Assert.Empty(registry.Active);
        var busy=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Run,executable,[],root,probe,[],[]);
        await registry.ReserveAsync(busy,default);
        await Assert.ThrowsAnyAsync<IOException>(()=>catalog.SelectAsync(owner,desktop,key,selected,default));
        registry.Release(busy.Id,0);
    }
    private readonly string root = Directory.CreateTempSubdirectory("local-image-catalog-").FullName;

    [Fact]
    [Trait("Category","Workstation")]
    public async Task RealDesktopCatalogIncludesExpectedImageWithoutDuplicateReferences()
    {
        var executable=Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE")??throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE.");
        var expected=Environment.GetEnvironmentVariable("V8CI_EXPECTED_DOCKER_IMAGE")??throw new InvalidOperationException("Set V8CI_EXPECTED_DOCKER_IMAGE.");
        var host=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(pair=>(string)pair.Key,pair=>(string)pair.Value!,StringComparer.OrdinalIgnoreCase);
        var owner=new OperationSnapshot(Guid.NewGuid(),ProjectCatalog.Resolve(root),OperationKind.Plan,executable,[],root,host,[],[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var desktop=await new LocalDesktop(executable,registry).ProbeAsync(owner,timeout.Token);
        var images=await new LocalImageCatalog(executable,registry,new LocalImageSettingsStore(Path.Combine(root,"preferences"))).ListAsync(owner,desktop,timeout.Token);
        Assert.Contains(images,image=>image.Reference==expected);
        Assert.Equal(images.Count,images.Select(image=>image.Reference).Distinct().Count());
        Assert.Empty(registry.Records);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task RealDesktopSelectionUsesIsolatedPreferencesWithoutModifyingImages()
    {
        var executable=Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE")??throw new InvalidOperationException("Set Docker executable.");
        var reference=Environment.GetEnvironmentVariable("V8CI_EXPECTED_DOCKER_IMAGE")??throw new InvalidOperationException("Set expected image.");
        var host=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair=>(string)pair.Key,pair=>(string)pair.Value!,StringComparer.OrdinalIgnoreCase);
        var project=ProjectCatalog.Resolve(root);var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],root,host,[],[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var desktop=await new LocalDesktop(executable,registry).ProbeAsync(owner,timeout.Token);
        var client=new DockerClient(executable,owner);var image=await client.InspectAsync(desktop.Identity.Context,reference,timeout.Token);
        var store=new LocalImageSettingsStore(Path.Combine(root,"isolated-settings"));var key=new LocalProjectKey(project.Id,Path.Combine(root,"unused.yaml"));
        await store.SaveAsync(key,new(new(),[]),timeout.Token);
        await new LocalImageCatalog(executable,registry,store).SelectAsync(owner,desktop,key,image,timeout.Token);
        Assert.Equal(image,new LocalImageSettingsStore(Path.Combine(root,"isolated-settings")).Read(key)!.WorkingImage!.Image);
        Assert.Equal(image,await client.InspectAsync(desktop.Identity.Context,reference,timeout.Token));
        Assert.False(File.Exists(key.ConfigurationPath));Assert.Empty(registry.Active);
    }
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task DeletesImageAndClearsBindingFromOtherProject(bool bound, bool rollback, bool alias)
    {
        const string reference = "local/fixture:8.5.4.2072_no-edt_dt";
        const string endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
        var id = "sha256:" + new string('a',64);
        var state = Path.Combine(root, "state.json");
        await File.WriteAllTextAsync(state,new JsonObject { ["components"]=true,["context"]="desktop-linux",["endpoint"]=endpoint,
            ["targetReference"]=reference,["candidateId"]=id,["scenario"]="success",["images"]=new JsonArray(new JsonObject
            { ["reference"]=reference,["id"]=id,["size"]=1024L,["labels"]=new JsonObject { ["onec.version"]="8.5.4.2072" } }) }.ToJsonString());
        if(alias) {
            var data=JsonNode.Parse(await File.ReadAllTextAsync(state))!;
            data["images"]!.AsArray().Add(new JsonObject{["reference"]="local/fixture:alias",["id"]=id,["size"]=1024L,["labels"]=new JsonObject{["onec.version"]="8.5.4.2072"}});
            await File.WriteAllTextAsync(state,data.ToJsonString());
        }
        var probe = new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"]=state };
        var executable = Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var project = ProjectCatalog.Resolve(root);
        var owner = new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],root,probe,[]);
        using var registry = new OperationRegistry(Path.Combine(root,"operations"));
        var desktop = await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var store = new LocalImageSettingsStore(Path.Combine(root,"preferences"));
        var binding=new LocalImageBinding("server",new(reference,id,1024,"desktop-linux",endpoint,desktop.Identity.Fingerprint),desktop.EngineId);
        var other=new LocalProjectKey("other-project",Path.Combine(root,"other","other.yaml"));
        if(bound||rollback) await store.SaveAsync(other,new(new(),bound?[binding]:[])
            {PreviousImage=rollback?binding with{Image=binding.Image with{Reference=id}}:null},default);
        if(rollback&&!alias) Assert.Contains(Path.GetDirectoryName(other.ConfigurationPath)!.ToUpperInvariant(),store.RemovalProjects(desktop,binding.Image));
        if(alias) Assert.Empty(store.RemovalProjects(desktop,binding.Image,false));
        var catalog = new LocalImageCatalog(executable,registry,store,probe);
        var listed = await catalog.ListAsync(owner,desktop,default);
        Assert.Contains(listed,image=>image.Reference==reference);
        Assert.True(listed.Single(image=>image.Reference==reference).IsCiImage);
        await catalog.RemoveAsync(owner,desktop,reference,id,default);
        if(bound||rollback) { Assert.Null(store.Read(other)!.WorkingImage);Assert.Equal(alias,store.Read(other)!.PreviousImage is not null); }
        var remaining = JsonNode.Parse(await File.ReadAllTextAsync(state))!["images"]!.AsArray();
        Assert.Equal(alias?1:0,remaining.Count);
        Assert.Empty(registry.Active);
    }
    [Fact]
    public async Task LoginUsesPasswordStdinAndNeverPersistsSecretInOperation()
    {
        var state=Path.Combine(root,"state.json");var calls=Path.Combine(root,"calls.jsonl");
        await File.WriteAllTextAsync(state,new JsonObject{["context"]="desktop-linux",["endpoint"]="npipe:////./pipe/dockerDesktopLinuxEngine",
            ["engineOs"]="linux",["engineArch"]="amd64",["engineId"]="fixture-engine",["serverVersion"]="29.1.1",["images"]=new JsonArray()}.ToJsonString());
        var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state,["V8CI_TEST_DOCKER_CALLS"]=calls};
        var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var owner=new OperationSnapshot(Guid.NewGuid(),ProjectCatalog.Resolve(root),OperationKind.Plan,executable,[],root,probe,[]);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var desktop=await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var catalog=new LocalImageCatalog(executable,registry,new LocalImageSettingsStore(Path.Combine(root,"preferences")),probe);
        const string secret="synthetic-registry-password-311";
        await catalog.LoginAsync(owner,desktop,"registry.example.test","user",secret,default);
        var commands=await File.ReadAllTextAsync(calls);
        Assert.Contains("--password-stdin",commands);Assert.DoesNotContain(secret,commands);
        Assert.DoesNotContain(secret,System.Text.Json.JsonSerializer.Serialize(registry.Records));
        Assert.Empty(registry.Active);
    }
    public void Dispose()=>Directory.Delete(root,true);
}
