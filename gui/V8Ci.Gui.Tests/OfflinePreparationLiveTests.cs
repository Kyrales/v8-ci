using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class OfflinePreparationLiveTests
{
    [Theory]
    [InlineData("0.11.3")]
    [InlineData("develop")]
    [Trait("Category","Workstation")]
    public async Task DesktopDownloadsPublishedMuslRunnerAndReusesItsVerifiedBinary(string revision)
    {
        var directory=Environment.GetEnvironmentVariable("V8CI_OFFLINE_LIVE_ROOT")??throw new InvalidOperationException("Set a disposable V8CI_OFFLINE_LIVE_ROOT.");
        using var http=new System.Net.Http.HttpClient{Timeout=TimeSpan.FromMinutes(5)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("v8-ci-GUI-live-test");
        var inputs=new RemoteImageInputs{RunnerRevision=revision};
        string path,commit,hash;
        using(var first=await RunnerReleaseDownload.PrepareAsync(inputs,directory,http,default))
        {
            Assert.Equal("0.11.3",first.Version);Assert.Equal("123d0f4396ba970d3d5b5c3cb95923ee9697bc71",first.Commit);
            Assert.Equal("8f9fec15bc54b7b8cc79f51d60603ecd660d47b76b5c7b694092d936a4b494ef",first.Sha256);
            Assert.True(new FileInfo(first.LocalPath).Length>1000000);
            path=first.LocalPath;commit=first.Commit;hash=first.Sha256;
        }
        var progress=new Capture();
        using var second=await RunnerReleaseDownload.PrepareAsync(inputs,directory,http,default,progress);
        Assert.Empty(progress.Downloads);Assert.Equal(path,second.LocalPath);
        await File.WriteAllTextAsync(Path.Combine(directory,"runner-live-"+revision+".json"),JsonSerializer.Serialize(new{path,commit,hash}));
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task DesktopDownloadsRealComponentsAndSecondPreparationTransfersNoBodies()
    {
        var directory=Environment.GetEnvironmentVariable("V8CI_OFFLINE_LIVE_ROOT")??throw new InvalidOperationException("Set a disposable V8CI_OFFLINE_LIVE_ROOT.");
        var progress=new Capture();string archive,reference;string[] layers;
        using(var first=await OfflineImageBundle.PrepareAsync(directory,default,progress))
        {
            Assert.True(first.Files.Count>250);
            Assert.True(File.Exists(first.BaseArchivePath));
            archive=first.BaseArchivePath;reference=first.LocalReference;layers=first.BaseLayers.ToArray();
            Console.WriteLine($"Prepared {first.Files.Count} files; {first.Files.Sum(file=>file.Bytes)} bytes for server");
            await File.WriteAllTextAsync(Path.Combine(directory,"live-result.json"),JsonSerializer.Serialize(new{first.RecipeRevision,first.BaseArchivePath,first.LocalReference,first.SourceManifestDigest,first.BaseLayers,first.Files}));
        }
        var repeated=new Capture();
        using(var second=await OfflineImageBundle.PrepareAsync(directory,default,repeated))Assert.Empty(repeated.Downloads);
        if(Environment.GetEnvironmentVariable("V8CI_OFFLINE_VERIFY_DOCKER")=="1")
        {
            async Task<string> Docker(params string[] arguments)
            {
                var start=new ProcessStartInfo("docker"){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true};
                foreach(var argument in arguments)start.ArgumentList.Add(argument);
                using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();Assert.True(process.ExitCode==0,await error);return await output;
            }
            Console.WriteLine(await Docker("load","--input",archive));
            // Import may convert distribution manifests to OCI, changing ImageId but not rootfs.
            Assert.Equal(string.Join(' ',layers)+" amd64 linux",(await Docker("image","inspect",reference,"--format","{{range $index, $layer := .RootFS.Layers}}{{if $index}} {{end}}{{$layer}}{{end}} {{.Architecture}} {{.Os}}")).Trim());
            var actualId=(await Docker("image","inspect",reference,"--format","{{.Id}}")).Trim();
            Assert.Matches("^sha256:[0-9a-f]{64}$",actualId);
            await File.WriteAllTextAsync(Path.Combine(directory,"imported-image-id.txt"),actualId);
        }
    }

    private sealed class Capture:IProgress<OfflinePreparationProgress>
    {
        public HashSet<string> Downloads {get;}=[];
        private string? component;
        public void Report(OfflinePreparationProgress value)
        {
            if(value.State=="Загружается")Downloads.Add(value.Component+"/"+value.File);
            if(component!=value.Component){component=value.Component;Console.WriteLine(value.Component+": "+value.State);}
        }
    }
}
