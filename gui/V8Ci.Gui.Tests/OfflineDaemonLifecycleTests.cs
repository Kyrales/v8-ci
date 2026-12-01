using System.Diagnostics;
using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class OfflineDaemonLifecycleTests
{
    internal static string Script=>ServerSsh.LinuxText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Shell","offline-daemon.sh")));

    [Fact]
    public async Task IsolatedDaemonScriptChecksOwnedPathsAndPassesBashSyntaxValidation()
    {
        var script=Script;
        Assert.Contains("unshare --net",script);Assert.Contains("--bridge none",script);
        Assert.Contains("/proc/$pid/cmdline",script);Assert.Contains("realpath -e",script);
        Assert.Contains("nsenter",script);Assert.DoesNotContain("systemctl stop",script);
        var bash=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","bin","bash.exe");
        using var process=Process.Start(new ProcessStartInfo(bash,"-n"){RedirectStandardInput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var error=await process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();Assert.True(process.ExitCode==0,error);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task RealUbuntuDaemonHasNoExternalNetworkAndStopsWithoutTouchingDefaultDocker()
    {
        if(Environment.GetEnvironmentVariable("V8CI_OFFLINE_DAEMON_LIVE")!="1")throw new InvalidOperationException("Set V8CI_OFFLINE_DAEMON_LIVE=1 for 192.168.1.43.");
        var store=new ServerProfileStore();var profile=store.Load().Single(item=>item.Host=="192.168.1.43");
        var ssh=new ServerSsh(profile,store);var id=Guid.NewGuid().ToString("N");
        var before=await ssh.RunAsync("docker info --format '{{.ID}}'",default);Assert.Equal(0,before.ExitCode);
        try
        {
            var start=await ssh.RunAsync("bash -s -- start "+id,default,Script,TimeSpan.FromMinutes(2));
            Assert.True(start.ExitCode==0,start.Output+start.Error);
            Assert.Contains("OFFLINE_DAEMON_READY",start.Output);Assert.Contains("NO_EXTERNAL_ROUTES",start.Output);
            var images=await ssh.RunAsync("docker --host unix:///srv/v8-ci/offline-acceptance/"+id+"/docker.sock image ls -q",default);
            Assert.Equal(0,images.ExitCode);Assert.Equal("",images.Output.Trim());
        }
        finally
        {
            var stop=await ssh.RunAsync("bash -s -- stop "+id,default,Script,TimeSpan.FromMinutes(1));
            Assert.True(stop.ExitCode==0,stop.Output+stop.Error);
            var after=await ssh.RunAsync("docker info --format '{{.ID}}'",default);Assert.Equal(0,after.ExitCode);Assert.Equal(before.Output,after.Output);
        }
    }
}
