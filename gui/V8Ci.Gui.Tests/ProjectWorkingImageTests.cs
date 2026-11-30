using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ProjectWorkingImageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldBindingsMigrateOnlyWhenTheyAgree(bool different)
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var key=new LocalProjectKey("project",Path.Combine(root,"v8ci.yaml"));
            var image=new DockerImage("local/project:tag","sha256:"+new string('a',64),1,"desktop-linux","npipe:////./pipe/dockerDesktopLinuxEngine","fingerprint");
            var store=new LocalImageSettingsStore(root);
            await store.SaveAsync(key,new(new(),[new("a",image,"engine"),new("b",different?image with{Reference="local/other:tag"}:image,"engine")]),default);
            Assert.Equal(!different,new LocalImageSettingsStore(root).Read(key)!.WorkingImage is not null);
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public async Task WorkingImageSurvivesRestartAndIsIndependentOfProfile()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var key=new LocalProjectKey("project",Path.Combine(root,"v8ci.yaml"));
            var image=new DockerImage("local/project:tag","sha256:"+new string('a',64),1,"desktop-linux","npipe:////./pipe/dockerDesktopLinuxEngine",new string('a',64));
            var store=new LocalImageSettingsStore(root);
            await store.SaveAsync(key,new(new(),[]){WorkingImage=new(null,image,"engine")},default);
            var reopened=new LocalImageSettingsStore(root);
            Assert.Equal(image,reopened.Read(key)!.WorkingImage!.Image);
            Assert.Contains(reopened.ProtectedBindings(),binding=>binding.Image==image);
        }
        finally{Directory.Delete(root,true);}
    }
}
