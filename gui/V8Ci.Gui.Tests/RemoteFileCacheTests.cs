using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteFileCacheTests
{
    [Fact]
    public async Task EveryOperationUploadsExactlyOneVerifiedCopyWithoutSharedCache()
    {
        var ssh=new UploadSsh();
        var builder=new ServerImageBuild(ssh,new());
        const string root="/srv/v8-ci/ci-image-builds/";
        var first=root+"first/context/inputs/base.dt";
        var second=root+"second/context/inputs/base.dt";
        using(var source=new MemoryStream("same"u8.ToArray()))await builder.StageUploadAsync(source,"base.dt",first,default);
        using(var source=new MemoryStream("same"u8.ToArray()))await builder.StageUploadAsync(source,"base.dt",second,default);
        Assert.Equal(new[]{first,second},ssh.Uploads);
        Assert.Equal(2,ssh.Commands.Count(command=>command.Contains("sha256sum",StringComparison.Ordinal)));
        Assert.All(ssh.Commands,command=>Assert.DoesNotContain("offline-cache",command));
    }

    private sealed class UploadSsh:IServerSsh
    {
        public List<string> Uploads {get;}=[];
        public List<string> Commands {get;}=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        { Commands.Add(command);return Task.FromResult(new ServerCommandResult(0,"","")); }
        public Task UploadAsync(Stream source,string target,CancellationToken ct)
        { Uploads.Add(target);return Task.CompletedTask; }
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
