using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RegistryImageDownloadTests
{
    [Theory]
    [InlineData("https://evil.example/token")]
    [InlineData("http://auth.docker.io/token")]
    public async Task InvalidDockerHubAuthenticationRealmIsRejected(string realm)
    {
        var root=Directory.CreateTempSubdirectory();var calls=0;
        try
        {
            using var http=new HttpClient(new CallbackHandler(request=>
            {
                calls++;
                var result=new HttpResponseMessage(HttpStatusCode.Unauthorized);
                result.Headers.WwwAuthenticate.Add(new("Bearer",$"realm=\"{realm}\",service=\"registry.docker.io\",scope=\"repository:sonarsource/sonar-scanner-cli:pull\""));return result;
            }));
            await Assert.ThrowsAsync<IOException>(()=>new RegistryImageDownload(http).PrepareAsync(SonarScannerDownload.Source,root.FullName,default));
            Assert.Equal(1,calls);
        }
        finally {root.Delete(true);}
    }
    private sealed class CallbackHandler(Func<HttpRequestMessage,HttpResponseMessage> callback):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>Task.FromResult(callback(request));
    }
    internal static string Digest(byte[] bytes)=>"sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
    [Fact]
    public async Task InstalledServerImageSkipsLayerDownloadAndArchiveCreationEvenOnFreshPc()
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var handler=new RegistryFixture();using var http=new HttpClient(handler);
            using var result=await new RegistryImageDownload(http).PrepareAsync(SonarScannerDownload.Source,root.FullName,default,null,(_,_)=>Task.FromResult(true));
            Assert.Equal("",result.ArchivePath);Assert.Equal(0,result.ArchiveBytes);Assert.Equal(1,handler.BlobReads);
            Assert.Empty(Directory.EnumerateFiles(root.FullName,"*.tar",SearchOption.AllDirectories));
        }
        finally {root.Delete(true);}
    }
    [Fact]
    public async Task ChangedLatestKeepsOnlyTheNewArchiveAndLeavesUnmanagedFilesAlone()
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var handler=new RegistryFixture();using var http=new HttpClient(handler);var download=new RegistryImageDownload(http);
            RegistryImageMetadata original;
            using(var first=await download.PrepareAsync(SonarScannerDownload.Source,root.FullName,default))original=first.Metadata;
            var firstPath = original.ArchivePath;
            var cache = Path.GetDirectoryName(firstPath)!;
            var unrelated = Path.Combine(cache, "manual.tar");
            File.WriteAllText(unrelated, "keep");
            var reads=handler.BlobReads;handler.RuntimeVersion="new";
            using var second=await download.PrepareAsync(SonarScannerDownload.Source,root.FullName,default);
            Assert.Equal("sonar-scanner.tar", Path.GetFileName(second.ArchivePath));
            Assert.Equal(firstPath, second.ArchivePath);
            Assert.NotEqual(original.ManifestDigest, second.Metadata.ManifestDigest);
            Assert.NotEqual(original.ArchiveSha256, second.ArchiveSha256);
            Assert.Equal(second.Metadata.ManifestDigest,
                JsonSerializer.Deserialize<RegistryImageMetadata>(File.ReadAllText(firstPath + ".json"))!.ManifestDigest);
            Assert.True(File.Exists(unrelated));
            Assert.Empty(Directory.GetFiles(cache, "blob-*"));
            Assert.Empty(Directory.GetFiles(cache, "layer-*"));
            Assert.Equal(reads+2,handler.BlobReads);
            Assert.Equal("new",second.Metadata.RuntimeConfig.GetProperty("Labels").GetProperty("version").GetString());
        }
        finally {root.Delete(true);}
    }
    [Fact]
    public async Task LatestIsResolvedEachTimeButVerifiedArchiveIsReusedWithoutDocker()
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var handler=new RegistryFixture();using var http=new HttpClient(handler);
            var download=new RegistryImageDownload(http);
            string archive;
            RegistryImageMetadata original;
            using(var first=await download.PrepareAsync(SonarScannerDownload.Source,root.FullName,default))
            {
                archive=first.ArchivePath;
                original=first.Metadata;
                Assert.Equal(handler.DiffId,Assert.Single(first.RootFsDiffIds));
                using var tar=new TarReader(File.OpenRead(archive));
                var manifest=tar.GetNextEntry()!;
                Assert.Equal("manifest.json",manifest.Name);
                using var json=JsonDocument.Parse(manifest.DataStream!);
                Assert.StartsWith("local/v8-ci-scanner-import:",json.RootElement[0].GetProperty("RepoTags")[0].GetString());
            }
            var legacyName = Digest(Encoding.UTF8.GetBytes(SonarScannerDownload.Reference))[7..] + "-" + original.ManifestDigest[7..] + ".tar";
            var legacy = Path.Combine(Path.GetDirectoryName(archive)!, legacyName);
            File.Move(archive, legacy);
            File.Delete(archive + ".json");
            File.WriteAllText(legacy + ".json", JsonSerializer.Serialize(original with { ArchivePath = legacy }));
            var blobs=handler.BlobReads;
            using(var second=await download.PrepareAsync(SonarScannerDownload.Source,root.FullName,default))
                Assert.Equal(archive,second.ArchivePath);
            Assert.Equal(blobs+1,handler.BlobReads);
            Assert.False(File.Exists(legacy));
            Assert.False(File.Exists(legacy + ".json"));
            Assert.Equal(2,handler.LatestReads);
            File.WriteAllText(archive,"broken");
            using(var repaired=await download.PrepareAsync(SonarScannerDownload.Source,root.FullName,default))
                Assert.True(new FileInfo(repaired.ArchivePath).Length>100);
            Assert.Equal(blobs+3,handler.BlobReads);
        }
        finally {root.Delete(true);}
    }
    [Fact]
    public async Task CorruptBlobIsNeverPublishedAsArchive()
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var handler=new RegistryFixture {Corrupt=true};using var http=new HttpClient(handler);
            await Assert.ThrowsAsync<IOException>(()=>new RegistryImageDownload(http).PrepareAsync(SonarScannerDownload.Source,root.FullName,default));
            Assert.Empty(Directory.EnumerateFiles(root.FullName,"*.tar",SearchOption.AllDirectories));
        }
        finally {root.Delete(true);}
    }
    internal sealed class RegistryFixture:HttpMessageHandler
    {
        internal readonly byte[] Layer=Encoding.UTF8.GetBytes("test layer contents");
        internal string DiffId=>Digest(Layer);
        internal int BlobReads,LatestReads;
        internal bool Corrupt;
        internal string RuntimeVersion="old";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            byte[] packed;using(var output=new MemoryStream()) {using(var gzip=new GZipStream(output,CompressionLevel.Fastest,true))gzip.Write(Layer);packed=output.ToArray();}
            var config=JsonSerializer.SerializeToUtf8Bytes(new {os="linux",architecture="amd64",config=new {Labels=new {version=RuntimeVersion}},rootfs=new {type="layers",diff_ids=new[]{DiffId}}});
            var manifest=JsonSerializer.SerializeToUtf8Bytes(new {schemaVersion=2,mediaType="application/vnd.oci.image.manifest.v1+json",config=new {digest=Digest(config),size=config.Length},layers=new[]{new {digest=Digest(packed),size=packed.Length,mediaType="application/vnd.oci.image.layer.v1.tar+gzip"}}});
            var index=JsonSerializer.SerializeToUtf8Bytes(new {schemaVersion=2,mediaType="application/vnd.oci.image.index.v1+json",manifests=new[]{new {digest=Digest(manifest),size=manifest.Length,platform=new {os="linux",architecture="amd64"}}}});
            var path=request.RequestUri!.AbsolutePath;
            byte[] body;
            if(path.EndsWith("/latest")){LatestReads++;body=index;}
            else if(path.Contains("/manifests/"))body=manifest;
            else {BlobReads++;body=path.EndsWith(Digest(config))?config:Corrupt?new byte[packed.Length]:packed;}
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(body)});
        }
    }
}
