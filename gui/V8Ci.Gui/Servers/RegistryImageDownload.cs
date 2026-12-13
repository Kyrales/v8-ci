using System.Formats.Tar;
using V8Ci.Gui.Docker;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

internal sealed record RegistryImageSource(string Repository,string Tag,string Os,string Architecture,string CacheComponent)
{
    internal string Reference=>Repository+":"+Tag;
}
internal sealed record RegistryImageMetadata(string ManifestDigest,string ConfigDigest,string[] RootFsDiffIds,string ImportReference,
    string ArchivePath,string ArchiveSha256,long ArchiveBytes,JsonElement RuntimeConfig)
{
    internal static bool RuntimeMatches(JsonElement expected,JsonElement actual)
    {
        static bool IsDefault(JsonElement value)=>value.ValueKind is JsonValueKind.Null or JsonValueKind.False||
            value.ValueKind==JsonValueKind.String&&value.GetString()==""||value.ValueKind==JsonValueKind.Array&&value.GetArrayLength()==0||
            value.ValueKind==JsonValueKind.Object&&!value.EnumerateObject().Any();
        if(expected.ValueKind!=JsonValueKind.Object||actual.ValueKind!=JsonValueKind.Object)return false;
        var left=expected.EnumerateObject().Where(item=>!IsDefault(item.Value)).ToDictionary(item=>item.Name,item=>item.Value);
        var right=actual.EnumerateObject().Where(item=>!IsDefault(item.Value)).ToDictionary(item=>item.Name,item=>item.Value);
        return left.Count==right.Count&&left.All(item=>right.TryGetValue(item.Key,out var value)&&JsonElement.DeepEquals(item.Value,value));
    }
}
internal sealed class RegistryImageBundle(RegistryImageMetadata metadata,FileStream lease):IDisposable
{
    internal RegistryImageMetadata Metadata=>metadata;
    internal string ArchivePath=>metadata.ArchivePath;
    internal string ArchiveSha256=>metadata.ArchiveSha256;
    internal long ArchiveBytes=>metadata.ArchiveBytes;
    internal string[] RootFsDiffIds=>metadata.RootFsDiffIds;
    public void Dispose()=>lease.Dispose();
}

// Docker Hub registry transport. Immutable content-addressed files survive interrupted packaging.
// No Docker executable or daemon is used on the downloading PC.
internal sealed class RegistryImageDownload(HttpClient http)
{
    internal const string ArchiveName = "sonar-scanner.tar";
    private const long MaximumBlob=8L<<30;
    private string? bearer;
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Hex(string digest)=>Regex.IsMatch(digest,@"\Asha256:[0-9a-f]{64}\z")?digest[7..]:throw new IOException("Registry: неверный digest.");
    internal async Task<RegistryImageBundle> PrepareAsync(RegistryImageSource source,string directory,CancellationToken ct,IProgress<OfflinePreparationProgress>? progress=null,
        Func<RegistryImageMetadata,CancellationToken,Task<bool>>? isInstalled=null)
    {
        if(!Regex.IsMatch(source.Repository,@"\A[a-z0-9][a-z0-9._-]*/[a-z0-9][a-z0-9._-]*\z")||source.Tag!="latest"||source.Os!="linux"||source.Architecture!="amd64"||source.CacheComponent!="06_SonarScanner")
            throw new IOException("Неподдерживаемый источник отдельного образа.");
        if(!Path.IsPathFullyQualified(directory))throw new IOException("Укажите полный каталог файлов для образа.");
        var root=OfflineComponentCache.OwnedPath(Path.GetFullPath(directory),source.CacheComponent);Directory.CreateDirectory(root);SeedPreparation.RequireRegular(root);
        FileStream lease;
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            var path=Path.Combine(root,".v8-ci-image-lock");if(File.Exists(path))SeedPreparation.RequireRegular(path);
            try {lease=new(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);break; }
            catch(IOException error)when((error.HResult&0xffff) is 32 or 33){await Task.Delay(200,ct);}
        }
        try
        {
            progress?.Report(new(source.CacheComponent,source.Reference,"Проверка latest"));
            var baseUrl="https://registry-1.docker.io/v2/"+source.Repository;
            var manifest=await MetadataAsync(baseUrl+"/manifests/"+source.Tag,ct);
            using(var index=JsonDocument.Parse(manifest))
            {
                if(index.RootElement.TryGetProperty("manifests",out var variants))
                {
                    var selected=variants.EnumerateArray().Where(item=>item.TryGetProperty("platform",out var platform)&&platform.GetProperty("os").GetString()==source.Os&&platform.GetProperty("architecture").GetString()==source.Architecture).ToArray();
                    if(selected.Length!=1)throw new IOException("Registry: нет однозначного образа linux/amd64.");
                    var digest=selected[0].GetProperty("digest").GetString()!;_=Hex(digest);
                    manifest=await MetadataAsync(baseUrl+"/manifests/"+digest,ct);
                    if(manifest.LongLength!=selected[0].GetProperty("size").GetInt64()||Hash(manifest)!=Hex(digest))throw new IOException("Registry: повреждён manifest образа.");
                }
            }
            var manifestDigest="sha256:"+Hash(manifest);
            using var doc=JsonDocument.Parse(manifest);var image=doc.RootElement;
            var configDescriptor=image.GetProperty("config");
            var configPath=await BlobAsync(root,baseUrl,configDescriptor,source,progress,ct);
            using var config=JsonDocument.Parse(await File.ReadAllBytesAsync(configPath,ct));
            if(config.RootElement.GetProperty("os").GetString()!=source.Os||config.RootElement.GetProperty("architecture").GetString()!=source.Architecture)throw new IOException("Registry: неверная платформа образа.");
            var diffIds=config.RootElement.GetProperty("rootfs").GetProperty("diff_ids").EnumerateArray().Select(value=>value.GetString()!).ToArray();
            foreach(var diffId in diffIds)_=Hex(diffId);
            var layers=image.GetProperty("layers").EnumerateArray().ToArray();
            if(layers.Length!=diffIds.Length||layers.Length>256)throw new IOException("Registry: неверный состав слоёв.");
            var runtime=config.RootElement.TryGetProperty("config",out var runtimeConfig)?runtimeConfig.Clone():JsonSerializer.SerializeToElement(new{});
            var description=new RegistryImageMetadata(manifestDigest,configDescriptor.GetProperty("digest").GetString()!,diffIds,
                "local/v8-ci-scanner-import:"+Hex(manifestDigest),"","",0,runtime);
            var prefix=Hash(System.Text.Encoding.UTF8.GetBytes(source.Reference));
            var archivePath=Path.Combine(root,ArchiveName);
            var legacyPath=Path.Combine(root,prefix+"-"+Hex(manifestDigest)+".tar");
            foreach (var cachedPath in new[] { archivePath, legacyPath })
            {
                var cachedMetadata = cachedPath + ".json";
                if (!File.Exists(cachedMetadata)) continue;
                SeedPreparation.RequireRegular(cachedMetadata);
                RegistryImageMetadata? saved=null;
                try {saved=JsonSerializer.Deserialize<RegistryImageMetadata>(await File.ReadAllTextAsync(cachedMetadata,ct));} catch(JsonException){}
                if(saved is not null&&saved.ManifestDigest==manifestDigest&&saved.ConfigDigest==configDescriptor.GetProperty("digest").GetString()&&saved.RootFsDiffIds.SequenceEqual(diffIds)&&saved.ImportReference==description.ImportReference&&saved.ArchivePath==cachedPath&&await ValidAsync(cachedPath,saved.ArchiveSha256,saved.ArchiveBytes,ct))
                {
                    if (cachedPath != archivePath)
                    {
                        saved = saved with { ArchivePath = archivePath };
                        await PublishArchiveAsync(cachedPath, archivePath, saved, ct);
                    }
                    PruneCache(root, prefix, archivePath);
                    progress?.Report(new(source.CacheComponent,source.Reference,"Уже подготовлен"));
                    return new(saved,lease);
                }
            }
            if(isInstalled is not null&&await isInstalled(description,ct))
            {
                PruneCache(root, prefix, null);
                progress?.Report(new(source.CacheComponent,source.Reference,"Уже подготовлен на сервере"));
                return new(description,lease);
            }
            var layerPaths=new List<string>();
            for(var i=0;i<layers.Length;i++)
            {
                var media=layers[i].GetProperty("mediaType").GetString();
                var gzip=media is "application/vnd.oci.image.layer.v1.tar+gzip" or "application/vnd.docker.image.rootfs.diff.tar.gzip";
                if(!gzip&&media!="application/vnd.oci.image.layer.v1.tar")throw new IOException("Registry: неподдерживаемый формат слоя: "+media);
                var blob=await BlobAsync(root,baseUrl,layers[i],source,progress,ct);
                var target=Path.Combine(root,"layer-"+Hex(diffIds[i])+".tar");
                if(!await ValidAsync(target,Hex(diffIds[i]),null,ct))
                {
                    var temporary=target+"."+Guid.NewGuid().ToString("N")+".partial";
                    using var cleanup = Storage.TemporaryCleanup.Track(temporary, ProjectFiles.ProjectFileCleanup.File,
                        "2. Временный файл подготовки SonarScanner удаляется при завершении операции, включая обработанный сбой");
                    try
                    {
                        await using(var input=File.OpenRead(blob))
                        await using(var output=File.Create(temporary))
                        {
                            if(gzip){using var unpack=new GZipStream(input,CompressionMode.Decompress);await CopyBoundedAsync(unpack,output,MaximumBlob,ct);}
                            else await CopyBoundedAsync(input,output,MaximumBlob,ct);
                        }
                        if(!await ValidAsync(temporary,Hex(diffIds[i]),null,ct))throw new IOException("Registry: контрольная сумма распакованного слоя не совпала.");
                        File.Move(temporary,target,true);
                    }
                    finally {File.Delete(temporary);}
                }
                layerPaths.Add(target);
            }
            var importReference="local/v8-ci-scanner-import:"+Hex(manifestDigest);
            var temporaryArchive=archivePath+"."+Guid.NewGuid().ToString("N")+".partial";
            using var archiveCleanup = Storage.TemporaryCleanup.Track(temporaryArchive, ProjectFiles.ProjectFileCleanup.File,
                "2. Временный архив SonarScanner удаляется при завершении подготовки, включая обработанный сбой");
            try
            {
                progress?.Report(new(source.CacheComponent,ArchiveName,"Подготовка архива"));
                await using(var output=File.Create(temporaryArchive))
                await using(var writer=new TarWriter(output,TarEntryFormat.Pax))
                {
                    using var data=new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new[]{new {Config="config.json",RepoTags=new[]{importReference},Layers=layerPaths.Select((_,i)=>$"layer-{i}.tar").ToArray()}}));
                    await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile,"manifest.json"){DataStream=data},ct);
                    await WriteFileAsync(writer,"config.json",configPath,ct);
                    for(var i=0;i<layerPaths.Count;i++)await WriteFileAsync(writer,$"layer-{i}.tar",layerPaths[i],ct);
                }
                ct.ThrowIfCancellationRequested();
                RegistryImageMetadata result;
                await using (var archive = File.OpenRead(temporaryArchive))
                    result=description with {ArchivePath=archivePath,ArchiveSha256=Convert.ToHexStringLower(await SHA256.HashDataAsync(archive,ct)),ArchiveBytes=archive.Length};
                await PublishArchiveAsync(temporaryArchive, archivePath, result, ct);
                PruneCache(root, prefix, archivePath);
                return new(result,lease);
            }
            finally {File.Delete(temporaryArchive);}
        }
        catch {lease.Dispose();throw;}
    }

    private static async Task PublishArchiveAsync(string source, string destination, RegistryImageMetadata metadata, CancellationToken ct)
    {
        var metadataPath = destination + ".json";
        var temporary = metadataPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(metadata), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(source, destination, true);
            File.Move(temporary, metadataPath, true);
        }
        finally { File.Delete(temporary); }
    }

    // Called with the cache lock held, after the current image has been verified.
    private static void PruneCache(string root, string prefix, string? keepArchive)
    {
        foreach (var path in Directory.EnumerateFiles(root))
        {
            if (path == keepArchive || keepArchive is not null && path == keepArchive + ".json") continue;
            var name = Path.GetFileName(path);
            if (!Regex.IsMatch(name, $@"\A(?:(?:{Regex.Escape(ArchiveName)}|{prefix}-[0-9a-f]{{64}}\.tar)(?:\.json)?|blob-[0-9a-f]{{64}}|layer-[0-9a-f]{{64}}\.tar)(?:\.(?:[0-9a-f]{{32}}\.)?partial)?\z")) continue;
            try
            {
                if (!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
    private static async Task WriteFileAsync(TarWriter writer,string name,string path,CancellationToken ct)
    {await using var input=File.OpenRead(path);await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile,name){DataStream=input},ct);}
    private async Task<string> BlobAsync(string root,string baseUrl,JsonElement descriptor,RegistryImageSource source,IProgress<OfflinePreparationProgress>? progress,CancellationToken ct)
    {
        var hash=Hex(descriptor.GetProperty("digest").GetString()!);var bytes=descriptor.GetProperty("size").GetInt64();
        if(bytes<=0||bytes>MaximumBlob)throw new IOException("Registry: недопустимый размер blob.");
        var path=Path.Combine(root,"blob-"+hash);
        if(await ValidAsync(path,hash,bytes,ct))return path;
        progress?.Report(new(source.CacheComponent,hash[..12],"Скачивание",0,bytes));
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".partial";
        using var cleanup = Storage.TemporaryCleanup.Track(temporary, ProjectFiles.ProjectFileCleanup.File,
            "2. Временный файл загрузки SonarScanner удаляется при завершении операции, включая обработанный сбой");
        try
        {
            using var response=await GetAsync(new(baseUrl+"/blobs/sha256:"+hash),true,ct);
            await using(var input=await response.Content.ReadAsStreamAsync(ct))
            await using(var output=File.Create(temporary))await CopyBoundedAsync(input,output,bytes,ct);
            if(!await ValidAsync(temporary,hash,bytes,ct))throw new IOException("Registry: контрольная сумма blob не совпала.");
            File.Move(temporary,path,true);return path;
        }
        finally {File.Delete(temporary);}
    }
    private async Task<byte[]> MetadataAsync(string url,CancellationToken ct)
    {
        using var response=await GetAsync(new(url),false,ct);
        await using var input=await response.Content.ReadAsStreamAsync(ct);using var output=new MemoryStream();
        await CopyBoundedAsync(input,output,4<<20,ct);return output.ToArray();
    }
    private async Task<HttpResponseMessage> GetAsync(Uri uri,bool blob,CancellationToken ct)
    {
        for(var attempt=0;attempt<7;attempt++)
        {
            if(uri.Scheme!="https"||uri.UserInfo.Length!=0)throw new IOException("Registry: небезопасный адрес.");
            using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            request.Headers.Accept.ParseAdd("application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json");
            if(uri.Host=="registry-1.docker.io"&&bearer is not null)request.Headers.Authorization=new("Bearer",bearer);
            var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(response.StatusCode==HttpStatusCode.Unauthorized&&uri.Host=="registry-1.docker.io"&&attempt==0)
            {
                var challenge=response.Headers.WwwAuthenticate.FirstOrDefault(value=>value.Scheme=="Bearer")?.Parameter??"";
                response.Dispose();
                var fields=Regex.Matches(challenge,"([a-z]+)=\"([^\"]*)\"").ToDictionary(match=>match.Groups[1].Value,match=>match.Groups[2].Value);
                if(!fields.TryGetValue("realm",out var realm)||realm!="https://auth.docker.io/token"||!fields.TryGetValue("service",out var service)||service!="registry.docker.io"||!fields.TryGetValue("scope",out var scope)||!Regex.IsMatch(scope,@"\Arepository:[a-z0-9._/-]+:pull\z"))throw new IOException("Registry: неверный адрес авторизации.");
                using var tokenResponse=await http.GetAsync(realm+"?service="+Uri.EscapeDataString(service)+"&scope="+Uri.EscapeDataString(scope),ct);
                tokenResponse.EnsureSuccessStatusCode();
                using var token=JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));bearer=token.RootElement.GetProperty("token").GetString();continue;
            }
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var next=response.Headers.Location;response.Dispose();
                if(!blob||next is null||!next.IsAbsoluteUri||next.Scheme!="https"||next.UserInfo.Length!=0)throw new IOException("Registry: недопустимый redirect.");
                uri=next;continue;
            }
            if(!response.IsSuccessStatusCode){var status=response.StatusCode;response.Dispose();throw new IOException($"Registry: HTTP {(int)status}; повторите подготовку позже.");}
            return response;
        }
        throw new IOException("Registry: слишком много перенаправлений.");
    }
    private static async Task CopyBoundedAsync(Stream input,Stream output,long limit,CancellationToken ct)
    {
        var buffer=new byte[128*1024];long total=0;int count;
        while((count=await input.ReadAsync(buffer,ct))>0){total=checked(total+count);if(total>limit)throw new IOException("Registry: превышен размер файла.");await output.WriteAsync(buffer.AsMemory(0,count),ct);}
    }
    private static async Task<bool> ValidAsync(string path,string hash,long? bytes,CancellationToken ct)
    {
        if(!File.Exists(path))return false;SeedPreparation.RequireRegular(path);
        await using var input=File.OpenRead(path);
        return (!bytes.HasValue||input.Length==bytes)&&Convert.ToHexStringLower(await SHA256.HashDataAsync(input,ct))==hash;
    }
}

internal static class SonarScannerDownload
{
    internal const string Reference="sonarsource/sonar-scanner-cli:latest";
    internal static readonly RegistryImageSource Source=new("sonarsource/sonar-scanner-cli","latest","linux","amd64","06_SonarScanner");
    internal static bool IsArchiveName(string name) => name == RegistryImageDownload.ArchiveName
        || Regex.IsMatch(name, $@"\A{Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Reference)))}-[0-9a-f]{{64}}\.tar\z");
    internal static async Task<RegistryImageBundle> PrepareAsync(string directory,CancellationToken ct,IProgress<OfflinePreparationProgress>? progress=null,
        Func<RegistryImageMetadata,CancellationToken,Task<bool>>? isInstalled=null)
    {
        using var handler=new HttpClientHandler{AllowAutoRedirect=false};using var http=new HttpClient(handler){Timeout=TimeSpan.FromMinutes(30)};
        return await new RegistryImageDownload(http).PrepareAsync(Source,directory,ct,progress,isInstalled);
    }
}
