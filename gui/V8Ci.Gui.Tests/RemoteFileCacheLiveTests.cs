using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteFileCacheLiveTests
{
    [Fact]
    [Trait("Category","Workstation")]
    public async Task RealSshReusesVerifiesAndRepairsContentWithoutResendingUnchangedBytes()
    {
        if(Environment.GetEnvironmentVariable("V8CI_REMOTE_CACHE_LIVE_HOST")!="192.168.1.43")
            throw new InvalidOperationException("Set V8CI_REMOTE_CACHE_LIVE_HOST=192.168.1.43 for the isolated test server.");
        var store=new ServerProfileStore();var profile=store.Load().Single(item=>item.Host=="192.168.1.43");
        var ssh=new CountingSsh(new ServerSsh(profile,store));var builder=new ServerImageBuild(ssh,profile);
        var id=Guid.NewGuid().ToString("N");var operation="/srv/v8-ci/ci-image-builds/cache-test-"+id;
        var value=Encoding.UTF8.GetBytes("cache-test-"+id);var hash=Convert.ToHexStringLower(SHA256.HashData(value));
        var cached="/srv/v8-ci/offline-cache/files/"+hash;var target=operation+"/base.dt";
        var setup=await ssh.RunAsync($"umask 077; test \"$(realpath -m /srv/v8-ci/ci-image-builds)\" = /srv/v8-ci/ci-image-builds && mkdir -p /srv/v8-ci/ci-image-builds && mkdir -m 700 '{operation}'",default);
        Assert.Equal(0,setup.ExitCode);
        try
        {
            using(var first=new MemoryStream(value))await builder.StageCachedAsync(first,"base.dt",target,default,null);
            Assert.Equal(value.Length,ssh.Bytes);Assert.Equal(1,ssh.Uploads);
            using(var second=new MemoryStream(value))await builder.StageCachedAsync(second,"base.dt",operation+"/again.dt",default,null);
            Assert.Equal(value.Length,ssh.Bytes);Assert.Equal(1,ssh.Uploads);
            var checkedCopy=await ssh.RunAsync($"test \"$(sha256sum '{target}' | cut -d' ' -f1)\" = '{hash}' && test \"$(sha256sum '{operation}/again.dt' | cut -d' ' -f1)\" = '{hash}'",default);
            Assert.Equal(0,checkedCopy.ExitCode);
            var corrupt=await ssh.RunAsync($"test -O '{cached}' && test ! -L '{cached}' && printf '%s' bad > '{cached}'",default);
            Assert.Equal(0,corrupt.ExitCode);
            using(var third=new MemoryStream(value))await builder.StageCachedAsync(third,"base.dt",operation+"/repaired.dt",default,null);
            Assert.Equal(2*value.Length,ssh.Bytes);Assert.Equal(2,ssh.Uploads);
            Console.WriteLine($"Real SSH verified: first upload {value.Length} bytes, repeat 0, corruption repaired {value.Length} bytes");
        }
        finally
        {
            await ssh.RunAsync($"test \"$(realpath -e '{operation}')\" = '{operation}' && test -O '{operation}' && rm -rf -- '{operation}'; rm -f -- '{cached}' '{cached}.manifest'",default);
        }
    }
    private sealed class CountingSsh(IServerSsh inner):IServerSsh
    {
        internal long Bytes;internal int Uploads;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)=>inner.RunAsync(command,ct,standardInput,timeout);
        public async Task UploadAsync(Stream source,string target,CancellationToken ct)
        {var count=source.Length-source.Position;await inner.UploadAsync(source,target,ct);Bytes+=count;Uploads++;}
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>inner.DownloadAsync(source,target,ct);
    }
}
