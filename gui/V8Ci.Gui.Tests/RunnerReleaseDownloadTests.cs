using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RunnerReleaseDownloadTests:IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory().FullName;
    private const string Commit="1234567890123456789012345678901234567890";
    private const string Slug="Kyrales/v8-runner-rust";
    private readonly List<string> requests=[];
    private byte[] binary=Binary();
    private string manifestCommit=Commit;
    private bool corrupt,missing;
    private long? archiveSize,binarySize;
    private bool malformed;
    private byte[] Archive()
    {
        using var output=new MemoryStream();
        using(var gzip=new GZipStream(output,CompressionMode.Compress,true))
        using(var tar=new TarWriter(gzip,leaveOpen:true))
        using(var data=new MemoryStream(binary))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile,"runner/v8-runner"){DataStream=data});
        return output.ToArray();
    }
    private HttpClient Client()
    {
        var archive=Archive();
        return new(new Handler(request=>
    {
        var path=request.RequestUri!.AbsolutePath;requests.Add(path);
        object value;
        if(path.Contains("/commits/"))value=new{sha=Commit};
        else if(path.EndsWith("/releases"))value=new[]{new{tag_name="v0.11.3",draft=false}};
        else if(path.Contains("/releases/tags/"))value=new{tag_name="v0.11.3",draft=false};
        else if(path.EndsWith("/v8-runner-assets.json"))value=malformed?new{}:new{schemaVersion=2,release=new{repository="https://github.com/"+Slug,sourceTag="v0.11.3",sourceCommit=manifestCommit},assets=missing?Array.Empty<object>():new object[]{new{name="v8-runner-linux-x86_64-musl.tar.gz",targetTriple="x86_64-unknown-linux-musl",format="tar.gz",size=archiveSize??archive.Length,sha256=Hash(archive),binary=new{path="runner/v8-runner",size=binarySize??binary.Length,sha256=Hash(binary)}}}};
        else if(path.EndsWith(".tar.gz"))return new(HttpStatusCode.OK){Content=new ByteArrayContent(corrupt?"bad"u8.ToArray():archive)};
        else throw new InvalidOperationException(path);
        return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(value))};
        }));
    }
    private static string Hash(byte[] value)=>Convert.ToHexStringLower(SHA256.HashData(value));
    private static byte[] Binary(){var bytes=new byte[64];new byte[]{127,69,76,70,2,1,1}.CopyTo(bytes,0);bytes[16]=2;bytes[18]=62;bytes[20]=1;return bytes;}
    private RemoteImageInputs Inputs(string revision="0.11.3",string suffix="")=>new(){RunnerRepository="https://github.com/"+Slug+suffix,RunnerRevision=revision};

    [Theory]
    [InlineData(false, "0.19.14")]
    [InlineData(true, "0.20.1")]
    [InlineData(false, "0.19.14+ci.1")]
    public async Task LocalRunnerUsesSelectedBytesWithoutRepository(bool archive, string version)
    {
        binary = [.. Binary(), .. System.Text.Encoding.ASCII.GetBytes("v8-runner" + version + "\0"),
            .. "V8TR_MAINTENANCE_CODE\0restore-pending\0retain-junit\0"u8];
        var path = Path.Combine(root, archive ? "runner.tar.gz" : "runner");
        await File.WriteAllBytesAsync(path, archive ? Archive() : binary);
        var inputs = new RemoteImageInputs { RunnerRepository = "offline", RunnerFilePath = path };
        using var prepared = await RunnerReleaseDownload.PrepareAsync(inputs, default);
        Assert.Equal(version, prepared.Version);
        Assert.Equal(Hash(binary), prepared.Sha256);
        Assert.Equal(binary, await File.ReadAllBytesAsync(prepared.LocalPath));
        using var saved = await RunnerReleaseDownload.PrepareAsync(
            inputs with { RunnerVersion = version, RunnerSha256 = prepared.Sha256 }, default);
        Assert.Equal(prepared.Sha256, saved.Sha256);
    }

    [Fact]
    public async Task CorruptLocalArchiveReturnsTheFileDiagnostic()
    {
        var path = Path.Combine(root, "bad-runner.tar.gz");
        await File.WriteAllBytesAsync(path, "this file is not gzip"u8.ToArray());
        var error = await Assert.ThrowsAsync<IOException>(
            () => RunnerReleaseDownload.PrepareLocalAsync(path, default));
        Assert.Equal("Повреждён архив v8-runner.", error.Message);
        Assert.IsType<InvalidDataException>(error.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalRunnerRejectsWrongPlatform(bool windows)
    {
        var path = Path.Combine(root, "bad-runner");
        var invalid = Binary();
        if (windows) { invalid[0] = (byte)'M'; invalid[1] = (byte)'Z'; }
        else invalid[18] = 183;
        await File.WriteAllBytesAsync(path, invalid);
        await Assert.ThrowsAsync<IOException>(() => RunnerReleaseDownload.PrepareLocalAsync(path, default));
    }

    [Fact]
    public async Task ChangedLocalRunnerCannotBeReplacedByOldCachedBytes()
    {
        var path = Path.Combine(root, "runner");
        binary = [.. Binary(), .. "v8-runner0.19.14\0V8TR_MAINTENANCE_CODE\0restore-pending\0retain-junit\0"u8];
        await File.WriteAllBytesAsync(path, binary);
        using var prepared = await RunnerReleaseDownload.PrepareLocalAsync(path, default);
        binary[^1] = 1;
        await File.WriteAllBytesAsync(path, binary);
        var inputs = new RemoteImageInputs
        {
            RunnerFilePath = path, RunnerLocalPath = prepared.LocalPath,
            RunnerVersion = prepared.Version, RunnerSha256 = prepared.Sha256
        };
        await Assert.ThrowsAsync<IOException>(() => RunnerReleaseDownload.PrepareAsync(inputs, default));
    }

    [Fact]
    public async Task LocalRunnerRejectsModernBinaryWithoutTheRequiredContract()
    {
        var path = Path.Combine(root, "runner");
        binary = [.. Binary(), .. "v8-runner0.19.14\0retain-junit\0"u8];
        await File.WriteAllBytesAsync(path, binary);
        var error = await Assert.ThrowsAsync<IOException>(() => RunnerReleaseDownload.PrepareLocalAsync(path, default));
        Assert.Contains("несовместима с v8-ci", error.Message);
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task WorkstationResolvesCurrentDevelopWithExistingCredentials()
    {
        Assert.Equal("1",Environment.GetEnvironmentVariable("V8CI_RUNNER_DOWNLOAD_ACCEPTANCE"));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var runner=await RunnerReleaseDownload.PrepareAsync(Inputs("develop"),timeout.Token);
        Assert.True(File.Exists(runner.LocalPath));
        Assert.Matches("^[0-9a-f]{40}$",runner.Commit);
        Assert.Matches("^[0-9a-f]{64}$",runner.Sha256);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RateLimitHasActionableRussianDiagnostic(HttpStatusCode status)
    {
        using var http=new HttpClient(new Handler(_=>
        {
            var response=new HttpResponseMessage(status);
            response.Headers.Add("X-RateLimit-Remaining","0");
            response.Headers.Add("X-RateLimit-Reset","1795979368");
            return response;
        }));
        var error=await Assert.ThrowsAsync<IOException>(()=>RunnerReleaseDownload.PrepareAsync(Inputs("develop"),root,http,default));
        Assert.Contains("лимит",error.Message);
        Assert.Contains("GitHub",error.Message);
        Assert.Contains("gh auth login",error.Message);
    }

    [Theory]
    [InlineData("0.11.3","")]
    [InlineData("v0.11.3",".git")]
    [InlineData("develop","")]
    public async Task DownloadsExactLinuxBinaryOnDesktopAndReusesVerifiedCache(string revision,string suffix)
    {
        using var http=Client();
        using(var first=await RunnerReleaseDownload.PrepareAsync(Inputs(revision,suffix),root,http,default))
        {Assert.Equal(Commit,first.Commit);Assert.Equal(Hash(binary),first.Sha256);Assert.Equal(binary,await File.ReadAllBytesAsync(first.LocalPath));}
        var count=requests.Count(path=>path.EndsWith(".tar.gz"));
        using var second=await RunnerReleaseDownload.PrepareAsync(Inputs(revision,suffix),root,http,default);
        Assert.Equal(count,requests.Count(path=>path.EndsWith(".tar.gz")));
    }

    [Fact]
    public async Task NewDevelopNeverSilentlyUsesOlderRelease()
    {
        manifestCommit=new string('a',40);using var http=Client();
        await Assert.ThrowsAsync<IOException>(()=>RunnerReleaseDownload.PrepareAsync(Inputs("develop"),root,http,default));
        Assert.DoesNotContain(requests,path=>path.EndsWith(".tar.gz"));
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("missing")]
    [InlineData("arm")]
    public async Task RejectsCorruptionMissingAssetAndWrongArchitecture(string mode)
    {
        corrupt=mode=="corrupt";missing=mode=="missing";if(mode=="arm")binary[18]=183;
        using var http=Client();
        await Assert.ThrowsAsync<IOException>(()=>RunnerReleaseDownload.PrepareAsync(Inputs(),root,http,default));
    }

    [Fact]
    public async Task CancellationStopsBeforeNetwork()
    {
        using var http=Client();using var cancel=new CancellationTokenSource();cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>RunnerReleaseDownload.PrepareAsync(Inputs(),root,http,cancel.Token));
        Assert.Empty(requests);
    }

    [Fact]
    public async Task InvalidReplacementPreservesPreviousUsableRunner()
    {
        string path;
        using(var http=Client())using(var first=await RunnerReleaseDownload.PrepareAsync(Inputs(),root,http,default))path=first.LocalPath;
        binary[18]=183;
        using(var http=Client())await Assert.ThrowsAsync<IOException>(()=>RunnerReleaseDownload.PrepareAsync(Inputs(),root,http,default));
        Assert.True(File.Exists(path));Assert.Equal(62,(await File.ReadAllBytesAsync(path))[18]);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("binary")]
    [InlineData("manifest")]
    public async Task RejectsOversizedAndMalformedMetadataBeforeDownloadingArchive(string mode)
    {
        if(mode=="archive")archiveSize=65L*1024*1024;
        if(mode=="binary")binarySize=129L*1024*1024;
        malformed=mode=="manifest";using var http=Client();
        await Assert.ThrowsAsync<IOException>(()=>RunnerReleaseDownload.PrepareAsync(Inputs(),root,http,default));
        Assert.DoesNotContain(requests,path=>path.EndsWith(".tar.gz"));
    }
    public void Dispose()=>Directory.Delete(root,true);
    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> send):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){ct.ThrowIfCancellationRequested();return Task.FromResult(send(request));}}
}
