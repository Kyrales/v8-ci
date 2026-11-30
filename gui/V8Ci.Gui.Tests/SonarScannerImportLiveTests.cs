using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class SonarScannerImportLiveTests
{
    [Fact]
    public async Task DownloadWithoutDockerThenLoadAndRunScannerByDaemonId()
    {
        if(Environment.GetEnvironmentVariable("V8CI_SCANNER_IMPORT_LIVE")!="1")return;
        var directory=Environment.GetEnvironmentVariable("V8CI_SCANNER_IMPORT_DIRECTORY")??throw new IOException("Set V8CI_SCANNER_IMPORT_DIRECTORY to an explicit local cache directory");
        using var ct=new CancellationTokenSource(TimeSpan.FromMinutes(20));
        using var bundle=await SonarScannerDownload.PrepareAsync(directory,ct.Token);
        var reference=bundle.Metadata.ImportReference;
        async Task<string> Docker(params string[] args)
        {
            var start=new ProcessStartInfo("docker"){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
            foreach(var arg in args)start.ArgumentList.Add(arg);
            using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync(ct.Token);var error=process.StandardError.ReadToEndAsync(ct.Token);
            await process.WaitForExitAsync(ct.Token);var stdout=await output;var stderr=await error;
            Assert.True(process.ExitCode==0,stderr+stdout);return stdout;
        }
        // Never retag or replace the user's sonarsource/...:latest image.
        try
        {
            await Docker("load","--input",bundle.ArchivePath);
            using var image=JsonDocument.Parse(await Docker("image","inspect","--format","{{json .}}",reference));
            Assert.Equal("linux",image.RootElement.GetProperty("Os").GetString());Assert.Equal("amd64",image.RootElement.GetProperty("Architecture").GetString());
            Assert.Equal(bundle.RootFsDiffIds,image.RootElement.GetProperty("RootFS").GetProperty("Layers").EnumerateArray().Select(value=>value.GetString()).ToArray());
            Assert.True(RegistryImageMetadata.RuntimeMatches(bundle.Metadata.RuntimeConfig,image.RootElement.GetProperty("Config")),"Loaded runtime configuration must match the registry, including removed fields");
            var id=image.RootElement.GetProperty("Id").GetString()!;
            var output=await Docker("run","--rm","--pull=never","--network","none","--entrypoint","/bin/sh",id,"-c","python3 --version && /opt/sonar-scanner/bin/sonar-scanner --version");
            Assert.Contains("SonarScanner",output,StringComparison.OrdinalIgnoreCase);
        }
        finally {await Docker("image","rm",reference);}
    }
}
