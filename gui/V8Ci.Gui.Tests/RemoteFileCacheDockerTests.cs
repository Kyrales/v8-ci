using System.Diagnostics;
using System.IO;
using System.Text;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteFileCacheDockerTests
{
    [Fact]
    [Trait("Category","Workstation")]
    public async Task ActualLinuxCommandsReuseAndRepairCacheWithNetworkDisabled()
    {
        if(Environment.GetEnvironmentVariable("V8CI_REMOTE_CACHE_DOCKER")!="1")throw new InvalidOperationException("Set V8CI_REMOTE_CACHE_DOCKER=1.");
        var name="v8-ci-cache-test-"+Guid.NewGuid().ToString("N");
        var created=await RunAsync(["run","--detach","--network=none","--name",name,"--entrypoint","/bin/sh",
            "local/v8-ci-offline-astra:b62fb94cf643","-c","sleep 600"]);
        Assert.Equal(0,created.ExitCode);
        try
        {
            var ssh=new DockerSsh(name);var builder=new ServerImageBuild(ssh,new());
            const string target="/srv/v8-ci/ci-image-builds/cache-test/context/base.dt";
            Assert.Equal(0,(await ssh.RunAsync("mkdir -p /srv/v8-ci/ci-image-builds/cache-test/context",default)).ExitCode);
            foreach(var value in new[]{"old","old","new"})
            {using var content=new MemoryStream(Encoding.UTF8.GetBytes(value));await builder.StageCachedAsync(content,"base.dt",target,default,null);}
            Assert.Equal(2,ssh.Uploads);Assert.Equal(6,ssh.Bytes);
            Assert.Equal("new",(await ssh.RunAsync("cat "+target,default)).Output);
            Assert.Equal(0,(await ssh.RunAsync("for file in /srv/v8-ci/offline-cache/files/*; do case $file in *.manifest|*.partial) continue;; esac; test -f \"$file\" && printf bad > \"$file\"; done",default)).ExitCode);
            using(var content=new MemoryStream("new"u8.ToArray()))await builder.StageCachedAsync(content,"base.dt",target,default,null);
            Assert.Equal(3,ssh.Uploads);Assert.Equal(9,ssh.Bytes);
            Assert.Equal("new",(await ssh.RunAsync("cat "+target,default)).Output);
        }
        finally{Assert.Equal(0,(await RunAsync(["rm","--force",name])).ExitCode);}
    }

    private static async Task<ServerCommandResult> RunAsync(string[] arguments,Stream? source=null)
    {
        var start=new ProcessStartInfo("docker"){RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=source is not null,UseShellExecute=false,CreateNoWindow=true};
        foreach(var argument in arguments)start.ArgumentList.Add(argument);
        using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        if(source is not null){await source.CopyToAsync(process.StandardInput.BaseStream);process.StandardInput.Close();}
        await process.WaitForExitAsync();return new(process.ExitCode,await output,await error);
    }
    private sealed class DockerSsh(string name):IServerSsh
    {
        internal int Uploads;internal long Bytes;
        public async Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {using var script=new MemoryStream(Encoding.UTF8.GetBytes(command));return await RemoteFileCacheDockerTests.RunAsync(["exec","-i",name,"/bin/bash","-s"],script);}
        public async Task UploadAsync(Stream source,string target,CancellationToken ct)
        {
            var bytes=source.Length-source.Position;
            var result=await RemoteFileCacheDockerTests.RunAsync(["exec","-i",name,"/bin/bash","-c","umask 077; set -C; cat > "+ServerSsh.Quote(target)],source);
            Assert.True(result.ExitCode==0,result.Error);Uploads++;Bytes+=bytes;
        }
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
