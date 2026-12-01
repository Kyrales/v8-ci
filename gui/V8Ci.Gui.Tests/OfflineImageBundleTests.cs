using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class OfflineImageBundleTests:IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory().FullName;
    private int downloads;
    private readonly Dictionary<string,string> contents=[];
    private OfflineArtifact Artifact(string value,string name="package.deb")
    {
        contents[value]=value;var bytes=Encoding.UTF8.GetBytes(value);
        return new(name,value,Convert.ToHexStringLower(SHA256.HashData(bytes)),bytes.Length);
    }
    private OfflineComponentCache Cache()=>new((item,ct)=>
    {
        downloads++;return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(contents[item.Source])));
    });

    [Fact]
    public void SystemImageIdentityIncludesRecipeAndContentButNotDownloadLocation()
    {
        var catalog=OfflineImageBundle.Catalog();
        var first=OfflineImageBundle.SystemIdentity(catalog,"recipe-a\n");
        Assert.NotEqual(first,OfflineImageBundle.SystemIdentity(catalog,"recipe-b\n"));
        Assert.Equal(first,OfflineImageBundle.SystemIdentity(catalog,"recipe-a\r\n"));
        var moved=catalog with{Revision="new-catalog",Components=catalog.Components.ToDictionary(pair=>pair.Key,
            pair=>pair.Value.Select(item=>item with{Source="https://mirror.example/"+item.Name}).ToArray())};
        Assert.Equal(first,OfflineImageBundle.SystemIdentity(moved,"recipe-a\n"));
        moved=moved with{Components=moved.Components.ToDictionary(pair=>pair.Key,pair=>pair.Value.ToArray())};
        moved.Components["04_Fonts"][0]=moved.Components["04_Fonts"][0] with{Sha256=new string('a',64)};
        Assert.NotEqual(first,OfflineImageBundle.SystemIdentity(moved,"recipe-a\n"));
    }

    [Fact]
    public async Task SameManifestReusesVerifiedFilesWithoutDownloadingAgain()
    {
        var cache=Cache();var artifact=Artifact("package-one");
        using(var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default))Assert.Equal(1,downloads);
        using(var next=await cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default))Assert.Equal(1,downloads);
    }

    [Fact]
    public async Task SameSizeCorruptionIsDetectedAndRepaired()
    {
        var cache=Cache();var artifact=Artifact("one");string path;
        using(var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default))path=first.Files.Single();
        await File.WriteAllTextAsync(path,"bad");
        using var next=await cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default);
        Assert.Equal("one",await File.ReadAllTextAsync(next.Files.Single()));Assert.Equal(2,downloads);
    }

    [Fact]
    public async Task SuccessfulUpdateDeletesPreviousManagedVersionButKeepsForeignFiles()
    {
        var cache=Cache();string old;
        using(var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",[Artifact("old")],default))old=first.Files.Single();
        var foreign=Path.Combine(root,"02_SystemPackages","notes.txt");await File.WriteAllTextAsync(foreign,"user");
        using var next=await cache.PrepareAsync(root,"02_SystemPackages","v2",[Artifact("new")],default);
        Assert.Equal(old,next.Files.Single());Assert.True(File.Exists(foreign));Assert.Equal("new",await File.ReadAllTextAsync(next.Files.Single()));
    }

    [Fact]
    public async Task FailedUpdateKeepsOldSetAndRemovesUncommittedNewFiles()
    {
        var cache=Cache();var old=new[]{Artifact("old-one","one.deb"),Artifact("old-two","two.deb")};string[] paths;
        using(var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",old,default))paths=first.Files.ToArray();
        var next=new[]{Artifact("new-one","one.deb"),Artifact("new-two","two.deb")};contents["new-two"]="bad";
        await Assert.ThrowsAsync<IOException>(()=>cache.PrepareAsync(root,"02_SystemPackages","v2",next,default));
        Assert.All(paths,path=>Assert.True(File.Exists(path)));
        Assert.Equal(2,Directory.GetFiles(root,"*.deb",SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task DamagedManifestFailsClearlyWithoutRemovingExistingFiles()
    {
        var cache=Cache();var artifact=Artifact("one");string path;
        using(var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default))path=first.Files.Single();
        await File.WriteAllTextAsync(Path.Combine(root,"02_SystemPackages",".v8-ci-manifest.json"),"{\"Identity\":\"broken\",\"Files\":null}");
        await Assert.ThrowsAsync<IOException>(()=>cache.PrepareAsync(root,"02_SystemPackages","v2",[Artifact("two")],default));
        Assert.Equal("one",await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ActiveLeasePreventsAnotherPreparationFromRemovingItsFiles()
    {
        var cache=Cache();var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",[Artifact("one")],default);
        var path=first.Files.Single();
        using(var cancel=new CancellationTokenSource(250))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>cache.PrepareAsync(root,"02_SystemPackages","v2",[Artifact("two")],cancel.Token));
        Assert.True(File.Exists(path));first.Dispose();
        using var next=await cache.PrepareAsync(root,"02_SystemPackages","v2",[Artifact("two")],default);
        Assert.Equal(path,next.Files.Single());Assert.Equal("two",await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("01_AstraLinux")]
    [InlineData("02_SystemPackages")]
    [InlineData("03_Scrot")]
    [InlineData("04_Fonts")]
    [InlineData("05_v8-runner")]
    public async Task ComponentFilesStayDirectlyInTheirNamedDirectory(string component)
    {
        using var lease=await Cache().PrepareAsync(root,component,"v1",[Artifact("one")],default);
        Assert.Equal(Path.Combine(root,component,"package.deb"),lease.Files.Single());
        Assert.Empty(Directory.GetDirectories(Path.Combine(root,component)));
    }

    [Fact]
    public async Task LegacyVersionDirectoryIsFlattenedWithoutDownloadingOrLosingDerivedArchive()
    {
        var artifact=Artifact("one");var component=Path.Combine(root,"01_AstraLinux");
        Directory.CreateDirectory(Path.Combine(component,"old-version"));
        await File.WriteAllTextAsync(Path.Combine(component,"old-version",artifact.Name),"one");
        await File.WriteAllTextAsync(Path.Combine(component,"old-version","base-image.tar"),"one");
        var identity=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]{artifact}))));
        var manifest=new OfflineCacheManifest(identity,[new("old-version/"+artifact.Name,artifact.Sha256,artifact.Bytes)],
            [new("old-version/base-image.tar",artifact.Sha256,artifact.Bytes)],[]);
        await File.WriteAllTextAsync(Path.Combine(component,".v8-ci-manifest.json"),JsonSerializer.Serialize(manifest));
        using var lease=await Cache().PrepareAsync(root,"01_AstraLinux","v1",[artifact],default);
        Assert.Equal(0,downloads);Assert.Equal(Path.Combine(component,artifact.Name),lease.Files.Single());
        Assert.Equal(Path.Combine(component,"base-image.tar"),await lease.FindDerivedAsync("base-image.tar",default));
        Assert.Empty(Directory.GetDirectories(component));
    }

    [Fact]
    public async Task SemanticFailureKeepsPreviousFileContentsAtStablePath()
    {
        var cache=Cache();string path;
        using(var old=await cache.PrepareAsync(root,"05_v8-runner","v1",[Artifact("old")],default))path=old.Files.Single();
        await Assert.ThrowsAsync<IOException>(()=>cache.PrepareAsync(root,"05_v8-runner","v2",[Artifact("new")],default,
            validate:(_,_)=>throw new IOException("invalid binary")));
        Assert.Equal("old",await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ExistingForeignFileIsNotOverwrittenByPreparation()
    {
        var component=Directory.CreateDirectory(Path.Combine(root,"04_Fonts")).FullName;
        var path=Path.Combine(component,"package.deb");await File.WriteAllTextAsync(path,"user data");
        await Assert.ThrowsAsync<IOException>(()=>Cache().PrepareAsync(root,"04_Fonts","v1",[Artifact("new")],default));
        Assert.Equal("user data",await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task PublishFailureRestoresAlreadyReplacedFiles()
    {
        var cache=Cache();var old=new[]{Artifact("old-one","one.deb"),Artifact("old-two","two.deb")};string[] paths;
        using(var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",old,default))paths=first.Files.ToArray();
        using var locked=new FileStream(paths[1],FileMode.Open,FileAccess.Read,FileShare.Read);
        await Assert.ThrowsAsync<IOException>(()=>cache.PrepareAsync(root,"02_SystemPackages","v2",
            [Artifact("new-one","one.deb"),Artifact("new-two","two.deb")],default));
        Assert.Equal("old-one",await File.ReadAllTextAsync(paths[0]));
        Assert.Equal("old-two",await File.ReadAllTextAsync(paths[1]));
    }

    [Fact]
    public async Task InterruptedRetirementResumesAndRejectsOutsidePaths()
    {
        var cache=Cache();var artifact=Artifact("one");
        using(var first=await cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default)){}
        var component=Path.Combine(root,"02_SystemPackages");var manifestPath=Path.Combine(component,".v8-ci-manifest.json");
        var manifest=JsonSerializer.Deserialize<OfflineCacheManifest>(await File.ReadAllTextAsync(manifestPath))!;
        Directory.CreateDirectory(Path.Combine(component,"old"));var retired=Path.Combine(component,"old","retired.deb");await File.WriteAllTextAsync(retired,"old");
        await File.WriteAllTextAsync(manifestPath,JsonSerializer.Serialize(manifest with{Retired=["old/retired.deb"]}));
        using(var next=await cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default))Assert.False(File.Exists(retired));
        var outside=Path.Combine(root,"do-not-delete.txt");await File.WriteAllTextAsync(outside,"user");
        await File.WriteAllTextAsync(manifestPath,JsonSerializer.Serialize(manifest with{Retired=["../do-not-delete.txt"]}));
        await Assert.ThrowsAsync<IOException>(()=>cache.PrepareAsync(root,"02_SystemPackages","v1",[artifact],default));
        Assert.True(File.Exists(outside));
    }

    public void Dispose()=>Directory.Delete(root,true);
}
