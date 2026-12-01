using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class CurrentPcImageWorkstationTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public Task RealDesktopReplacesTheSameVerifiedTag() => RealDesktopBuildsAndAppliesSelectedComposition(false, false);

    [Theory]
    [Trait("Category","Workstation")]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task RealDesktopBuildsAndAppliesSelectedComposition(bool fileBase,bool edt)
    {
        if(Environment.GetEnvironmentVariable("V8CI_CURRENT_PC_ACCEPTANCE")!="1")throw new InvalidOperationException("Set V8CI_CURRENT_PC_ACCEPTANCE=1 and distribution paths.");
        string Input(string name)=>Environment.GetEnvironmentVariable(name)??throw new InvalidOperationException("Set "+name);
        var root=Path.Combine(Input("V8CI_CURRENT_PC_REPORT"),(fileBase?"1cd":"dt")+(edt?"-edt":"-no-edt"));
        Directory.CreateDirectory(root);
        var projectRoot=Path.Combine(root,"project");Directory.CreateDirectory(projectRoot);
        var project=ProjectCatalog.Resolve(projectRoot);
        var config=Path.Combine(projectRoot,"v8ci.yaml");
        await File.WriteAllTextAsync(config,"version: 2\nexecutor: {type: docker, image: 'local/before:tag'}\npipelines: {ci: []}\n");
        var docs=await DocumentSet.LoadAsync(project,default);
        config=docs.ConfigurationPath;
        var environment=await EnvironmentWorkspace.LoadAsync(docs,Path.Combine(root,"environment"),default);
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var store=new LocalImageSettingsStore(Path.Combine(root,"preferences"));
        var host=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair=>(string)pair.Key,pair=>(string)pair.Value!,StringComparer.OrdinalIgnoreCase);
        var executable=DockerRuntime.LocateExecutable(host);
        var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.DockerBuild,executable,[],projectRoot,host,[config],[],
            new Dictionary<string,string?>{[config]=await ReadinessService.HashAsync(config,default)});
        var desktop=await new LocalDesktop(executable,registry).ProbeAsync(owner,default);
        var inputs=new RemoteImageInputs{Base=new(Input(fileBase?"V8CI_CURRENT_PC_1CD":"V8CI_CURRENT_PC_DT")),
            BaseFormat=fileBase?RemoteBaseFormat.File:RemoteBaseFormat.Dump,Platform=new(Input("V8CI_CURRENT_PC_PLATFORM")),
            PlatformVersion=Input("V8CI_CURRENT_PC_PLATFORM_VERSION"),Edt=edt?new(Input("V8CI_CURRENT_PC_EDT")):null,
            EdtVersion=edt?Input("V8CI_CURRENT_PC_EDT_VERSION"):"",TargetRepository=(Environment.GetEnvironmentVariable("V8CI_CURRENT_PC_IMAGE_PREFIX")??"local/v8-ci-current-pc-acceptance")+"-"+(fileBase?"1cd":"dt")+(edt?"-edt":"-no-edt")};
        var reference=LocalImageBuild.Reference(inputs,inputs.TargetRepository);
        var previous=await new DockerClient(executable,owner).FindTagAsync(desktop.Identity.Context,reference,default);
        await store.SaveAsync(LocalProjectKey.From(docs),new(inputs,[]),default);
        var target=new LocalBuildTarget(LocalProjectKey.From(docs),null,desktop,owner,reference,previous?.Id);
        var log=Path.Combine(root,"build.log");await File.WriteAllTextAsync(log,"");
        var operation=new LocalImageBuild(executable,registry);
        operation.Output+=line=>File.AppendAllText(log,line.Text+"\n");
        using var timeout=new CancellationTokenSource(TimeSpan.FromHours(2));
        var result=await operation.BuildAndApplyAsync(target,inputs,null,new Progress<LocalBuildProgress>(),
            (built,ct)=>new LocalImageApplication(store,registry,executable,new SaveCoordinator(Path.Combine(root,"recovery"))).ApplyAsync(built.Target!,built,docs,environment,ct),timeout.Token);
        await File.WriteAllTextAsync(Path.Combine(root,"result.json"),System.Text.Json.JsonSerializer.Serialize(result,new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
        Assert.True(result.Verified&&!result.Uncertain&&result.Application?.Applied==true,result.Error??result.Application?.Message);
        Assert.Empty(registry.Active);
        Assert.Equal(reference,docs.ReadYamlScalar(config,["executor","image"]));
        Assert.Equal(result.Candidate!.Id,store.FindBinding(LocalProjectKey.From(docs),null,reference)!.Image.Id);
        Assert.False(File.Exists(Path.Combine(projectRoot,".v8-ci","gui","docker.json")));
        if (previous is not null) Assert.NotEqual(previous.Id, result.Candidate.Id);
    }
}
