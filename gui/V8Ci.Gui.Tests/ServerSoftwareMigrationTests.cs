using System.IO;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerSoftwareMigrationTests : IDisposable
{
    private readonly string directory=Directory.CreateTempSubdirectory("software-migration-").FullName;
    private static readonly string Hash=new('a',64);

    [Fact]
    public void MigrationJournalIdentityIsStableForStoreAndDistinctForOtherStore()
    {
        var first=new ServerProfileStore(directory).SoftwareMigrationClientIdentity();
        Assert.Equal(first,new ServerProfileStore(directory).SoftwareMigrationClientIdentity());
        Assert.NotEqual(first,new ServerProfileStore(Path.Combine(directory,"other")).SoftwareMigrationClientIdentity());
        Assert.Matches("^[0-9a-f]{64}$",first);
    }

    [Fact]
    public async Task SavesAllProjectAndLegacyReferencesBeforeUnlinkAndPreservesBase()
    {
        var store=new ServerProfileStore(directory);
        var profile=new ServerProfile{Host="example.test"};
        var inputs=Legacy(profile);
        profile=profile with{ImageInputs=inputs,DistributionCleanupInputs=[inputs]};
        store.Save([profile]);
        var project=new LocalProjectKey("peer",Path.Combine(directory,"peer.yaml"));
        store.UpdateConnected(profile,project,current=>current with{ImageInputs=inputs,DistributionCleanupInputs=[inputs]});
        var migration=new SoftwareInputMigration(inputs.Platform.ExistingServerPath!,ServerImageBuild.SharedSoftwarePath("platform",inputs.PlatformVersion,Hash),Hash,123);
        var ssh=new MigrationSsh([migration]);
        ssh.OnCleanup=()=>
        {
            Assert.True(ssh.CatalogCalls>0);
            foreach(var saved in new[]{store.Load().Single(),store.Load(project).Single()})
            {
                Assert.Equal(migration.Destination,saved.ImageInputs!.Platform.ExistingServerPath);
                Assert.Equal(inputs.Base,saved.ImageInputs.Base);
                Assert.Equal(Hash,saved.ImageInputs.Platform.ContentSha256);
                Assert.Equal(migration.Destination,saved.DistributionCleanupInputs.Single().Platform.ExistingServerPath);
            }
        };
        await ServerSoftwareMigration.RunAsync(ssh,store,profile,default);
        Assert.Equal(2,ssh.Calls);
    }

    [Fact]
    public async Task InterruptedLocalSaveRetainsLegacyLinksAndRetryCompletes()
    {
        var store=new ServerProfileStore(directory);
        var profile=new ServerProfile{Host="example.test"};
        var inputs=Legacy(profile);
        profile=profile with{ImageInputs=inputs};store.Save([profile]);
        var migration=new SoftwareInputMigration(inputs.Platform.ExistingServerPath!,ServerImageBuild.SharedSoftwarePath("platform",inputs.PlatformVersion,Hash),Hash,123);
        var ssh=new MigrationSsh([migration]);
        ssh.OnPublish=()=>store.Save([profile with{ImageOperationId=Guid.NewGuid()}]);
        await Assert.ThrowsAsync<IOException>(()=>ServerSoftwareMigration.RunAsync(ssh,store,profile,default));
        Assert.Equal(1,ssh.Calls);
        Assert.Equal(inputs.Platform,store.Load().Single().ImageInputs!.Platform);
        store.Save([profile]);ssh.OnPublish=null;
        await ServerSoftwareMigration.RunAsync(ssh,store,profile,default);
        Assert.Equal(3,ssh.Calls);
        Assert.Equal(migration.Destination,store.Load().Single().ImageInputs!.Platform.ExistingServerPath);
    }

    [Fact]
    public async Task InterruptedUnlinkReplaysJournalEvenWhenAllReferencesAreAlreadyShared()
    {
        var store=new ServerProfileStore(directory);
        var profile=new ServerProfile{Host="example.test"};
        var inputs=Legacy(profile);profile=profile with{ImageInputs=inputs,PendingImageInputs=inputs};store.Save([profile]);
        var migration=new SoftwareInputMigration(inputs.Platform.ExistingServerPath!,ServerImageBuild.SharedSoftwarePath("platform",inputs.PlatformVersion,Hash),Hash,123);
        var ssh=new MigrationSsh([migration]){CleanupFails=true};
        await Assert.ThrowsAsync<IOException>(()=>ServerSoftwareMigration.RunAsync(ssh,store,profile,default));
        Assert.Equal(migration.Destination,store.Load().Single().ImageInputs!.Platform.ExistingServerPath);
        ssh.CleanupFails=false;
        await ServerSoftwareMigration.RunAsync(ssh,store,profile,default);
        Assert.Equal(4,ssh.Calls);
    }

    [Fact]
    public async Task UnknownPeerOperationLeavesOldPathsUntouched()
    {
        var store=new ServerProfileStore(directory);
        var profile=new ServerProfile{Host="example.test"};
        var inputs=Legacy(profile);profile=profile with{ImageInputs=inputs};store.Save([profile]);
        var peer=new LocalProjectKey("peer",Path.Combine(directory,"peer.yaml"));
        store.UpdateConnected(profile,peer,current=>current with{ImageOperationId=Guid.NewGuid()});
        var ssh=new MigrationSsh([]){StatusMissing=true};
        await ServerSoftwareMigration.RunAsync(ssh,store,profile,default);
        Assert.Equal(inputs,store.Load().Single().ImageInputs);
        Assert.Equal(1,ssh.Calls);
    }

    [Fact]
    public void RunnerAndEdtMigrateWhileLocalSourcesAndBaseRemain()
    {
        var inputs=new RemoteImageInputs{Base=new("base.dt","/srv/v8-ci/inputs/project/base/base.dt"),
            Platform=new("platform.run"),Edt=new("edt.tar.gz","/srv/v8-ci/inputs/project/edt/2026_2_2/edt.tar.gz"),
            RunnerServerPath="/srv/v8-ci/inputs/project/v8-runner/develop/v8-runner",RunnerRepository="https://example.test/runner.git",RunnerCommit=new('c',40)};
        var result=ServerProfileStore.Replace(inputs,[
            new(inputs.Edt!.ExistingServerPath!,ServerImageBuild.SharedSoftwarePath("edt","2026.2.2",Hash),Hash,10),
            new(inputs.RunnerServerPath!,ServerImageBuild.SharedSoftwarePath("v8-runner",inputs.RunnerCommit,Hash),Hash,20)]);
        Assert.Equal(inputs.Base,result.Base);Assert.Equal(inputs.Platform,result.Platform);
        Assert.Equal(inputs.Edt.LocalPath,result.Edt!.LocalPath);
        Assert.Equal(inputs.RunnerCommit,result.RunnerCommit);Assert.Equal(inputs.RunnerRepository,result.RunnerRepository);
        Assert.Equal(Hash,result.RunnerSha256);Assert.Equal(ServerImageBuild.SoftwareStorageScope,result.RunnerStorageScope);
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    public async Task TerminalCheckpointWithUnverifiedRetaggedImageDoesNotBlockMigration(string status)
    {
        var store=new ServerProfileStore(directory);
        var profile=new ServerProfile{Host="example.test",ImageOperationId=Guid.NewGuid()};
        var inputs=Legacy(profile);profile=profile with{ImageInputs=inputs,PendingImageInputs=inputs};store.Save([profile]);
        var migration=new SoftwareInputMigration(inputs.Platform.ExistingServerPath!,ServerImageBuild.SharedSoftwarePath("platform",inputs.PlatformVersion,Hash),Hash,123);
        var ssh=new MigrationSsh([migration]){TerminalStatus=status};
        await ServerSoftwareMigration.RunAsync(ssh,store,profile,default);
        Assert.Equal(migration.Destination,store.Load().Single().ImageInputs!.Platform.ExistingServerPath);
        Assert.Equal(profile.ImageOperationId,store.Load().Single().ImageOperationId);
        Assert.Equal(migration.Destination,store.Load().Single().PendingImageInputs!.Platform.ExistingServerPath);
        Assert.True(ssh.Cleaned);
    }

    private static RemoteImageInputs Legacy(ServerProfile profile)
    {
        var inputs=new RemoteImageInputs{Base=new("C:/base.dt"),Platform=new("C:/platform.run"),Edt=null};
        // A genuinely old readable path, rather than a newly promoted shared path.
        var projectHash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(profile.ProjectUrl??"")));
        return inputs with{Platform=inputs.Platform with{ExistingServerPath="/srv/v8-ci/platform/"+profile.Id.ToString("N")+"/"+projectHash+"/"+new string('1',32)+"/platform.run"}};
    }

    private sealed class MigrationSsh(SoftwareInputMigration[] migrations):IServerSsh
    {
        internal int Calls,CatalogCalls;
        internal bool CleanupFails,StatusMissing,Cleaned;
        internal string? TerminalStatus;
        internal Action? OnPublish,OnCleanup;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(command.Contains("\nprint(json.dumps(read_entries()))",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(0,"[]",""));
            if(command.Contains("\npublish(json.loads",StringComparison.Ordinal)||command.Contains("\nconsolidate()",StringComparison.Ordinal))
            {
                CatalogCalls++;
                return Task.FromResult(new ServerCommandResult(0,"",""));
            }
            if(command.StartsWith("# v8-ci-storage-locks",StringComparison.Ordinal)||command.StartsWith("# v8-ci-operation-path",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(0,"",""));
            Calls++;
            if(StatusMissing)return Task.FromResult(new ServerCommandResult(44,"",""));
            if(TerminalStatus is not null&&command.Contains("tail -c 65536",StringComparison.Ordinal))
                return Task.FromResult(new ServerCommandResult(0,"local/project:8.5.1.1522_no-edt_dt\n"+TerminalStatus+"\tcomplete\t-\t-\t-\t-\n",""));
            if(command.Contains("'publish'",StringComparison.Ordinal))
            {
                OnPublish?.Invoke();
                return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(migrations),""));
            }
            if(!command.Contains("'cleanup'",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(0,"",""));
            Cleaned=true;OnCleanup?.Invoke();
            return Task.FromResult(new ServerCommandResult(CleanupFails?1:0,"",CleanupFails?"lost connection":""));
        }
        public Task UploadAsync(Stream source,string target,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    public void Dispose()=>Directory.Delete(directory,true);
}
