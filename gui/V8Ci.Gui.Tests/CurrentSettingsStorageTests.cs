using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Tests;

public sealed class StorageAcceptanceFactAttribute : FactAttribute
{
    public StorageAcceptanceFactAttribute()
    { if(Environment.GetEnvironmentVariable("V8_CI_STORAGE_ACCEPTANCE") != "1") Skip="Opt-in current-PC settings verification"; }
}
public sealed class CurrentSettingsStorageTests
{
    [StorageAcceptanceFact]
    public async Task CurrentProjectsAndProtectedValuesLoadThroughDefaultStores()
    {
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var legacy=Path.Combine(local,"v8-ci-gui");
        var projects=new ProjectCatalog();Assert.Null(projects.LoadDiagnostic);Assert.NotEmpty(projects.Projects);
        var selection=new ProjectConfigurationPaths(null);
        foreach(var project in projects.Projects)
        {
            var config=selection.Get(project);
            var before=await DocumentSet.LoadAsync(project,config,default);
            var after=await DocumentSet.LoadAsync(project,config,default);
            var oldEnv=await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(before,Path.Combine(legacy,"environments"),default);
            var nextEnv=await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(after,null,default);
            Assert.Equal(oldEnv.Source,nextEnv.Source);Assert.Equal(oldEnv.PlainPath,nextEnv.PlainPath);
            Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(await oldEnv.CreateSnapshotAsync(new Dictionary<string,string>(),[])),
                JsonSerializer.SerializeToNode(await nextEnv.CreateSnapshotAsync(new Dictionary<string,string>(),[]))),"Environment values differ after migration");
            var oldBuild=await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(before,Path.Combine(legacy,"build-environments"),default,useProjectPlainFile:false);
            var nextBuild=await V8Ci.Gui.Security.BuildEnvironmentWorkspace.LoadAsync(after,null,default);
            Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(await oldBuild.CreateSnapshotAsync(new Dictionary<string,string>(),[])),
                JsonSerializer.SerializeToNode(await nextBuild.CreateSnapshotAsync(new Dictionary<string,string>(),[]))),"Build environment values differ after migration");
            var oldPolicy=await V8Ci.Gui.Security.PolicyWorkspace.LoadAsync(before,oldEnv,Path.Combine(legacy,"policies"),default);
            var nextPolicy=await V8Ci.Gui.Security.PolicyWorkspace.LoadAsync(after,nextEnv,null,default);
            Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(oldPolicy.Settings),JsonSerializer.SerializeToNode(nextPolicy.Settings)),"Policy settings differ after migration");
            Assert.Equal(oldPolicy.Diagnostic,nextPolicy.Diagnostic);
            Assert.Equal(oldPolicy.IsTrusted,nextPolicy.IsTrusted);
            var key=new LocalProjectKey(project.Id,config);
            var localImages=new LocalImageSettingsStore();_ = localImages.Read(key);
            _ = await localImages.ReadBasePasswordAsync(key);
        }
        using var oldRegistry=new OperationRegistry(Path.Combine(legacy,"operations"));
        using var newRegistry=new OperationRegistry();Assert.Null(newRegistry.Diagnostic);
        foreach(var record in oldRegistry.Records)
            Assert.True(oldRegistry.ReadSensitiveValues(record.Id).SequenceEqual(newRegistry.ReadSensitiveValues(record.Id)),"Protected operation values differ after migration");
        var oldSecrets=new V8Ci.Gui.Security.SecretStore(Path.Combine(legacy,"secrets"));
        var oldServers=new ServerProfileStore(secrets:oldSecrets);
        var nextServers=new ServerProfileStore();
        foreach(var server in nextServers.Load())
            Assert.True(await oldServers.ReadCredential(server)==await nextServers.ReadCredential(server),"Server credentials differ after migration");
    }

    [StorageAcceptanceFact]
    public void CurrentSettingsPreviewAndOptionalMigrationPreserveAllStores()
    {
        var profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var home=Path.Combine(profile,".v8-ci");
        var preview=Path.Combine(Path.GetTempPath(),"v8-ci-storage-preview-"+Guid.NewGuid().ToString("N"));
        var profiles=new ServerProfileStore(home).Load();
        var projects=File.ReadAllText(Path.Combine(local,"v8-ci-gui","projects.json"));
        var operations=new OperationRegistry(Path.Combine(local,"v8-ci-gui","operations"));
        var oldRecords=operations.Records.ToArray();operations.Dispose();
        StorageMigration.Migrate(profile,local,destination:preview);
        Verify(preview);
        if(Environment.GetEnvironmentVariable("V8_CI_STORAGE_APPLY") == "1")
        {
            StorageMigration.Migrate(profile,local);
            Verify(home);
            Assert.Equal(JsonSerializer.Deserialize<string[]>(projects),new ProjectCatalog().Projects.Select(p=>p.RepositoryPath));
            Assert.Equal(profiles.Count,new ServerProfileStore().Load().Count);
            using var registry=new OperationRegistry();Assert.Null(registry.Diagnostic);Assert.Equal(oldRecords.Length,registry.Records.Count);
            StorageMigration.Migrate(profile,local);
            File.WriteAllText(Path.Combine(home,"service","migration-v1","verification.json"),JsonSerializer.Serialize(new{VerifiedUtc=DateTimeOffset.UtcNow,Projects=new ProjectCatalog().Projects.Count,Servers=profiles.Count,Operations=oldRecords.Length,Preview=preview},SettingsJson.Options));
        }
        void Verify(string target)
        {
            Assert.Equal(JsonSerializer.Deserialize<string[]>(projects),JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(target,"projects.json"))));
            var migratedProfiles=new ServerProfileStore(target).Load();
            // Every server property and embedded ProjectBindings identity must remain identical on this PC.
            Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(profiles),JsonSerializer.SerializeToNode(migratedProfiles)));
            using var records=new OperationRegistry(Path.Combine(target,"service","operations"));
            Assert.Null(records.Diagnostic);Assert.Equal(oldRecords.Select(r=>r.Id).Order(),records.Records.Select(r=>r.Id).Order());
            var manifest=JsonSerializer.Deserialize<MigrationManifest>(File.ReadAllText(Path.Combine(target,"service","migration-v1","manifest.json")))!;
            foreach(var file in manifest.Files)
            {
                Assert.Equal(file.DesiredHash,StorageMigration.FileHash(file.Target));
                Assert.Equal(file.SourceHash,StorageMigration.FileHash(file.Backup));
                if(Path.GetFileName(file.Source)=="environment.bin")
                {
                    var original=new ConfigurationDocument(file.Source,DocumentRole.ProtectedEnvironment,File.ReadAllBytes(file.Backup));
                    var migrated=new ConfigurationDocument(file.Target,DocumentRole.ProtectedEnvironment,File.ReadAllBytes(file.Target));
                    Assert.True(JsonNode.DeepEquals(JsonNode.Parse(original.Draft),JsonNode.Parse(migrated.Draft)));
                }
                if(file.Source.Contains(Path.DirectorySeparatorChar+"secrets"+Path.DirectorySeparatorChar)||file.Source.EndsWith(".secrets"))
                    Assert.Equal(File.ReadAllBytes(file.Backup),File.ReadAllBytes(file.Target));
            }
            // Simulate clearing the complete disposable cache and reopening persisted stores.
            if (!target.Equals(home,StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(Path.Combine(target,"cache"));File.WriteAllText(Path.Combine(target,"cache","disposable"),"cache");
                Directory.Delete(Path.Combine(target,"cache"),true);
            }
            Assert.Equal(profiles.Count,new ServerProfileStore(target).Load().Count);
            Assert.NotEmpty(File.ReadAllText(Path.Combine(target,"projects.json")));
            foreach(var file in manifest.Files)Assert.Equal(file.DesiredHash,StorageMigration.FileHash(file.Target));
        }
    }
}
