using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageCatalogTests : IDisposable
{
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletesUnusedImageButProtectsBindingFromOtherProject(bool bound)
    {
        const string reference = "local/fixture:8.5.4.2072_no-edt_dt";
        const string endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine";
        var id = "sha256:" + new string('a',64);
        var state = Path.Combine(root, "state.json");
        await File.WriteAllTextAsync(state,new JsonObject { ["components"]=true,["context"]="desktop-linux",["endpoint"]=endpoint,
            ["targetReference"]=reference,["candidateId"]=id,["scenario"]="success",["images"]=new JsonArray(new JsonObject
            { ["reference"]=reference,["id"]=id,["size"]=1024L,["labels"]=new JsonObject { ["onec.version"]="8.5.4.2072" } }) }.ToJsonString());
        var probe = new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"]=state };
        var executable = Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
        var project = ProjectCatalog.Resolve(root);
        var owner = new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],root,probe,[]);
        using var registry = new OperationRegistry(Path.Combine(root,"operations"));
        var desktop = await new LocalDesktop(executable,registry,probe).ProbeAsync(owner,default);
        var store = new LocalImageSettingsStore(Path.Combine(root,"preferences"));
        if(bound) await store.SaveAsync(new("other-project",Path.Combine(root,"other.yaml")),new(new(),[new("server",
            new(reference,id,1024,"desktop-linux",endpoint,desktop.Identity.Fingerprint),desktop.EngineId)]),default);
        var catalog = new LocalImageCatalog(executable,registry,store,probe);
        var listed = await catalog.ListAsync(owner,desktop,default);
        Assert.Equal(reference,Assert.Single(listed).Reference);
        Assert.True(listed[0].IsCiImage);
        if(bound) await Assert.ThrowsAsync<IOException>(()=>catalog.RemoveAsync(owner,desktop,reference,id,default));
        else await catalog.RemoveAsync(owner,desktop,reference,id,default);
        var remaining = JsonNode.Parse(await File.ReadAllTextAsync(state))!["images"]!.AsArray();
        Assert.Equal(bound?1:0,remaining.Count);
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
