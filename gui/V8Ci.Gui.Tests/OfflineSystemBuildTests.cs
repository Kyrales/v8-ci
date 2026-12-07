using System.Diagnostics;
using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class OfflineSystemBuildTests
{
    private static OfflineSystemBuild Definition()=>new(new string('a',64),"local/v8-ci-offline-astra:"+new string('b',12),
        "sha256:"+new string('c',64),["sha256:"+new string('d',64)]);

    [Fact]
    public void ImportAndCachedBaseProbeUseDockerCompatibleOrderedLayerFormat()
    {
        const string format="{{.Id}} {{.Architecture}} {{.Os}} {{range $index, $layer := .RootFS.Layers}}{{if $index}} {{end}}{{$layer}}{{end}}";
        var definition=Definition();
        Assert.Contains(ServerSsh.Quote(format),definition.ProbeScript("docker",true));
        var worker=definition.WorkerScript(new string('e',64));
        Assert.Contains("--format "+ServerSsh.Quote(format)+" \"$saved\"",worker);
        Assert.Contains("--format "+ServerSsh.Quote(format)+" "+ServerSsh.Quote(definition.BaseReference),worker);
    }

    [Fact]
    public async Task WorkerUsesActualImageReceiptsAndNeverDownloadsDependencies()
    {
        var script="#!/bin/bash\nset -euo pipefail\ndocker_cmd(){ docker \"$@\"; }\nstate(){ :; }\n"+Definition().WorkerScript(new string('e',64));
        Assert.Contains("--pull=false --network=none",script);
        Assert.Contains("flock 6",script);
        Assert.DoesNotContain("exec 7",script);Assert.DoesNotContain("exec 9",script);
        Assert.Contains(".RootFS.Layers",script);
        Assert.Contains(".Config.Labels",script);
        Assert.Contains("sha256sum -c",script);
        foreach(var forbidden in new[]{"https://","apt-get","curl ","git clone","cargo"})Assert.DoesNotContain(forbidden,script);
        var bash=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","bin","bash.exe");
        using var process=Process.Start(new ProcessStartInfo(bash,"-n"){RedirectStandardInput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var error=await process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();Assert.True(process.ExitCode==0,error);
    }

    [Fact]
    public void ProbeIsReadOnlyAndChecksStoredImageIdInsteadOfTrustingTag()
    {
        var script=Definition().ProbeScript("docker",false);
        Assert.Contains("image inspect",script);Assert.Contains("$saved",script);
        Assert.DoesNotContain("mkdir",script);Assert.DoesNotContain("docker load",script);
        Assert.Contains("exit 44",script);
    }
}
