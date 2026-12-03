using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDistributionCleanupTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task ServerPolicyClearsAllFinishedProjectPathsAndDefersForAnActiveProject(bool active,bool retainedCompletion)
    {
        var directory=Directory.CreateTempSubdirectory("server-retention-").FullName;
        try
        {
            var store=new ServerProfileStore(directory);
            var root=new ServerProfile{Host="test",DoNotStoreDistributions=true};
            store.Save([root]);
            var first=new LocalProjectKey("first",Path.Combine(directory,"first.yaml"));
            var second=new LocalProjectKey("second",Path.Combine(directory,"second.yaml"));
            var ssh=new CleanupSsh{RetainedCompletion=retainedCompletion};
            var inputs=new RemoteImageInputs{Platform=new(@"C:\platform.run"),Edt=new(@"C:\edt.tar.gz"),EdtVersion="2026.2.2",Base=new(@"C:\base.dt")};
            var saved=new ServerImageBuild(ssh,root).Describe(Guid.NewGuid(),inputs).Promote(inputs);
            var old=new ServerImageBuild(ssh,root).Describe(Guid.NewGuid(),inputs with{PlatformVersion="8.3.27.1859"})
                .Promote(inputs with{PlatformVersion="8.3.27.1859"});
            var connected=store.UpdateConnected(root,first,current=>current with{ImageInputs=saved});
            store.UpdateConnected(root,second,current=>current with{ImageInputs=saved,DistributionCleanupInputs=[old],ImageOperationId=active||retainedCompletion?Guid.NewGuid():null});

            await ServerDistributionCleanup.RunAsync(ssh,store,connected,"local/project:tag","sha256:"+new string('a',64),default);

            foreach(var project in new[]{first,second})
            {
                var remaining=store.Load(project).Single().ImageInputs!;
                Assert.Equal(saved.Base,remaining.Base);
                Assert.Equal(active?saved.Platform.ExistingServerPath:null,remaining.Platform.ExistingServerPath);
                Assert.Equal(active?saved.Edt!.ExistingServerPath:null,remaining.Edt!.ExistingServerPath);
                Assert.Equal(active?saved.RunnerServerPath:null,remaining.RunnerServerPath);
            }
            Assert.Equal(!active,ssh.Removed);
            Assert.Equal(active?1:0,store.Load(second).Single().DistributionCleanupInputs.Length);
            if(active)Assert.NotNull(store.Load(second).Single().ImageOperationId);
        }
        finally{Directory.Delete(directory,true);}
    }

    private sealed class CleanupSsh:IServerSsh
    {
        internal bool Removed;
        internal bool RetainedCompletion;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(command.Contains("tail -c",StringComparison.Ordinal))return Task.FromResult(RetainedCompletion
                ?new ServerCommandResult(0,"local/project:8.5.1.1621_no-edt_dt\nsucceeded\tcomplete\tsha256:"+new string('a',64)+"\t-\t-\t-\n","")
                :new ServerCommandResult(44,"",""));
            if(command.Contains("rm -f --",StringComparison.Ordinal))Removed=true;
            return Task.FromResult(new ServerCommandResult(0,"",""));
        }
        public Task UploadAsync(Stream source,string target,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
