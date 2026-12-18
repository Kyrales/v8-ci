using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Tests;

public sealed class ProjectCopyTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("full-copy-").FullName;
    private string Source=>Path.Combine(root,"source");
    private string Target=>Path.Combine(root,"target");
    private string State=>Path.Combine(root,"user-state");
    private void Put(string path,string text){Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,text);}
    private ProjectCopyRequest Request()
    {
        Directory.CreateDirectory(Source);Directory.CreateDirectory(Target);
        return new(Source,ProjectCatalog.Resolve(Target),Path.Combine(Target,"v8ci.yaml"),[]);
    }
    [Fact]
    public async Task FullCopyPreservesUnknownValuesAndAdaptsOnlyOwnedPaths()
    {
        var request=Request();
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nproject: v8project.yaml\nunknown: keep-this-value\npassword: literal-password\nsourcePath: "+Source.Replace('\\','/')+"/src\nexternal: "+(Source+"-other").Replace('\\','/')+"/src\n");
        Put(Path.Combine(Source,"v8project.yaml"),"execution_timeout: 45m\nbuilder: custom\nworkPath: build\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        var config=Encoding.UTF8.GetString(plan.Files.Single(f=>f.TargetPath==request.TargetConfigurationPath).Desired!);
        Assert.Contains("literal-password",config);Assert.Contains("keep-this-value",config);
        Assert.Contains(Target.Replace('\\','/'),config);Assert.Contains((Source+"-other").Replace('\\','/'),config);
        Assert.Contains(plan.Files,f=>Path.GetFileName(f.TargetPath)=="v8project.yaml");
        Assert.False(File.Exists(request.TargetConfigurationPath));
    }
    [Fact]
    public async Task MalformedConfigurationIsStillCopiedWithoutModification()
    {
        var request=Request();var text="version: [broken\nsecret: never-print-this";
        Put(Path.Combine(Source,"v8ci.yaml"),text);
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Equal(Encoding.UTF8.GetBytes(text),plan.Files.Single(f=>f.TargetPath==request.TargetConfigurationPath).Desired!);
        Assert.Contains(plan.Issues,i=>i.Code=="syntax");
    }
    [Fact]
    public async Task CopyDoesNotGenerateLegacyAllureEnvironmentVariable()
    {
        var request=Request();
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\npipelines: {publish: [report.publish]}\nreport: {publish: {allure: {locks: {mode: shared, root: '${ALLURE_LOCK_ROOT}'}}}}\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.DoesNotContain(plan.Adaptations,a=>a.Field=="ALLURE_LOCK_ROOT");
        Assert.DoesNotContain(plan.Issues,e=>e.Code=="policy-generation");
    }

    [Fact]
    public async Task ExternalSettingsGetOwnedCopyWhileSharedAllureLockIsPreserved()
    {
        var request=Request();var external=Path.Combine(root,"shared","runner.yaml");
        Put(external,"workPath: work\n");
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nproject: "+System.Text.Json.JsonSerializer.Serialize(external)+"\nreport: {publish: {allure: {project_id: same, locks: {mode: shared, root: '${CUSTOM_SHARED_PATH}'}}}}\n");
        var lockRoot=Path.Combine(Source,".v8-ci","locks");
        Put(Path.Combine(Source,".env"),"CUSTOM_SHARED_PATH="+lockRoot.Replace('\\','/')+"\nTOKEN=very-secret\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Contains(plan.Files,f=>f.TargetPath.Contains("copied-settings")&&Path.GetFileName(f.TargetPath)=="runner.yaml");
        var env=Encoding.UTF8.GetString(plan.Files.Single(f=>f.TargetPath==Path.Combine(Target,".env")).Desired!);
        Assert.Contains(lockRoot.Replace('\\','/'),env);Assert.Contains("very-secret",env);
    }

    [Fact]
    public async Task CopyPersistsDespiteMissingAllureVariableAndReportNeverContainsValues()
    {
        var request=Request();
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\npassword: report-must-not-contain-this\nreport: {publish: {allure: {locks: {mode: shared, root: '${CUSTOM_SHARED_PATH}'}}}}\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        var result=await new ProjectCopyTransaction(State).CommitAsync(plan,default);
        Assert.True(result.Success);Assert.True(File.Exists(request.TargetConfigurationPath));
        var report=File.ReadAllText(result.ReportPath!);
        Assert.DoesNotContain("missing-variable",report);Assert.DoesNotContain("report-must-not-contain-this",report);
        Assert.DoesNotContain("policy-trust",report);Assert.DoesNotContain("shared-resource",report);
        Assert.DoesNotContain("Резервная копия",report);
        Assert.Equal(1,report.Split("- Пользовательские настройки").Length-1);
        Assert.Empty(Directory.GetDirectories(Path.Combine(State,"service","project-copy",request.Target.Id)));
        var envPath=Path.Combine(State,"preferences","environments",ProjectCopy.Hash(request.Target.Id),"environment.bin");
        var environment=new ConfigurationDocument(envPath,DocumentRole.ProtectedEnvironment,File.ReadAllBytes(envPath));
        var entry=JsonNode.Parse(environment.Draft)!["Entries"]!.AsArray().Single(e=>e!["Name"]!.ToString()=="CUSTOM_SHARED_PATH")!;
        Assert.True(Directory.Exists(entry["Value"]!.ToString()));
        Assert.Contains("report-must-not-contain-this",File.ReadAllText(request.TargetConfigurationPath));
        Assert.Empty(Directory.GetFiles(Path.Combine(State,"service","project-copy"),"pending.bin",SearchOption.AllDirectories));
    }
    [Fact]
    public async Task FailedPublicationRestoresOldFilesAndPreservesEncryptedDraftBackup()
    {
        var request=Request();Put(request.TargetConfigurationPath,"old-config");
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        request=request with{UnsavedDrafts=[new(request.TargetConfigurationPath,Encoding.UTF8.GetBytes("unsaved-private"))]};
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        var result=await new ProjectCopyTransaction(State,afterPublish:_=>throw new IOException("injected failure")).CommitAsync(plan,default);
        Assert.False(result.Success);Assert.Equal("old-config",File.ReadAllText(request.TargetConfigurationPath));
        var journal=Directory.GetFiles(Path.Combine(State,"service","project-copy"),"draft-*.bin",SearchOption.AllDirectories).Single();
        var plain=System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(journal),null,System.Security.Cryptography.DataProtectionScope.CurrentUser);
        Assert.Equal("unsaved-private",Encoding.UTF8.GetString(plain));
    }
    [Fact]
    public async Task ConcurrentTargetEditDoesNotGetOverwritten()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Put(request.TargetConfigurationPath,"foreign edit");
        var result=await new ProjectCopyTransaction(State).CommitAsync(plan,default);
        Assert.False(result.Success);Assert.Equal("foreign edit",File.ReadAllText(request.TargetConfigurationPath));
    }

    [Fact]
    public async Task ConcurrentReportEditAbortsBeforePublishingAnySettings()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        Put(request.TargetConfigurationPath,"old-config");
        var report=Path.Combine(Target,"v8-ci-transfer-report.md");Put(report,"old-report");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        using var locked=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        var holder=Task.Run(()=>
        {
            using var mutex=new Mutex(false,"v8-ci-copy-"+request.Target.Id);
            mutex.WaitOne();locked.Set();
            try{release.Wait(TimeSpan.FromSeconds(15));}finally{mutex.ReleaseMutex();}
        });
        Assert.True(locked.Wait(TimeSpan.FromSeconds(5)));
        var copy=new ProjectCopyTransaction(State).CommitAsync(plan,default);
        try
        {
            var journals=Path.Combine(State,"service","project-copy",request.Target.Id);
            var deadline=DateTime.UtcNow.AddSeconds(5);
            while((!Directory.Exists(journals)||Directory.GetFiles(journals,"*.bin",SearchOption.AllDirectories).Length<plan.Files.Count+1)&&DateTime.UtcNow<deadline)
                await Task.Delay(20);
            Assert.True(Directory.GetFiles(journals,"*.bin",SearchOption.AllDirectories).Length>=plan.Files.Count+1);
            Put(report,"foreign report edit");
        }
        finally{release.Set();await holder;}
        Assert.False((await copy).Success);
        Assert.Equal("old-config",File.ReadAllText(request.TargetConfigurationPath));
        Assert.Equal("foreign report edit",File.ReadAllText(report));
        Assert.Empty(Directory.GetFiles(Path.Combine(State,"service","project-copy"),"pending.bin",SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ProtectedEnvironmentsAndScopedSecretsAreReadableAfterCopy()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\npassword: '${TOKEN}'\n");
        var sourceId=ProjectCatalog.Resolve(Source).Id;
        var sourcePath=Path.Combine(State,"preferences","environments",ProjectCopy.Hash(sourceId),"environment.bin");
        var document=new ConfigurationDocument(sourcePath,DocumentRole.ProtectedEnvironment,null);
        var state=new JsonObject{["Version"]=1,["ProjectId"]=sourceId,["Source"]=0,["Entries"]=new JsonArray(
            new JsonObject{["Name"]="TOKEN",["Kind"]=3,["Value"]="private-protected-value"},
            new JsonObject{["Name"]="PUSH_IMAGE",["Kind"]=2,["Value"]="true"}),["PlaintextAcceptedPaths"]=new JsonArray(),["DeclaredNames"]=new JsonArray("TOKEN","PUSH_IMAGE")};
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);File.WriteAllBytes(sourcePath,document.EncodeText(state.ToJsonString()));
        var secrets=new V8Ci.Gui.Security.SecretStore(Path.Combine(State,"security","secrets"));await secrets.SetAsync(sourceId,"TOKEN","scoped-private");
        var sourceKey=new V8Ci.Gui.Servers.LocalProjectKey(sourceId,Path.Combine(Source,"v8ci.yaml"));
        var store=new V8Ci.Gui.Servers.LocalImageSettingsStore(State,secrets);
        await store.SaveBasePasswordAsync(sourceKey,"base-private");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var targetPath=Path.Combine(State,"preferences","environments",ProjectCopy.Hash(request.Target.Id),"environment.bin");
        var target=new ConfigurationDocument(targetPath,DocumentRole.ProtectedEnvironment,File.ReadAllBytes(targetPath));
        Assert.Contains("private-protected-value",target.Draft);Assert.Contains("true",target.Draft);
        Assert.Equal("scoped-private",await secrets.GetAsync(request.Target.Id,"TOKEN"));
        Assert.Equal("base-private",await store.ReadBasePasswordAsync(plan.TargetKey));
        Assert.Equal("base-private",await store.ReadBasePasswordAsync(sourceKey));
        Assert.DoesNotContain("private",File.ReadAllText(Path.Combine(Target,"v8-ci-transfer-report.md")));
    }
    [Fact]
    public async Task ServerAndLocalImageBindingsKeepOtherProjectsAndExcludePendingOwnership()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var sourceKey=new V8Ci.Gui.Servers.LocalProjectKey(ProjectCatalog.Resolve(Source).Id,Path.Combine(Source,"v8ci.yaml"));
        var sourceIdentity=V8Ci.Gui.Servers.ServerProjectProfiles.Key(sourceKey);
        var targetIdentity=V8Ci.Gui.Servers.ServerProjectProfiles.Key(new(request.Target.Id,request.TargetConfigurationPath));
        var profiles=new JsonArray(new JsonObject{["Id"]=Guid.NewGuid().ToString(),["Host"]="host",["ProjectBindings"]=new JsonObject{
            [sourceIdentity]=new JsonObject{["WorkingImage"]="image:tag",["CiProjectId"]="2",["ImageOperationId"]=Guid.NewGuid().ToString()},
            ["other-project"]=new JsonObject{["WorkingImage"]="other:tag"}},["DirectImages"]=new JsonObject{[sourceIdentity]=new JsonObject{["Reference"]="image:tag",["Id"]="sha256:"+new string('a',64)}}});
        Put(Path.Combine(State,"servers.json"),profiles.ToJsonString());
        var locals=new JsonObject{["Version"]=1,["Entries"]=new JsonArray(new JsonObject{["Key"]=System.Text.Json.JsonSerializer.SerializeToNode(sourceKey),["Value"]=new JsonObject{["WorkingImage"]="keep-image",["PendingApply"]=new JsonObject{["OperationId"]="must-not-copy"}}})};
        Put(Path.Combine(State,"local-images.json"),locals.ToJsonString());
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var copied=JsonNode.Parse(File.ReadAllText(Path.Combine(State,"servers.json")))![0]!;
        Assert.Equal("image:tag",copied["ProjectBindings"]![targetIdentity]!["WorkingImage"]!.ToString());
        Assert.Equal("other:tag",copied["ProjectBindings"]!["other-project"]!["WorkingImage"]!.ToString());
        Assert.NotNull(copied["ProjectBindings"]![sourceIdentity]!["ImageOperationId"]);
        Assert.Null(copied["ProjectBindings"]![targetIdentity]!["ImageOperationId"]);
        Assert.NotNull(copied["DirectImages"]![targetIdentity]);
        var entries=JsonNode.Parse(File.ReadAllText(Path.Combine(State,"local-images.json")))!["Entries"]!.AsArray();
        Assert.Equal(2,entries.Count);Assert.Null(entries[1]!["Value"]!["PendingApply"]);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedImageBindingPathsAreRebasedInObjectsAndArrays(bool server)
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var sourceKey=new V8Ci.Gui.Servers.LocalProjectKey(ProjectCatalog.Resolve(Source).Id,Path.Combine(Source,"v8ci.yaml"));
        var targetKey=new V8Ci.Gui.Servers.LocalProjectKey(request.Target.Id,request.TargetConfigurationPath);
        var sourceIdentity=V8Ci.Gui.Servers.ServerProjectProfiles.Key(sourceKey);
        var targetIdentity=V8Ci.Gui.Servers.ServerProjectProfiles.Key(targetKey);
        var inputs=new JsonObject
        {
            ["Base"]=new JsonObject{["LocalPath"]=Path.Combine(Source,"build","seed.dt")},
            ["Files"]=new JsonArray(null,Path.Combine(Source,"tools","tool.zip"),
                new JsonObject{["Path"]=Path.Combine(Source,"src")},new JsonArray(Path.Combine(Source,"nested"))),
            ["External"]=Source+"-other",["Image"]="registry.example/project:tag",["Count"]=3,["Enabled"]=true
        };
        var original=inputs.ToJsonString();
        var path=Path.Combine(State,server?"servers.json":"local-images.json");
        var value=new JsonObject{["ImageInputs"]=inputs.DeepClone()};
        JsonNode store=server
            ?new JsonArray(new JsonObject{["ProjectBindings"]=new JsonObject{[sourceIdentity]=value}})
            :new JsonObject{["Version"]=1,["Entries"]=new JsonArray(new JsonObject{["Key"]=System.Text.Json.JsonSerializer.SerializeToNode(sourceKey),["Value"]=value})};
        Put(path,store.ToJsonString());
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var saved=JsonNode.Parse(File.ReadAllText(path))!;
        var copied=server?saved[0]!["ProjectBindings"]![targetIdentity]!["ImageInputs"]!:saved["Entries"]![1]!["Value"]!["ImageInputs"]!;
        Assert.Equal(Path.Combine(Target,"build","seed.dt"),copied["Base"]!["LocalPath"]!.GetValue<string>());
        Assert.Null(copied["Files"]![0]);
        Assert.Equal(Path.Combine(Target,"tools","tool.zip"),copied["Files"]![1]!.GetValue<string>());
        Assert.Equal(Path.Combine(Target,"src"),copied["Files"]![2]!["Path"]!.GetValue<string>());
        Assert.Equal(Path.Combine(Target,"nested"),copied["Files"]![3]![0]!.GetValue<string>());
        Assert.Equal(Source+"-other",copied["External"]!.GetValue<string>());
        Assert.Equal("registry.example/project:tag",copied["Image"]!.GetValue<string>());
        Assert.Equal(3,copied["Count"]!.GetValue<int>());Assert.True(copied["Enabled"]!.GetValue<bool>());
        var unchanged=server?saved[0]!["ProjectBindings"]![sourceIdentity]!["ImageInputs"]!:saved["Entries"]![0]!["Value"]!["ImageInputs"]!;
        Assert.Equal(original,unchanged.ToJsonString());
    }

    [Fact]
    public async Task MoreThan64FilesAndLargePacketsPublishAndRecover()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        var extras=Enumerable.Range(0,66).Select(i=>new ProjectCopyFile(null,Path.Combine(Target,"settings",i+".txt"),null,new byte[520_000])).ToArray();
        plan=plan with{Files=plan.Files.Concat(extras).ToArray()};
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        Assert.Equal(66,Directory.GetFiles(Path.Combine(Target,"settings")).Length);
        Assert.True(await new ProjectCopyTransaction(State).RecoverAsync(request.Target,default));
    }
    [Fact]
    public async Task EveryPublicationFailureRollsBackAndSourceMutationAbortsBeforeWriting()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        for(var position=0;position<=plan.Files.Count;position++)
        {
            var failAt=position;
            var result=await new ProjectCopyTransaction(State,i=>{if(i==failAt)throw new IOException("fault");}).CommitAsync(plan,default);
            Assert.False(result.Success);
            foreach(var file in plan.Files)Assert.Equal(file.Before,File.Exists(file.TargetPath)?File.ReadAllBytes(file.TargetPath):null);
        }
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nchanged: yes\n");
        Assert.False((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        Assert.False(File.Exists(request.TargetConfigurationPath));
    }
    [Fact]
    public async Task CancellationPreservesTargetAndSourceEqualsTargetIsRejected()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        using var token=new CancellationTokenSource();token.Cancel();
        Assert.False((await new ProjectCopyTransaction(State).CommitAsync(plan,token.Token)).Success);
        Assert.False(File.Exists(request.TargetConfigurationPath));
        await Assert.ThrowsAsync<IOException>(()=>new ProjectCopy(State).PrepareAsync(request with{SourceRepository=Target},default));
    }

    [Fact]
    public async Task DirectImageWithoutProjectBindingsAndRelativeAllureLockArePreserved()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nreport: {publish: {allure: {project_id: same, locks: {mode: shared, root: .v8-ci/locks}}}}\n");
        var sourceKey=new V8Ci.Gui.Servers.LocalProjectKey(ProjectCatalog.Resolve(Source).Id,Path.Combine(Source,"v8ci.yaml"));
        var profile=new V8Ci.Gui.Servers.ServerProfile{Host="host",DirectImages=new(){[V8Ci.Gui.Servers.ServerProjectProfiles.Key(sourceKey)]=new("ci:tag","sha256:"+new string('a',64))}};
        Put(Path.Combine(State,"servers.json"),System.Text.Json.JsonSerializer.Serialize(new[]{profile}));
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var copy=new V8Ci.Gui.Servers.ServerProfileStore(State).Load().Single();
        Assert.Equal("ci:tag",V8Ci.Gui.Servers.ServerRunImages.Direct(copy,plan.TargetKey)!.Reference);
        var yaml=await File.ReadAllTextAsync(request.TargetConfigurationPath);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(Path.Combine(Source,".v8-ci","locks"),V8Ci.Gui.Storage.SettingsJson.Options),yaml);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyAutomaticallyAcceptsExactPolicyWithoutSourceReview(bool valid)
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var sourceId=ProjectCatalog.Resolve(Source).Id;
        var path=Path.Combine(State,"security","policies",ProjectCopy.Hash(sourceId),"host-policy.yaml");
        Put(path,"# run profile: null\nallowed_env: []\nmount_roots: []\napproved_shared_lock_roots: []\n");
        var approval=Path.Combine(State,"security","policies","trust",ProjectCopy.Hash(sourceId)+".json");
        Put(approval,System.Text.Json.JsonSerializer.Serialize(new{Version=valid?2:99,ProjectId=valid?sourceId:"wrong",ContentHash=ProjectCopy.Hash(File.ReadAllBytes(path)),PolicyPath=path,Grants=Array.Empty<object>()}));
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var targetPolicy=Path.Combine(State,"security","policies",ProjectCopy.Hash(request.Target.Id),"host-policy.yaml");
        Assert.True(new V8Ci.Gui.Security.PolicyTrust(Path.Combine(State,"security","policies","trust")).IsTrusted(request.Target.Id,ProjectCopy.Hash(File.ReadAllBytes(targetPolicy)),targetPolicy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticLockUsesSelectedPlainEnvironmentWithoutClaimingMalformedFileWasUpdated(bool malformed)
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nreport: {publish: {allure: {locks: {mode: shared, root: '${CUSTOM_SHARED_PATH}'}}}}\n");
        var plain=Path.Combine(Source,"custom.env");if(malformed)Put(plain,"=invalid\n");
        var sourceId=ProjectCatalog.Resolve(Source).Id;
        var protectedPath=Path.Combine(State,"preferences","environments",ProjectCopy.Hash(sourceId),"environment.bin");
        var state=new JsonObject{["Version"]=1,["ProjectId"]=sourceId,["Source"]=1,["PlainPath"]=plain,["Entries"]=new JsonArray(),["PlaintextAcceptedPaths"]=new JsonArray(),["DeclaredNames"]=new JsonArray()};
        Directory.CreateDirectory(Path.GetDirectoryName(protectedPath)!);
        File.WriteAllBytes(protectedPath,new ConfigurationDocument(protectedPath,DocumentRole.ProtectedEnvironment,null).EncodeText(state.ToJsonString()));
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Equal(!malformed,plan.Adaptations.Any(a=>a.Field=="CUSTOM_SHARED_PATH"));
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var env=V8Ci.Gui.Security.EnvDocument.Parse(File.ReadAllText(Path.Combine(Target,"custom.env")));
        if(malformed)Assert.Equal("=invalid\n",env.Text);
        else Assert.True(Directory.Exists(env["CUSTOM_SHARED_PATH"]));
    }

    [Fact]
    public async Task RepeatedCopyWithoutSourcePolicyKeepsGeneratedPermissionsTrusted()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\npipelines: {publish: [report.publish]}\nreport: {publish: {allure: {locks: {mode: shared, root: '${CUSTOM_SHARED_PATH}'}}}}\n");
        var sourcePolicy=Path.Combine(State,"security","policies",ProjectCopy.Hash(ProjectCatalog.Resolve(Source).Id),"host-policy.yaml");
        Put(sourcePolicy,"allowed_env: []\nmount_roots: []\napproved_shared_lock_roots: []\n");
        for(var i=0;i<2;i++)
        {
            var plan=await new ProjectCopy(State).PrepareAsync(request,default);
            Assert.DoesNotContain(plan.Issues,e=>e.Code=="policy-generation");
            Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
            var docs=await DocumentSet.LoadAsync(request.Target,default);
            var env=await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(docs,Path.Combine(State,"preferences","environments"),default);
            var policy=await V8Ci.Gui.Security.PolicyWorkspace.LoadAsync(docs,env,Path.Combine(State,"security","policies"),default);
            Assert.True(policy.IsTrusted,policy.Diagnostic);
            File.Delete(sourcePolicy);
        }
    }

    [Fact]
    public async Task ExternalRunnerOverlayLivesBesideCopiedRunner()
    {
        var request=Request();var runner=Path.Combine(root,"external","runner.yaml");
        Put(runner,"workPath: work\n");Put(Path.Combine(Path.GetDirectoryName(runner)!,"v8project.local.yaml"),"infobase: {connection: 'File=private'}\n");
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nproject: "+System.Text.Json.JsonSerializer.Serialize(runner)+"\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        var copied=plan.Files.Single(f=>f.SourcePath==runner);
        Assert.Contains(plan.Files,f=>f.TargetPath==Path.Combine(Path.GetDirectoryName(copied.TargetPath)!,"v8project.local.yaml"));
    }
    [Fact]
    public async Task NavigationDoesNotAcquireStoreLocksOrRejectActiveProjectWithoutPendingCopy()
    {
        var request=Request();var path=Path.Combine(State,"service","operations");
        using var registry=new V8Ci.Gui.Execution.OperationRegistry(path);
        registry.Reserve(new(Guid.NewGuid(),request.Target,V8Ci.Gui.Execution.OperationKind.Run,Path.Combine(Target,"v8-ci.exe"),[],Target,new Dictionary<string,string>(),[],[]));
        Directory.CreateDirectory(State);
        using var writer=new FileStream(Path.Combine(State,"local-images.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        Assert.True(await new ProjectCopyTransaction(State).RecoverAsync(request.Target,default));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExternalPolicyAutomaticallyPermitsNewAllureLockDirectory(bool available)
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\npipelines: {publish: [report.publish]}\nreport: {publish: {allure: {locks: {mode: shared, root: '${CUSTOM_SHARED_PATH}'}}}}\n");
        var external=Path.Combine(root,"external-policy.yaml");if(available)Put(external,"allowed_env: []\nmount_roots: []\napproved_shared_lock_roots: []\n");
        Put(Path.Combine(State,"security","policies",ProjectCopy.Hash(ProjectCatalog.Resolve(Source).Id),"settings.json"),System.Text.Json.JsonSerializer.Serialize(new V8Ci.Gui.Security.PolicySettings{ExternalPath=external}));
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        if(!available){Assert.Contains(plan.Issues,e=>e.Code=="missing-policy");return;}
        var docs=await DocumentSet.LoadAsync(request.Target,default);
        var env=await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(docs,Path.Combine(State,"preferences","environments"),default);
        var policy=await V8Ci.Gui.Security.PolicyWorkspace.LoadAsync(docs,env,Path.Combine(State,"security","policies"),default);
        Assert.True(policy.IsTrusted,policy.Diagnostic);
        var rootNode=JsonNode.Parse(File.ReadAllText(policy.EffectivePath))!;
        Assert.Contains(rootNode["approved_shared_lock_roots"]!.AsArray(),node=>node!.ToString()==env.ReadValue("CUSTOM_SHARED_PATH"));
        Assert.Contains(rootNode["allowed_env"]!.AsArray(),node=>node!.ToString()=="CUSTOM_SHARED_PATH");
        Assert.Contains("approved_shared_lock_roots: []",File.ReadAllText(external));
    }

    [Fact]
    public async Task SelectedExternalPolicyIsCopiedToOwnedPathAndTrustIsTransferred()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var sourceId=ProjectCatalog.Resolve(Source).Id;
        var external=Path.Combine(root,"external-policy.yaml");
        Put(external,"allowed_env: []\nmount_roots: []\napproved_shared_lock_roots: []\n");
        Put(Path.Combine(State,"security","policies",ProjectCopy.Hash(sourceId),"settings.json"),System.Text.Json.JsonSerializer.Serialize(new V8Ci.Gui.Security.PolicySettings{ExternalPath=external}));
        new V8Ci.Gui.Security.PolicyTrust(Path.Combine(State,"security","policies","trust")).Accept(sourceId,ProjectCopy.Hash(File.ReadAllBytes(external)),external);
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var preferences=System.Text.Json.JsonSerializer.Deserialize<V8Ci.Gui.Security.PolicySettings>(File.ReadAllText(Path.Combine(State,"security","policies",ProjectCopy.Hash(request.Target.Id),"settings.json")))!;
        Assert.NotEqual(external,preferences.ExternalPath);Assert.True(File.Exists(preferences.ExternalPath));
        Assert.True(new V8Ci.Gui.Security.PolicyTrust(Path.Combine(State,"security","policies","trust")).IsTrusted(request.Target.Id,ProjectCopy.Hash(File.ReadAllBytes(preferences.ExternalPath!)),preferences.ExternalPath));
    }

    [Theory]
    [InlineData("version: 99\npath: SOURCE/src\n")]
    [InlineData("version: 2\npath: &p SOURCE/src\nother: *p\n")]
    [InlineData("? [a, b]\n: value\n")]
    [InlineData("{\"version\":2,\"duplicate\":1,\"duplicate\":2}")]
    public async Task UnsupportedOrAmbiguousSyntaxIsPreservedExactly(string text)
    {
        var request=Request();text=text.Replace("SOURCE",Source.Replace('\\','/'));
        Put(Path.Combine(Source,"v8ci.yaml"),text);
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Equal(Encoding.UTF8.GetBytes(text),plan.Files.Single(f=>f.TargetPath==request.TargetConfigurationPath).Desired);
        Assert.Contains(plan.Issues,i=>i.Code is "syntax" or "schema");
    }
    [Fact]
    public async Task LiteralDottedKeyIsNotTreatedAsLinkedConfiguration()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nproject: v8project.yaml\n");
        Put(Path.Combine(Source,"v8project.yaml"),"'tests.va.params_path': ordinary-text\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.DoesNotContain(plan.Files,f=>Path.GetFileName(f.TargetPath)=="ordinary-text");
        Assert.Contains("ordinary-text",Encoding.UTF8.GetString(plan.Files.Single(f=>Path.GetFileName(f.TargetPath)=="v8project.yaml").Desired!));
    }
    [Fact]
    public async Task DockerRecipesUseRepositoryBaseAndOldDestinationBindingsAreRemoved()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var script=Path.Combine(Source,"scripts","build.ps1");Put(script,"# script\n");
        Put(Path.Combine(Source,".v8-ci","gui","docker.json"),"{\"version\":1,\"script\":{\"path\":\"scripts/build.ps1\"}}");
        var targetKey=new V8Ci.Gui.Servers.LocalProjectKey(request.Target.Id,request.TargetConfigurationPath);
        var key=V8Ci.Gui.Servers.ServerProjectProfiles.Key(targetKey);
        Put(Path.Combine(State,"servers.json"),new JsonArray(new JsonObject{["ProjectBindings"]=new JsonObject{[key]=new JsonObject{["WorkingImage"]="stale"}},["DirectImages"]=new JsonObject{[key]=new JsonObject{["Reference"]="stale"}}}).ToJsonString());
        Put(Path.Combine(State,"local-images.json"),new JsonObject{["Version"]=1,["Entries"]=new JsonArray(new JsonObject{["Key"]=System.Text.Json.JsonSerializer.SerializeToNode(targetKey),["Value"]=new JsonObject{["WorkingImage"]="stale"}})}.ToJsonString());
        var store=new V8Ci.Gui.Servers.LocalImageSettingsStore(State,new V8Ci.Gui.Security.SecretStore(Path.Combine(State,"security","secrets")));await store.SaveBasePasswordAsync(targetKey,"stale");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Contains(plan.Files,f=>f.SourcePath==script&&f.TargetPath==Path.Combine(Target,"scripts","build.ps1"));
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        Assert.Null(await store.ReadBasePasswordAsync(targetKey));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(Path.Combine(State,"local-images.json")))!["Entries"]!.AsArray());
        var server=JsonNode.Parse(File.ReadAllText(Path.Combine(State,"servers.json")))![0]!;
        Assert.Null(server["ProjectBindings"]![key]);Assert.Null(server["DirectImages"]![key]);
    }
    [Fact]
    public async Task CancellationAtLastPublicationRollsBackAndDraftBuffersRemainReusable()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var draft=Encoding.UTF8.GetBytes("private-draft");request=request with{UnsavedDrafts=[new(request.TargetConfigurationPath,draft)]};
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        using var cancel=new CancellationTokenSource();
        var result=await new ProjectCopyTransaction(State,i=>{if(i==plan.Files.Count)cancel.Cancel();}).CommitAsync(plan,cancel.Token);
        Assert.False(result.Success);Assert.False(File.Exists(request.TargetConfigurationPath));
        Assert.Equal("private-draft",Encoding.UTF8.GetString(draft));
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var manifest=Directory.GetFiles(Path.Combine(State,"service","project-copy"),"completed.bin",SearchOption.AllDirectories).Single();
        var plain=System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(manifest),null,System.Security.Cryptography.DataProtectionScope.CurrentUser);
        var journal=System.Text.Json.JsonSerializer.Deserialize<CopyJournal>(plain)!;
        Assert.Equal(request.TargetConfigurationPath,Assert.Single(journal.Drafts).Path);
    }
    [Fact]
    public async Task DirectoryValuesAreRebasedWithoutTreatingThemAsConfigurationFiles()
    {
        var request=Request();var work=Path.Combine(Source,"existing");Directory.CreateDirectory(work);
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\npath: "+System.Text.Json.JsonSerializer.Serialize(work)+"\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(Path.Combine(Target,"existing"),V8Ci.Gui.Storage.SettingsJson.Options),Encoding.UTF8.GetString(plan.Files.Single(f=>f.TargetPath==request.TargetConfigurationPath).Desired!));
    }

    [Theory]
    [InlineData("version: 2\nproject: null\n")]
    [InlineData("version: 2\n...\n")]
    [InlineData("{version: 2, pipelines: {}}\n")]
    [InlineData("{version: 2, pipelines: {},}\n")]
    [InlineData("{version: 2, pipelines: {}, # comment\n}\n")]
    public async Task ExternalMainConfigurationGetsExplicitOwnedRunnerWithoutDuplicateKeys(string main)
    {
        var request=Request() with{TargetConfigurationPath=Path.Combine(root,"target-config","ci.yaml")};
        Put(Path.Combine(Source,"v8ci.yaml"),main);Put(Path.Combine(Source,"v8project.yaml"),"workPath: work\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        var yaml=new YamlDotNet.RepresentationModel.YamlStream();yaml.Load(new StringReader(File.ReadAllText(request.TargetConfigurationPath)));
        var mapping=(YamlDotNet.RepresentationModel.YamlMappingNode)yaml.Documents.Single().RootNode;
        var runner=((YamlDotNet.RepresentationModel.YamlScalarNode)mapping.Children[new YamlDotNet.RepresentationModel.YamlScalarNode("project")]).Value!;
        var full=Path.GetFullPath(runner,Path.GetDirectoryName(request.TargetConfigurationPath)!);
        Assert.True(ProjectCopy.Inside(Target,full));Assert.True(File.Exists(full));
    }
    [Fact]
    public async Task SharedLiteralLockIsNotChangedByAnUnusedVariableAndMalformedEnvStaysRaw()
    {
        var request=Request();var shared=Path.Combine(Source,"locks");
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nreport: {publish: {allure: {project_id: same, locks: {mode: shared, root: "+System.Text.Json.JsonSerializer.Serialize(shared)+"}}}}\n");
        Put(Path.Combine(Source,".env"),"CUSTOM_SHARED_PATH=another-lock-root\n");
        var sourceId=ProjectCatalog.Resolve(Source).Id;
        var policy=Path.Combine(State,"security","policies",ProjectCopy.Hash(sourceId),"host-policy.yaml");
        Put(policy,"approved_shared_lock_roots: ["+System.Text.Json.JsonSerializer.Serialize(shared)+"]\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        var copied=plan.Files.Single(file=>Path.GetFileName(file.TargetPath)=="host-policy.yaml");
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(shared),Encoding.UTF8.GetString(copied.Desired!));
        Put(Path.Combine(Source,".env"),"=invalid\nPATH_VALUE="+Source.Replace('\\','/')+"/work\n");
        plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Source,".env")),plan.Files.Single(file=>file.TargetPath==Path.Combine(Target,".env")).Desired);
        Assert.Contains(plan.Issues,i=>i.Code=="env-syntax");
    }
    [Fact]
    public async Task ReopeningInterruptedJournalActuallyRestoresBefore()
    {
        var request=Request();Put(request.TargetConfigurationPath,"before");Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new ProjectCopyTransaction(State,_=>throw new InvalidOperationException("simulated process death")).CommitAsync(plan,default));
        Assert.True(await new ProjectCopyTransaction(State).RecoverAsync(request.Target,default));
        Assert.Equal("before",File.ReadAllText(request.TargetConfigurationPath));
        Assert.False(File.Exists(Path.Combine(Target,"v8-ci-transfer-report.md")));
    }

    [Theory]
    [InlineData("${MY_LOCK_ROOT}","MY_LOCK_ROOT=.v8-ci/locks\n")]
    [InlineData("/srv/v8-ci/allure-locks","")]
    public async Task SharedLockAcceptsAnyVariableAndPreservesLinuxPaths(string expression,string env)
    {
        var request=Request();
        Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nreport: {publish: {allure: {project_id: same, locks: {mode: shared, root: '"+expression+"'}}}}\n");
        if(env.Length>0)Put(Path.Combine(Source,".env"),env);
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        var main=Encoding.UTF8.GetString(plan.Files.Single(file=>file.TargetPath==request.TargetConfigurationPath).Desired!);
        Assert.Contains(expression,main);
        if(env.Length>0)
        {
            var copied=Encoding.UTF8.GetString(plan.Files.Single(file=>file.TargetPath==Path.Combine(Target,".env")).Desired!);
            Assert.Equal(Path.Combine(Source,".v8-ci","locks"),V8Ci.Gui.Security.EnvDocument.Parse(copied)["MY_LOCK_ROOT"]);
        }
    }
    [Fact]
    public async Task FlowYamlDiscoversRunnerAndCopiesSourceOwnedUserStatePermissions()
    {
        var request=Request();Put(Path.Combine(Source,"v8ci.yaml"),"{version: 2, project: runner.yaml, pipelines: {}}\n");
        Put(Path.Combine(Source,"runner.yaml"),"workPath: work\n");
        var sourceId=ProjectCatalog.Resolve(Source).Id;
        var state=Path.Combine(State,"service","continuation",ProjectCopy.Hash(sourceId),"state");Directory.CreateDirectory(state);
        Put(Path.Combine(State,"security","policies",ProjectCopy.Hash(sourceId),"settings.json"),System.Text.Json.JsonSerializer.Serialize(new V8Ci.Gui.Security.PolicySettings{Continuation=new(){ManagedStateRoots=new(){["default"]=state}}}));
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        Assert.Contains(plan.Files,file=>file.SourcePath==Path.Combine(Source,"runner.yaml"));
        var targetState=Path.Combine(State,"service","continuation",ProjectCopy.Hash(request.Target.Id),"state");
        Assert.Contains(targetState,plan.Directories);
        Assert.True((await new ProjectCopyTransaction(State).CommitAsync(plan,default)).Success);
        Assert.True(Directory.Exists(targetState));
        Assert.DoesNotContain(state,File.ReadAllText(Path.Combine(State,"security","policies",ProjectCopy.Hash(request.Target.Id),"settings.json")));
    }
    [Fact]
    public async Task ReparsePointSettingsAreRejectedBeforeCanonicalization()
    {
        var request=Request();var external=Path.Combine(root,"outside");Directory.CreateDirectory(external);
        Put(Path.Combine(external,"runner.yaml"),"workPath: work\n");
        var junction=Path.Combine(Source,"linked");
        using var process=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"cmd.exe"))
        {ArgumentList={"/c","mklink","/J",junction,external},UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true})!;
        await process.WaitForExitAsync();Assert.Equal(0,process.ExitCode);
        try
        {
            Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\nproject: linked/runner.yaml\n");
            await Assert.ThrowsAsync<IOException>(()=>new ProjectCopy(State).PrepareAsync(request,default));
            Assert.False(File.Exists(request.TargetConfigurationPath));
        }
        finally{Directory.Delete(junction);}
    }

    [Fact]
    public async Task ReadonlyDestinationDoesNotClaimSuccessOrCreateReport()
    {
        var request=Request();Put(request.TargetConfigurationPath,"before");Put(Path.Combine(Source,"v8ci.yaml"),"version: 2\n");
        var plan=await new ProjectCopy(State).PrepareAsync(request,default);
        File.SetAttributes(request.TargetConfigurationPath,FileAttributes.ReadOnly);
        try
        {
            var result=await new ProjectCopyTransaction(State).CommitAsync(plan,default);
            Assert.False(result.Success);Assert.Null(result.ReportPath);
            Assert.Equal("before",File.ReadAllText(request.TargetConfigurationPath));
            Assert.False(File.Exists(Path.Combine(Target,"v8-ci-transfer-report.md")));
        }
        finally{File.SetAttributes(request.TargetConfigurationPath,FileAttributes.Normal);}
    }
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
}
