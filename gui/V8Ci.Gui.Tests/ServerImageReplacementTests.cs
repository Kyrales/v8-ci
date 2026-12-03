using System.IO;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerImageReplacementTests
{
    [Fact]
    public void SharedDirectTagCanBeReplacedAndAllMatchingSelectionsFollowVerifiedId()
    {
        var first=new LocalProjectKey("first",Path.Combine(Path.GetTempPath(),"first.yaml"));
        var copy=new LocalProjectKey("copy",Path.Combine(Path.GetTempPath(),"copy.yaml"));
        const string reference="local/project:8.5.1.1621_2026.2.2_1cd";
        var oldId="sha256:"+new string('a',64);
        var newId="sha256:"+new string('b',64);
        var server=ServerRunImages.WithSelection(new(),first,reference,oldId);
        server=ServerRunImages.WithApproval(server,first,new(reference,oldId,[],false),true);
        server=ServerRunImages.WithSelection(server,copy,"docker.io/"+reference,oldId);
        server=ServerRunImages.WithSelection(server,copy with{ProjectId="unrelated"},"other:tag",oldId);
        var scoped=ServerProjectProfiles.ForProject(server,first);
        ServerProjectProfiles.RequireUnsharedBuildTarget(scoped,reference);
        var retained=server with{ProjectBindings=new(){[ServerProjectProfiles.Key(first)]=new(){["WorkingImage"]=reference}}};
        // LegacyProfile carries the whole root store; it must not re-import the current project's bindings as foreign.
        ServerProjectProfiles.RequireUnsharedBuildTarget(ServerProjectProfiles.ForProject(retained,first),reference);
        var state=new RemoteImageBuildState(Guid.NewGuid(),"succeeded","complete",reference,newId,null,null,"0.11.3","",true);
        var updated=ServerRunImages.WithVerifiedReplacement(scoped,state,reference);
        Assert.Equal(newId,ServerRunImages.Direct(updated,first)!.Id);
        Assert.Equal(newId,ServerRunImages.Direct(updated,copy)!.Id);
        Assert.Equal("docker.io/"+reference,ServerRunImages.Direct(updated,copy)!.Reference);
        Assert.Equal(oldId,ServerRunImages.Direct(updated,copy with{ProjectId="unrelated"})!.Id);
        Assert.Empty(updated.ImageApprovals[ServerProjectProfiles.Key(first)]);
        Assert.Equal(oldId,ServerRunImages.Direct(ServerRunImages.WithVerifiedReplacement(scoped,state with{Verified=false},reference),first)!.Id);
        Assert.Equal(oldId,ServerRunImages.Direct(ServerRunImages.WithVerifiedReplacement(scoped,state with{Reference="other:candidate"},reference),first)!.Id);
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store=new ServerProfileStore(root);store.Save([server]);
            store.UpdateConnected(store.Load(first).Single(),first,current=>ServerRunImages.WithVerifiedReplacement(current,state,reference));
            Assert.Equal(newId,ServerRunImages.Direct(store.Load(copy).Single(),copy)!.Id);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void SharedProviderManagedTagStillRequiresItsOwnCoordinatedMaintenance()
    {
        var first=new LocalProjectKey("first",Path.Combine(Path.GetTempPath(),"first.yaml"));
        var copy=first with{ProjectId="other"};
        var root=new ServerProfile{ProjectBindings=new(){[ServerProjectProfiles.Key(copy)]=new(){["CiProvider"]="GitLab",["WorkingImage"]="local/project:tag"}}};
        Assert.Throws<IOException>(()=>ServerProjectProfiles.RequireUnsharedBuildTarget(ServerProjectProfiles.ForProject(root,first),"docker.io/local/project:tag"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedDirectBuildDoesNotPermanentlyOwnSharedFinalTag(bool local)
    {
        var first=new LocalProjectKey("first",Path.Combine(Path.GetTempPath(),"first.yaml"));
        var other=first with{ProjectId="other"};
        var inputs=new RemoteImageInputs{TargetRepository="local/project",PlatformVersion="8.5.1.1621",Edt=null};
        var profile=ServerProjectProfiles.ForProject(new(){Host="test"},first);
        profile=local?profile with{LocalImageDelivery=new(Guid.NewGuid(),first,profile.Host,22,"","",null,null,null,"prepare"){Inputs=inputs}}
            :profile with{ImageOperationId=Guid.NewGuid(),PendingImageInputs=inputs};
        var root=ServerProjectProfiles.Persist(profile,null);
        ServerProjectProfiles.RequireUnsharedBuildTarget(ServerProjectProfiles.ForProject(root,other),"local/project:8.5.1.1621_no-edt_dt");
    }

    [Fact]
    public async Task ReplacementLeaseOrdersCanonicalAliasesAcrossGuiInstances()
    {
        var profile=new ServerProfile{Host="test-"+Guid.NewGuid().ToString("N")};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first=await ServersView.AcquireServerTagLeaseAsync(profile,"local/project:tag",timeout.Token);
        var second=ServersView.AcquireServerTagLeaseAsync(profile,"docker.io/local/project:tag",timeout.Token);
        Assert.False(second.IsCompleted);
        await first.DisposeAsync();
        await using var acquired=await second;
    }
}
