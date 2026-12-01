using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteFileCacheTests
{
    private const string Target="/srv/v8-ci/ci-image-builds/test/context/inputs/base.dt";
    private static MemoryStream Source(string value)=>new(Encoding.UTF8.GetBytes(value));

    [Fact]
    public async Task SameContentUploadsOnceAndStagesEveryOperation()
    {
        var ssh=new CacheSsh();var builder=new ServerImageBuild(ssh,new());
        using(var first=Source("same"))await builder.StageCachedAsync(first,"base.dt",Target,default,null);
        using(var next=Source("same"))await builder.StageCachedAsync(next,"base.dt",Target+"-next",default,null);
        Assert.Single(ssh.Uploads);Assert.Equal(2,ssh.Stages);
        Assert.All(ssh.Commands,command=>Assert.DoesNotContain("\r",command));
        Assert.Contains(ssh.Commands,command=>command.Contains("sha256sum")&&command.Contains("stat -c %s"));
    }

    [Fact]
    public async Task SameNameAndSizeWithDifferentBytesUploadsNewContent()
    {
        var ssh=new CacheSsh();var builder=new ServerImageBuild(ssh,new());
        using(var first=Source("old"))await builder.StageCachedAsync(first,"base.dt",Target,default,null);
        using(var next=Source("new"))await builder.StageCachedAsync(next,"base.dt",Target,default,null);
        Assert.Equal(2,ssh.Uploads.Count);Assert.Equal(2,ssh.Stages);
    }

    [Fact]
    public async Task MissingOrCorruptRemoteObjectIsUploadedAgain()
    {
        var ssh=new CacheSsh();var builder=new ServerImageBuild(ssh,new());
        using(var first=Source("same"))await builder.StageCachedAsync(first,"base.dt",Target,default,null);
        ssh.Valid.Clear();
        using(var next=Source("same"))await builder.StageCachedAsync(next,"base.dt",Target,default,null);
        Assert.Equal(2,ssh.Uploads.Count);
    }

    [Fact]
    public async Task RemoteValidationFailureDoesNotStageUnverifiedObject()
    {
        var ssh=new CacheSsh{RejectPublish=true};var builder=new ServerImageBuild(ssh,new());
        using var content=Source("same");
        await Assert.ThrowsAsync<IOException>(()=>builder.StageCachedAsync(content,"base.dt",Target,default,null));
        Assert.Equal(0,ssh.Stages);Assert.Contains(ssh.Commands,command=>command.Contains("v8-ci-cache-discard"));
    }

    private sealed class CacheSsh:IServerSsh
    {
        public HashSet<string> Valid=[];
        public List<byte[]> Uploads=[];
        public List<string> Commands=[];
        public int Stages;
        public bool RejectPublish;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            command=ServerSsh.LinuxText(command);
            Commands.Add(command);var first=command.Split('\n')[0].Split(' ');var marker=first[1];var hash=first.Length>2?first[2]:"";
            if(marker=="v8-ci-cache-probe")return Task.FromResult(new ServerCommandResult(Valid.Contains(hash)?0:44,"",""));
            if(marker=="v8-ci-cache-publish")
            {if(RejectPublish)return Task.FromResult(new ServerCommandResult(45,"","bad hash"));Valid.Add(hash);}
            if(marker=="v8-ci-cache-stage")Stages++;
            return Task.FromResult(new ServerCommandResult(0,"",""));
        }
        public async Task UploadAsync(Stream source,string target,CancellationToken ct)
        {using var output=new MemoryStream();await source.CopyToAsync(output,ct);Uploads.Add(output.ToArray());}
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
