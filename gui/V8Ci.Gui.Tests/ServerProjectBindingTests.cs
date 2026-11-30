using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerProjectBindingTests
{
    [Fact]
    public void PendingOperationInAnotherRepositoryBlocksEndpointReplacement()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store=new ServerProfileStore(root);store.Save([new(){Host="old.test"}]);
            var a=new LocalProjectKey("a",Path.Combine(root,"a.yaml"));var b=new LocalProjectKey("b",Path.Combine(root,"b.yaml"));
            var first=Assert.Single(store.Load(a)) with {PendingMaintenance=new("owner",12,false,"/srv/lock")};store.Save([first]);
            var second=Assert.Single(store.Load(b));
            var method=typeof(V8Ci.Gui.Views.ServersView).GetMethod("CanRebind",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
            Assert.False((bool)method.Invoke(null,[second])!);
            Assert.Throws<IOException>(()=>store.Save([second with {Host="new.test"}]));
            Assert.NotNull(Assert.Single(store.Load(a)).PendingMaintenance);
        }
        finally {Directory.Delete(root,true);}
    }

    [Fact]
    public void LegacyPendingOperationAlsoBlocksEndpointReplacement()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store=new ServerProfileStore(root);store.Save([new(){Host="old.test",PendingImageChange=new("old","id1","d1","next","id2","d2")}]);
            var scoped=Assert.Single(store.Load(new("a",Path.Combine(root,"a.yaml"))));
            Assert.Null(scoped.PendingImageChange);
            Assert.Throws<IOException>(()=>store.Save([scoped with {Host="new.test"}]));
            Assert.NotNull(Assert.Single(store.Load()).PendingImageChange);
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public void RepositoryBindingsNeverInheritLegacyOrOtherRepositorySettings()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store=new ServerProfileStore(root);
            var server=new ServerProfile {Host="example.test",Username="root",CiProvider="GitLab",ProjectUrl="https://gitlab/legacy",WorkingImage="legacy:tag",ImageOperationId=Guid.NewGuid()};
            store.Save([server]);
            var a=new LocalProjectKey("a",Path.Combine(root,"a.yaml"));var b=new LocalProjectKey("b",Path.Combine(root,"b.yaml"));
            var first=Assert.Single(store.Load(a));
            Assert.Equal("",first.CiProvider);Assert.Null(first.WorkingImage);Assert.Null(first.ImageOperationId);
            store.Save([first with {CiProvider="GitLab",ProjectUrl="https://gitlab/a",WorkingImage="a:tag",ImageOperationId=Guid.NewGuid()}]);
            var second=Assert.Single(store.Load(b));
            Assert.Equal("",second.CiProvider);Assert.Null(second.ProjectUrl);Assert.Null(second.WorkingImage);
            store.Save([second with {CiProvider="GitFlic",ProjectUrl="https://gitflic/b",WorkingImage="b:tag"}]);
            Assert.Equal("a:tag",Assert.Single(store.Load(a)).WorkingImage);
            Assert.Equal("b:tag",Assert.Single(store.Load(b)).WorkingImage);
            Assert.Equal("legacy:tag",Assert.Single(store.Load()).WorkingImage);
            Assert.Equal("root",Assert.Single(store.Load(a)).Username);
            var stale=first with {WorkingImage="a:new"};store.Save([stale]);
            Assert.Equal("b:tag",Assert.Single(store.Load(b)).WorkingImage);
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public void OtherRepositoryImagesRemainProtectedAndEndpointChangeDoesNotReuseBindings()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store=new ServerProfileStore(root);var server=new ServerProfile {Host="old.test",Username="root"};
            var another=server with {Id=Guid.NewGuid(),Host="second.test"};store.Save([server,another]);
            var a=new LocalProjectKey("a",Path.Combine(root,"a.yaml"));var b=new LocalProjectKey("b",Path.Combine(root,"b.yaml"));
            var rows=store.Load(a).ToArray();rows[0]=rows[0] with {WorkingImage="active:tag",RollbackImage="old:tag"};store.Save(rows);
            var selected=store.Load(b)[0];
            Assert.True(ServerRunImages.IsProtected(selected,new("active:tag","sha256:x",[],true)));
            Assert.True(ServerRunImages.IsProtected(selected,new("old:tag","sha256:y",[],true)));
            Assert.Null(store.Load(a)[1].WorkingImage);
            var changed=selected with {Host="replacement.test",ProjectBindings=[]};
            store.Save([changed,store.Load(b)[1]]);
            Assert.Null(store.Load(a)[0].WorkingImage);
            Assert.Null(store.Load(b)[0].WorkingImage);
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public void LateCallbackCannotResolveAProfileFromAnotherRepository()
    {
        Sta.Run(()=>
        {
            var path=Path.Combine(Path.GetTempPath(),"scope.yaml");
            var profile=new ServerProfile {Host="example.test"};
            var a=ServerProjectProfiles.ForProject(profile,new("a",path));var b=ServerProjectProfiles.ForProject(profile,new("b",path));
            var view=new V8Ci.Gui.Views.ServersView();
            var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            var rows=(List<ServerProfile>)typeof(V8Ci.Gui.Views.ServersView).GetField("profiles",flags)!.GetValue(view)!;rows.Add(b);
            var error=Assert.Throws<System.Reflection.TargetInvocationException>(()=>typeof(V8Ci.Gui.Views.ServersView).GetMethod("CurrentProfile",flags)!.Invoke(view,[a]));
            Assert.IsType<IOException>(error.InnerException);
        });
    }}


