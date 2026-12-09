using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteImageFinalizationTests
{
    private static readonly Guid Operation=Guid.Parse("41eec743-44ce-461d-8b79-12a95b080b26");
    private static readonly string Image="sha256:"+new string('a',64);
    private static readonly string Commit=new('b',40);
    private static readonly RemoteImageInputs Inputs=new(){Base=new("base.dt"),Platform=new("platform.run"),Edt=null};

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalizationReplacesSharedDirectTagButPreservesProviderMaintenanceGuard(bool direct)
    {
        var a=new LocalProjectKey("a",Path.Combine(Path.GetTempPath(),"a.yaml"));
        var b=new LocalProjectKey("b",Path.Combine(Path.GetTempPath(),"b.yaml"));
        const string reference="local/v8-ci:8.5.1.1522_no-edt_dt";
        var raw=new ServerProfile();
        if(direct)raw=ServerRunImages.WithSelection(raw,a,reference,Image);
        else raw=ServerProjectProfiles.Persist(ServerProjectProfiles.ForProject(raw,a) with {WorkingImage=reference},raw);
        var ssh=new FakeSsh();var builder=new ServerImageBuild(ssh,ServerProjectProfiles.ForProject(raw,b));
        var candidate=(await builder.GetStatusAsync(Operation,default))!;
        if(direct)
        {
            var result=await builder.FinalizeAsync(candidate,Inputs,default);
            Assert.True(result.Verified);
            Assert.Equal(reference,result.Reference);
            Assert.Single(ssh.Scripts);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(()=>builder.FinalizeAsync(candidate,Inputs,default));
            Assert.Empty(ssh.Scripts);
        }
    }

    [Fact]
    public async Task VerifiedCandidateGetsCompositeTagAndRepeatIsReadOnly()
    {
        var ssh=new FakeSsh();var builder=new ServerImageBuild(ssh,new());
        var candidate=await builder.GetStatusAsync(Operation,default);
        Assert.True(candidate!.Verified);
        var final=await builder.FinalizeAsync(candidate,Inputs,default);
        Assert.Equal("local/v8-ci:8.5.1.1522_no-edt_dt",final.Reference);
        Assert.True(final.Verified);
        Assert.Single(ssh.Scripts);
        Assert.DoesNotContain("\r",ssh.Scripts[0]);
        Assert.Contains("docker_cmd tag \"$expected\" \"$target\"",ssh.Scripts[0]);
        Assert.Contains("if [[ -n $old ]]; then docker_cmd tag \"$old\" \"$target\"",ssh.Scripts[0]);
        Assert.Contains("trap restore EXIT",ssh.Scripts[0]);
        Assert.Contains("exec 6</run/v8-ci-docker-update.lock",ssh.Scripts[0]);
        Assert.Contains("flock -s 6",ssh.Scripts[0]);
        Assert.Contains("mv -f -- \"$op/finalized.tmp\" \"$op/finalized\"",ssh.Scripts[0]);
        Assert.DoesNotContain("mv -f -- \"$op/reference.tmp\"",ssh.Scripts[0]);
        Assert.DoesNotContain("docker_cmd push",ssh.Scripts[0]);
        Assert.DoesNotContain("buildx imagetools inspect",ssh.Scripts[0]);
        Assert.Null(final.Digest);
        Assert.False(final.IsActivationEligible);
        await builder.FinalizeAsync(final,Inputs,default);
        Assert.Single(ssh.Scripts);
    }

    [Fact]
    public async Task FinalizationRemovesUntaggedReplacedOldImageAfterCommitAndProtectsDigestPins()
    {
        var pinnedId = "sha256:" + new string('c', 64);
        var otherKey = new LocalProjectKey("other", Path.Combine(Path.GetTempPath(), "other-pinned.yaml"));
        var profile = ServerRunImages.WithSelection(new(), otherKey, "local/v8-ci@sha256:" + new string('d', 64), pinnedId);
        var ssh = new FakeSsh();
        var builder = new ServerImageBuild(ssh, profile);
        var candidate = (await builder.GetStatusAsync(Operation, default))!;
        var final = await builder.FinalizeAsync(candidate, Inputs, default);
        Assert.True(final.Verified);
        var script = Assert.Single(ssh.Scripts);
        var commitIndex = script.IndexOf("mv -f -- \"$op/finalized.tmp\" \"$op/finalized\"", StringComparison.Ordinal);
        var trapClearIndex = script.LastIndexOf("trap - EXIT", StringComparison.Ordinal);
        var backupRmIndex = script.LastIndexOf("docker_cmd image rm --no-prune -- \"$backup\"", StringComparison.Ordinal);
        var oldRmIndex = script.IndexOf("docker_cmd image rm --no-prune -- \"$old\"", StringComparison.Ordinal);
        Assert.True(commitIndex > 0 && trapClearIndex > commitIndex && backupRmIndex > trapClearIndex && oldRmIndex > backupRmIndex, script);
        Assert.Contains("{{if .RepoTags}}{{len .RepoTags}}{{else}}0{{end}}", script);
        Assert.Contains(pinnedId, script);
    }
    [Fact]
    public async Task LegacyBareCandidateKeepsOriginalRepositoryAfterDestinationWasChanged()
    {
        var ssh=new FakeSsh { Repository="v8-ci-remote" };
        var builder=new ServerImageBuild(ssh,new() { Registry="new.example", ImageRepository="new/project" });
        var candidate=(await builder.GetStatusAsync(Operation,default))!;
        var final=await builder.FinalizeAsync(candidate,Inputs,default);
        Assert.Equal("v8-ci-remote:8.5.1.1522_no-edt_dt",final.Reference);
        Assert.DoesNotContain("docker_cmd push",Assert.Single(ssh.Scripts));
    }

    [Fact]
    public void PinnedRollbackDigestDoesNotGetParsedAsATag()
    {
        var digest="sha256:"+new string('b',64);
        var image=new ServerImage("registry.example:5000/ci@"+digest,"id",["registry.example:5000/ci@"+digest],true);
        Assert.Equal(digest,V8Ci.Gui.Views.ServersView.DigestFor(image));
    }
    [Fact]
    public async Task UnverifiedCandidateNeverReplacesOldTag()
    {
        var ssh=new FakeSsh();var builder=new ServerImageBuild(ssh,new());
        var candidate=(await builder.GetStatusAsync(Operation,default))! with {Verified=false};
        await Assert.ThrowsAsync<IOException>(()=>builder.FinalizeAsync(candidate,Inputs,default));
        Assert.Empty(ssh.Scripts);
    }
    [Fact]
    public async Task FailedPublicationKeepsCandidateAndConfirmsRestoration()
    {
        var ssh=new FakeSsh{Restore=true};var builder=new ServerImageBuild(ssh,new());
        var candidate=(await builder.GetStatusAsync(Operation,default))!;
        var result=await builder.FinalizeAsync(candidate,Inputs,default);
        Assert.Equal(candidate.Reference,result.Reference);
        Assert.Contains("восстановлен",result.Log);
    }
    [Fact]
    public async Task LostResponseDoesNotClaimSuccess()
    {
        var ssh=new FakeSsh{LostResponse=true};var builder=new ServerImageBuild(ssh,new());
        var candidate=(await builder.GetStatusAsync(Operation,default))!;
        await Assert.ThrowsAsync<TimeoutException>(()=>builder.FinalizeAsync(candidate,Inputs,default));
    }
    [Fact]
    public async Task VerifiedFinalizedRecoveryUpdatesSharedSelectionsWithoutRetagging()
    {
        await Sta.RunAsync(async()=>
        {
            var first=new LocalProjectKey("first",Path.Combine(Path.GetTempPath(),"first.yaml"));
            var other=first with{ProjectId="copy"};
            const string target="local/v8-ci:8.5.1.1522_no-edt_dt";
            var old="sha256:"+new string('d',64);
            var profile=ServerRunImages.WithSelection(new(){Host="recovery-"+Guid.NewGuid().ToString("N")},first,target,old);
            profile=ServerRunImages.WithSelection(profile,other,target,old);
            var ssh=new FakeSsh{Finalized=true};
            var before=(await new ServerImageBuild(ssh,profile).GetStatusAsync(Operation,default))!;
            var view=new V8Ci.Gui.Views.ServersView();
            var method=typeof(V8Ci.Gui.Views.ServersView).GetMethod("FinalizeImageCandidateAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
            ServerProfile Update(Func<ServerProfile,ServerProfile> change)=>profile=change(profile);
            var task=(Task<(ServerProfile Profile,RemoteImageBuildState State)>)method.Invoke(view,
                [profile,ssh,Inputs,before,(Func<Func<ServerProfile,ServerProfile>,ServerProfile>)Update,CancellationToken.None])!;
            var result=await task;
            Assert.True(result.State.Verified);
            Assert.Equal(Image,ServerRunImages.Direct(profile,first)!.Id);
            Assert.Equal(Image,ServerRunImages.Direct(profile,other)!.Id);
            Assert.Empty(ssh.Scripts);
        });
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeptRunnerContentProofSurvivesVerificationAndFinalization(bool knownCommit)
    {
        var hash=new string('c',64);
        var ssh=new FakeSsh{RunnerHash=hash,UnknownCommit=!knownCommit};
        var builder=new ServerImageBuild(ssh,new());
        var candidate=(await builder.GetStatusAsync(Operation,default))!;
        Assert.True(candidate.Verified);Assert.Equal(hash,candidate.RunnerSha256);
        Assert.Equal(knownCommit?Commit:null,candidate.RunnerCommit);
        var final=await builder.FinalizeAsync(candidate,Inputs,default);
        Assert.True(final.Verified);Assert.Equal(hash,final.RunnerSha256);
        Assert.Contains("'"+hash+"'",Assert.Single(ssh.Scripts));
        Assert.All(ssh.Commands,item=>Assert.Contains("v8-ci.runner-sha256",item));
    }
    private sealed class FakeSsh : IServerSsh
    {
        public bool Finalized;
        public bool Restore,LostResponse;
        public bool UnknownCommit;
        public string? RunnerHash;
        public string Repository="local/v8-ci";
        public readonly List<string> Scripts=[];
        public readonly List<string> Commands=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(command.Contains("image inspect"))Commands.Add(command);
            if(command=="bash -s")
            {
                Scripts.Add(standardInput!);
                if(LostResponse) throw new TimeoutException();
                Finalized=!Restore;
                if(Environment.GetEnvironmentVariable("V8_CI_FINALIZE_SCRIPT_DIR") is { } output)
                {Directory.CreateDirectory(output);File.WriteAllText(Path.Combine(output,"finalize.sh"),standardInput);}
                return Task.FromResult(new ServerCommandResult(0,Restore?"restored":"published",""));
            }
            if(command.Contains("head -c 2048",StringComparison.Ordinal))
            {
                var reference=Repository+":"+(Finalized?"8.5.1.1522_no-edt_dt":Operation.ToString("N"));
                return Task.FromResult(new ServerCommandResult(0,$"{reference}\nsucceeded\tcomplete\t{Image}\t-\t{(UnknownCommit?"-":Commit)}\t0.12.0{(RunnerHash is {} hash?"\t"+hash:"")}\nlog",""));
            }
            return Task.FromResult(new ServerCommandResult(0,"",""));
        }
        public Task UploadAsync(Stream source,string target,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
