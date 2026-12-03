using System.IO;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class RegistryLoginHistoryTests
{
    [Fact]
    public void RelativeDockerConfigUsesTheOperationWorkingDirectory()
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        var owner=new OperationSnapshot(Guid.NewGuid(),new ProjectIdentity("project",root),OperationKind.DockerBuild,
            "docker",[],root,new Dictionary<string,string>{{"DOCKER_CONFIG","relative-config"}},[]);
        Assert.Equal(Path.Combine(root,"relative-config"),RegistryDockerConfig.ForDesktop(owner));
        var profile=new ServerProfile{Host="server",Username="one"};
        Assert.NotEqual(RegistryDockerConfig.ServerKey(profile,"/auth"),
            RegistryDockerConfig.ServerKey(profile with{Username="two"},"/auth"));
        Assert.NotEqual(RegistryDockerConfig.ServerKey(profile,"/auth"),
            RegistryDockerConfig.ServerKey(profile,"/other"));
    }

    [Fact]
    public async Task ParallelWritersPreserveBothRegistries()
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        try
        {
            await Task.WhenAll(Task.Run(()=>new RegistryLoginHistory(root).Remember("pc","one.example","one")),
                Task.Run(()=>new RegistryLoginHistory(root).Remember("pc","two.example","two")));
            Assert.Equal(2,new RegistryLoginHistory(root).List("pc").Count);
        }
        finally {if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Fact]
    public void SuccessfulLoginsSurviveReopenAndAreScopedToConnection()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var history = new RegistryLoginHistory(root);
            history.Remember("pc", "registry.example", "first");
            history.Remember("server", "registry.example", "remote");
            history.Remember("pc", "other.example", "second");
            history.Remember("pc", "registry.example", "updated");
            var reopened = new RegistryLoginHistory(root);
            Assert.Equal(new[] { "registry.example", "other.example" }, reopened.List("pc").Select(entry => entry.Host));
            Assert.Equal("updated", reopened.List("pc")[0].Username);
            Assert.Equal("remote", Assert.Single(reopened.List("server")).Username);
            Assert.Empty(reopened.List("other"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
