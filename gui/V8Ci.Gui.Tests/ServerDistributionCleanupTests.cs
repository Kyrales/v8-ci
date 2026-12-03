using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDistributionCleanupTests
{
    [Theory]
    [InlineData(false,false,false)]
    [InlineData(true,false,false)]
    [InlineData(false,true,false)]
    [InlineData(false,false,true)]
    public async Task ServerPolicyClearsAllFinishedProjectPathsAndDefersForAnActiveProject(bool active,bool retainedCompletion,bool remoteActive)
    {
        var directory=Directory.CreateTempSubdirectory("server-retention-").FullName;
        try
        {
            var store=new ServerProfileStore(directory);
            var root=new ServerProfile{Host="test",DoNotStoreDistributions=true};
            var peer=new ServerProfile{Host=root.Host};
            var unrelated=new ServerProfile{Host="other.test"};
            store.Save([root,peer,unrelated]);
            var first=new LocalProjectKey("first",Path.Combine(directory,"first.yaml"));
            var second=new LocalProjectKey("second",Path.Combine(directory,"second.yaml"));
            var ssh=new CleanupSsh{RetainedCompletion=retainedCompletion,RemoteActive=remoteActive};
            var inputs=new RemoteImageInputs
            {
                Platform=new(@"C:\platform.run"){ContentSha256=new('a',64)},
                Edt=new(@"C:\edt.tar.gz"){ContentSha256=new('b',64)},EdtVersion="2026.2.2",
                Base=new(@"C:\base.dt"),RunnerSha256=new('c',64)
            };
            RemoteImageInputs Saved(ServerProfile profile,LocalProjectKey project,RemoteImageInputs composition)=>
                new ServerImageBuild(ssh,ServerProjectProfiles.ForProject(profile,project)).Describe(Guid.NewGuid(),composition).Promote(composition);
            var firstSaved=Saved(root,first,inputs);
            var secondSaved=Saved(peer,second,inputs);
            var unrelatedSaved=Saved(unrelated,second,inputs);
            var old=Saved(peer,second,inputs with{PlatformVersion="8.3.27.1859"});
            var connected=store.UpdateConnected(root,first,current=>current with{ImageInputs=firstSaved});
            store.UpdateConnected(peer,second,current=>current with{ImageInputs=secondSaved,DistributionCleanupInputs=[old],ImageOperationId=active||retainedCompletion?Guid.NewGuid():null});
            store.UpdateConnected(unrelated,second,current=>current with{ImageInputs=unrelatedSaved});

            await ServerDistributionCleanup.RunAsync(ssh,store,connected,"local/project:tag","sha256:"+new string('a',64),default);

            var deferred=active||remoteActive;
            foreach(var (project,profileId,saved) in new[]{(first,root.Id,firstSaved),(second,peer.Id,secondSaved)})
            {
                var remaining=store.Load(project).Single(item=>item.Id==profileId).ImageInputs!;
                Assert.Equal(saved.Base,remaining.Base);
                Assert.Equal(deferred?saved.Platform.ExistingServerPath:null,remaining.Platform.ExistingServerPath);
                Assert.Equal(deferred?saved.Edt!.ExistingServerPath:null,remaining.Edt!.ExistingServerPath);
                Assert.Equal(deferred?saved.RunnerServerPath:null,remaining.RunnerServerPath);
            }
            Assert.Equal(unrelatedSaved,store.Load(second).Single(item=>item.Id==unrelated.Id).ImageInputs);
            Assert.Equal(!deferred,ssh.Removed);
            Assert.Equal(deferred?1:0,store.Load(second).Single(item=>item.Id==peer.Id).DistributionCleanupInputs.Length);
            if(active)Assert.NotNull(store.Load(second).Single(item=>item.Id==peer.Id).ImageOperationId);
        }
        finally{Directory.Delete(directory,true);}
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task LinuxProbeDefersForOperationsFromAnotherClientAndUnknownState()
    {
        var template=DockerRecipeTemplate.Render("remote-distribution-idle.py",new Dictionary<string,string>(),false);
        var script="probe="+JsonSerializer.Serialize(template)+"\n"+"""
            import fcntl, subprocess, sys, tempfile
            from pathlib import Path

            with tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary) / 'ci-image-builds'
                operation = root / ('a'*32) / ('b'*64) / ('c'*32)
                def check(expected):
                    code = subprocess.run([sys.executable, '-c', probe, str(root)]).returncode
                    assert code == expected, (code, expected)

                check(0)
                operation.mkdir(parents=True)
                check(75)  # registration has not completed
                status = operation / 'status'
                for state in ('staging', 'running', 'unknown'):
                    status.write_text(state + '\ttransfer\t-\t-\t-\t-\n')
                    check(75)
                status.write_text('succeeded\tcomplete\t-\t-\t-\t-\n')
                with (operation / 'worker.lock').open('wb') as worker:
                    fcntl.flock(worker, fcntl.LOCK_EX)
                    check(75)
                check(0)
                status.write_text('succeeded')
                check(75)
                status.unlink()
                status.symlink_to('/dev/null')
                check(75)
            """;
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,await error);
    }

    private sealed class CleanupSsh:IServerSsh
    {
        internal bool Removed;
        internal bool RetainedCompletion;
        internal bool RemoteActive;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(command.Contains("# v8-ci-shared-distribution-sweep",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(RemoteActive?75:0,"[]",""));
            if(command.Contains("tail -c",StringComparison.Ordinal))return Task.FromResult(RetainedCompletion
                ?new ServerCommandResult(0,"local/project:8.5.1.1621_no-edt_dt\nsucceeded\tcomplete\tsha256:"+new string('a',64)+"\t-\t-\t-\n","")
                :new ServerCommandResult(44,"",""));
            if(command.Contains("rm -f --",StringComparison.Ordinal))
            {
                Assert.Contains("# v8-ci-distribution-removal",command);
                Assert.Contains("flock -x 7",command);
                Assert.Contains("ci-image-builds",command);
                if(RemoteActive)return Task.FromResult(new ServerCommandResult(75,"",""));
                Removed=true;
            }
            return Task.FromResult(new ServerCommandResult(0,"",""));
        }
        public Task UploadAsync(Stream source,string target,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
