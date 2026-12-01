using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using V8Ci.Gui.Storage;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Tests;

public sealed class UserStorageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "v8-ci-storage-test-" + Guid.NewGuid());
    private string Profile => Path.Combine(root, "profile");
    private string Local => Path.Combine(root, "local");
    private string Home => Path.Combine(Profile, ".v8-ci");
    private string Legacy => Path.Combine(Local, "v8-ci-gui");
    private void Put(string path, string value) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, value); }
    [Fact]
    public void MigrationPreservesValuesAndDoesNotReimportAfterCompletion()
    {
        var old = Path.Combine(Legacy, "projects.json");
        Put(old, JsonSerializer.Serialize(new[]{@"F:\Проекты\Тест"}));
        Put(Path.Combine(Home, "servers.json"), "[{\"Name\":\"Сервер\",\"ProjectBindings\":{\"[\\\"id\\\",\\\"F:\\\\CI\\\"]\":{}}}]");
        StorageMigration.Migrate(Profile, Local);
        var migrated = Path.Combine(Home, "projects.json");
        Assert.Contains("Проекты", File.ReadAllText(migrated));
        Assert.Equal(JsonSerializer.Deserialize<string[]>(File.ReadAllText(old)), JsonSerializer.Deserialize<string[]>(File.ReadAllText(migrated)));
        Put(migrated, "[]");
        StorageMigration.Migrate(Profile, Local);
        Assert.Equal("[]", File.ReadAllText(migrated));
        Assert.Contains("Сервер", File.ReadAllText(Path.Combine(Home,"servers.json")));
    }
    [Fact]
    public void ConflictLeavesExistingDataAndCanBeRetried()
    {
        Put(Path.Combine(Legacy,"projects.json"), "[\"old\"]");
        Put(Path.Combine(Home,"projects.json"), "[\"new\"]");
        Assert.Throws<IOException>(() => StorageMigration.Migrate(Profile, Local));
        Assert.Equal("[\"new\"]", File.ReadAllText(Path.Combine(Home,"projects.json")));
        File.Delete(Path.Combine(Home,"projects.json"));
        StorageMigration.Migrate(Profile, Local);
        Assert.Contains("old",File.ReadAllText(Path.Combine(Home,"projects.json")));
    }
    [Fact]
    public void ProtectedEnvironmentAndRecoveryUseIdenticalReprotectedBytes()
    {
        var old = Path.Combine(Legacy,"environments","project","environment.bin");
        var next = Path.Combine(Home,"preferences","environments","project","environment.bin");
        var repository = Path.Combine(Profile,"repo");
        Directory.CreateDirectory(repository);
        var project = V8Ci.Gui.Projects.ProjectCatalog.Resolve(repository).Id;
        Put(Path.Combine(Legacy,"projects.json"),JsonSerializer.Serialize(new[]{repository}));
        var config = Path.Combine(Profile,"repo","v8ci.yaml");
        var environment = new ConfigurationDocument(old,DocumentRole.ProtectedEnvironment,null);
        var before=environment.EncodeText("{\"Version\":1,\"ProjectId\":\""+project+"\",\"Entries\":[]}");
        var desired=environment.EncodeText("{\"Version\":1,\"ProjectId\":\""+project+"\",\"Entries\":[],\"DeclaredNames\":[\"X\"]}");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!); File.WriteAllBytes(old,before);
        var external=Path.Combine(Profile,"repo","settings.json");
        var externalBefore=Encoding.UTF8.GetBytes("{\"path\": "+JsonSerializer.Serialize(old)+"}");
        var externalDesired=Encoding.UTF8.GetBytes("{\"path\": "+JsonSerializer.Serialize(old)+",\"changed\":true}");
        Put(external,Encoding.UTF8.GetString(externalBefore));
        var package=new RecoveryPackage(1,project,config.ToUpperInvariant(),[
            new(old,DocumentRole.ProtectedEnvironment,before,desired),
            new(external,DocumentRole.DockerPreferences,externalBefore,externalDesired)]);
        var packet=ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(package),SHA256.HashData(Encoding.UTF8.GetBytes(project+"\0"+config.ToUpperInvariant())),DataProtectionScope.CurrentUser);
        var recovery=Path.Combine(Legacy,"backups","project","pending-test.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(recovery)!);File.WriteAllBytes(recovery,packet);
        StorageMigration.Migrate(Profile,Local);
        var data=File.ReadAllBytes(next);
        var decoded=new ConfigurationDocument(next,DocumentRole.ProtectedEnvironment,data);
        Assert.Contains("Entries",decoded.Draft);
        var migrated=ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(Home,"service","backups","project","pending-test.bin")),SHA256.HashData(Encoding.UTF8.GetBytes(project+"\0"+config.ToUpperInvariant())),DataProtectionScope.CurrentUser);
        var recovered=JsonSerializer.Deserialize<RecoveryPackage>(migrated)!;
        Assert.Equal(next,recovered.Files[0].Path);
        Assert.Equal(data,recovered.Files[0].Before);
        Assert.Equal(externalBefore,recovered.Files[1].Before);
        Assert.Equal(externalDesired,recovered.Files[1].Desired);
        Assert.Contains("DeclaredNames",new ConfigurationDocument(next,DocumentRole.ProtectedEnvironment,recovered.Files[0].Desired).Draft);
    }
    [Fact]
    public void SettingsJsonIsReadableWithoutChangingPathOrKeyValues()
    {
        var key=JsonSerializer.Serialize(new[]{"id",@"F:\Тест"});
        var values=new Dictionary<string,string>{{key,@"F:\Путь\файл"}};
        var text=JsonSerializer.Serialize(values,SettingsJson.Options);
        Assert.Contains("Путь",text); Assert.Contains('\n',text);
        Assert.Equal(values,JsonSerializer.Deserialize<Dictionary<string,string>>(text));
    }

    [Fact]
    public void InterruptedPublicationResumesAndDetectsForeignChanges()
    {
        Put(Path.Combine(Legacy,"projects.json"), "[\"a\"]");
        Put(Path.Combine(Home,"servers.json"), "[{\"Name\":\"Сервер\"}]");
        Assert.Throws<InvalidOperationException>(()=>StorageMigration.Migrate(Profile,Local,index=>throw new InvalidOperationException("power loss")));
        StorageMigration.Migrate(Profile,Local);
        Assert.Contains("Сервер",File.ReadAllText(Path.Combine(Home,"servers.json")));
        Assert.True(File.Exists(Path.Combine(Home,"service","migration-v1","complete.json")));
    }
    [Fact]
    public void InterruptedPublicationDoesNotOverwriteEditedDestination()
    {
        Put(Path.Combine(Legacy,"projects.json"), "[\"a\"]");
        Assert.Throws<InvalidOperationException>(()=>StorageMigration.Migrate(Profile,Local,index=>throw new InvalidOperationException("power loss")));
        Put(Path.Combine(Home,"projects.json"),"[\"edited\"]");
        Assert.Throws<IOException>(()=>StorageMigration.Migrate(Profile,Local));
        Assert.Contains("edited",File.ReadAllText(Path.Combine(Home,"projects.json")));
    }
    [Fact]
    public void MigrationPreservesCanonicalBindingKeysAndExternalPaths()
    {
        var key=JsonSerializer.Serialize(new[]{new string('a',64),@"F:\Проект\v8ci.yaml"});
        var original=JsonSerializer.Serialize(new[]{new {Name="Сервер",ProjectBindings=new Dictionary<string,object>{{key,new{LocalPath=@"F:\Внешний\base.dt",RemotePath="/srv/v8-ci"}}}}});
        Put(Path.Combine(Home,"servers.json"),original);
        StorageMigration.Migrate(Profile,Local);
        var migrated=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(Home,"servers.json")))!;
        Assert.NotNull(migrated[0]!["ProjectBindings"]![key]);
        Assert.Equal(@"F:\Внешний\base.dt",migrated[0]!["ProjectBindings"]![key]!["LocalPath"]!.GetValue<string>());
    }
    [Fact]
    public void ApprovedPolicyFollowsMovedRootsButModifiedPolicyDoesNotGainTrust()
    {
        var policy=Path.Combine(Legacy,"policies","project","host-policy.yaml");
        var state=Path.Combine(Legacy,"continuation","project","state");
        var yaml="# run profile: null\nschema: 1\nmount_roots: ["+JsonSerializer.Serialize(state)+"]\n";
        Put(policy,yaml);
        var hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(policy)));
        var trust=Path.Combine(Legacy,"policies","trust","approval.json");
        var bad=Path.Combine(Legacy,"policy-trust","modified.json");
        Put(trust,JsonSerializer.Serialize(new{Version=2,ProjectId="project",ContentHash=hash,PolicyPath=policy,Grants=new[]{new{Key="mount_roots",Value=JsonSerializer.Serialize(state)}}}));
        Put(bad,JsonSerializer.Serialize(new{Version=1,ProjectId="project",ContentHash=new string('0',64),PolicyPath=policy}));
        StorageMigration.Migrate(Profile,Local);
        var next=Path.Combine(Home,"security","policies","project","host-policy.yaml");
        Assert.StartsWith("# run profile: null\nschema: 1\nmount_roots: [",File.ReadAllText(next));
        Assert.Equal(yaml.Replace(JsonSerializer.Serialize(state),JsonSerializer.Serialize(Path.Combine(Home,"service","continuation","project","state"))),File.ReadAllText(next));
        var approval=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(Home,"security","policies","trust","approval.json")))!;
        Assert.Equal(next,approval["PolicyPath"]!.GetValue<string>());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(next))),approval["ContentHash"]!.GetValue<string>());
        Assert.Contains(Path.Combine(Home,"service","continuation").Replace("\\","\\\\"),approval["Grants"]![0]!["Value"]!.GetValue<string>());
        Assert.Contains(new string('0',64),File.ReadAllText(Path.Combine(Home,"security","policy-trust","modified.json")));
    }
    [Fact]
    public async Task SecretStoreRemainsDecryptableAndCacheIsDisposable()
    {
        var old=Path.Combine(Legacy,"secrets");
        var original=new V8Ci.Gui.Security.SecretStore(old);
        await original.SetAsync("project","TOKEN","не выводить");
        StorageMigration.Migrate(Profile,Local);
        var cache=Path.Combine(Home,"cache","downloads");Directory.CreateDirectory(cache);Put(Path.Combine(cache,"file"),"temporary");
        Directory.Delete(Path.Combine(Home,"cache"),true);
        var next=new V8Ci.Gui.Security.SecretStore(Path.Combine(Home,"security","secrets"));
        Assert.Equal("не выводить",await next.GetAsync("project","TOKEN"));
        StorageMigration.Migrate(Profile,Local);
    }

    [Fact]
    public void EmptyStateDirectoriesArePreserved()
    {
        var source=Path.Combine(Legacy,"continuation","project","state");
        Directory.CreateDirectory(source);
        StorageMigration.Migrate(Profile,Local);
        Assert.True(Directory.Exists(Path.Combine(Home,"service","continuation","project","state")));
    }

    [Fact]
    public async Task GeneratedPolicyRemainsExecutableAndTrustedAfterMigration()
    {
        var repository=Path.Combine(Profile,"repo");Directory.CreateDirectory(repository);
        Put(Path.Combine(repository,"v8ci.yaml"),"version: 2\ninfobase: {type: file, password: '${IB_PASSWORD}'}\npipelines: {ci: [v8.prepare, v8.cleanup]}\n");
        Put(Path.Combine(repository,"v8project.yaml"),"workPath: work\n");
        var project=V8Ci.Gui.Projects.ProjectCatalog.Resolve(repository);
        Put(Path.Combine(Legacy,"projects.json"),JsonSerializer.Serialize(new[]{repository}));
        var documents=await DocumentSet.LoadAsync(project,default);
        var environment=await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(documents,Path.Combine(Legacy,"environments"),default);
        var policy=await V8Ci.Gui.Security.PolicyWorkspace.LoadAsync(documents,environment,Path.Combine(Legacy,"policies"),default);
        var state=Path.Combine(Legacy,"continuation","project","state");Directory.CreateDirectory(state);
        policy.SetSettings(policy.Settings with {Manual=new(){MountRoots=[state]}});
        policy.Review=_=>Task.FromResult(V8Ci.Gui.Security.PolicyReviewChoice.Accept);
        Assert.True((await new SaveCoordinator(Path.Combine(Legacy,"backups")).SaveAsync(documents,new HashSet<string>(),default)).Success);
        Assert.True(policy.IsTrusted);
        StorageMigration.Migrate(Profile,Local);
        var reloaded=await DocumentSet.LoadAsync(project,default);
        var nextEnv=await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(reloaded,Path.Combine(Home,"preferences","environments"),default);
        var nextPolicy=await V8Ci.Gui.Security.PolicyWorkspace.LoadAsync(reloaded,nextEnv,Path.Combine(Home,"security","policies"),default);
        Assert.Null(nextPolicy.Diagnostic);
        Assert.True(nextPolicy.IsTrusted);
        await nextPolicy.RefreshSavedAsync(default);
        Assert.Null(nextPolicy.Diagnostic);
        Assert.True(nextPolicy.IsTrusted);
    }
    public void Dispose() { if(Directory.Exists(root))Directory.Delete(root,true); }
}
