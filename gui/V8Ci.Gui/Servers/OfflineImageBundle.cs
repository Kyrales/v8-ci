using System.Formats.Tar;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

internal sealed record OfflineComponentFile(string Component,string LocalPath,string RelativePath,string Sha256,long Bytes);
internal sealed record OfflineBundleCatalog(int SchemaVersion,string Revision,string BaseReference,string BaseManifestDigest,string BaseMediaType,
    string FontChecksumSource,Dictionary<string,OfflineArtifact[]> Components);

internal sealed class OfflineImageBundle:IDisposable
{
    private readonly List<OfflineComponentLease> leases=[];
    internal string BaseArchivePath {get;set;}="";
    internal string LocalReference {get;set;}="";
    internal string SourceManifestDigest {get;set;}="";
    internal IReadOnlyList<string> BaseLayers {get;set;}=[];
    internal string RecipeRevision {get;set;}="";
    internal IReadOnlyList<OfflineComponentFile> Files {get;set;}=[];
    internal bool InstalledSystemOnly {get;set;}
    internal bool ServerSourcesOnly {get;set;}
    internal static OfflineImageBundle InstalledSystemDescription()
    {
        var catalog=Catalog();
        return new()
        {
            InstalledSystemOnly=true,
            RecipeRevision=SystemIdentity(catalog,DockerRecipeTemplate.Render("offline-system.Dockerfile",new Dictionary<string,string>(),false)),
            LocalReference="local/v8-ci-offline-astra:"+catalog.BaseManifestDigest[7..19],
            SourceManifestDigest=catalog.BaseManifestDigest
        };
    }
    internal static string SystemIdentity(OfflineBundleCatalog catalog,string recipe)
    {
        var contents=catalog.Components.OrderBy(pair=>pair.Key,StringComparer.Ordinal).Select(pair=>new
        {
            Component=pair.Key,
            Files=pair.Value.OrderBy(file=>file.Name,StringComparer.Ordinal).Select(file=>new{file.Name,file.Sha256,file.Bytes})
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            recipe.Replace("\r\n","\n",StringComparison.Ordinal)+"\n"+JsonSerializer.Serialize(contents))));
    }
    internal static OfflineBundleCatalog Catalog()
    {
        using var source=typeof(OfflineImageBundle).Assembly.GetManifestResourceStream("V8Ci.Gui.Offline.catalog.json")
            ??throw new IOException("В GUI отсутствует каталог автономных компонентов.");
        var result=JsonSerializer.Deserialize<OfflineBundleCatalog>(source)??throw new IOException("Пустой каталог компонентов.");
        if(result.SchemaVersion!=1)throw new IOException("Неизвестная версия каталога компонентов.");
        return result;
    }

    internal static async Task<OfflineImageBundle> PrepareAsync(string directory,CancellationToken ct,IProgress<OfflinePreparationProgress>? progress=null)
    {
        if(string.IsNullOrWhiteSpace(directory))throw new IOException("Укажите «Каталог файлов для образа на текущем ПК» в настройках SSH.");
        var result=new OfflineImageBundle();
        try
        {
            var catalog=Catalog();
            using var http=new HttpClient{Timeout=TimeSpan.FromMinutes(15)};
            http.DefaultRequestHeaders.UserAgent.ParseAdd("v8-ci-GUI");
            var source=new OfflineHttpSource(http);var cache=new OfflineComponentCache(source.OpenAsync);
            var fingerprint=SystemIdentity(catalog,DockerRecipeTemplate.Render("offline-system.Dockerfile",new Dictionary<string,string>(),false));
            result.RecipeRevision=fingerprint;result.SourceManifestDigest=catalog.BaseManifestDigest;
            result.LocalReference="local/v8-ci-offline-astra:"+catalog.BaseManifestDigest[7..19];
            var files=new List<OfflineComponentFile>();
            foreach(var component in catalog.Components.OrderBy(pair=>pair.Key,StringComparer.Ordinal))
            {
                var lease=await cache.PrepareAsync(directory,component.Key,catalog.Revision,component.Value,ct,progress);result.leases.Add(lease);
                if(component.Key=="01_AstraLinux")
                {
                    using(var config=JsonDocument.Parse(await File.ReadAllTextAsync(lease.Files[Array.FindIndex(component.Value,item=>item.Name=="config.json")],ct)))
                    {
                        if(config.RootElement.GetProperty("architecture").GetString()!="amd64" || config.RootElement.GetProperty("os").GetString()!="linux")
                            throw new IOException("Базовый образ должен быть Linux x64.");
                        result.BaseLayers=config.RootElement.GetProperty("rootfs").GetProperty("diff_ids").EnumerateArray().Select(item=>item.GetString()!).ToArray();
                    }
                    var archive=await lease.FindDerivedAsync("base-image.tar",ct);
                    if(archive is null)
                    {
                        progress?.Report(new(component.Key,"base-image.tar","Подготавливается"));
                        archive=Path.Combine(lease.DirectoryPath,"base-image.tar");
                        await BuildBaseArchiveAsync(lease,component.Value,catalog,result.LocalReference,archive,ct);
                        await lease.RegisterDerivedAsync(archive,ct);
                    }
                    result.BaseArchivePath=archive;
                    await using var content=File.OpenRead(archive);
                    files.Add(new(component.Key,archive,"01_AstraLinux/base-image.tar",Convert.ToHexStringLower(await SHA256.HashDataAsync(content,ct)),content.Length));
                }
                else
                    for(var i=0;i<component.Value.Length;i++)
                    {
                        var item=component.Value[i];files.Add(new(component.Key,lease.Files[i],component.Key+"/"+item.Name,item.Sha256,item.Bytes));
                    }
            }
            result.Files=files;return result;
        }
        catch{result.Dispose();throw;}
    }

    private static async Task BuildBaseArchiveAsync(OfflineComponentLease lease,OfflineArtifact[] artifacts,OfflineBundleCatalog catalog,
        string reference,string destination,CancellationToken ct)
    {
        var temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        try
        {
            await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,128*1024,FileOptions.Asynchronous))
            {
                await using var writer=new TarWriter(output,TarEntryFormat.Ustar,leaveOpen:true);
                async Task Bytes(string name,byte[] bytes)
                {
                    using var stream=new MemoryStream(bytes);
                    await writer.WriteEntryAsync(Entry(name,stream),ct);
                }
                await Bytes("manifest.json",JsonSerializer.SerializeToUtf8Bytes(new[]{new
                {
                    Config="blobs/sha256/"+artifacts.Single(item=>item.Name=="config.json").Sha256,
                    RepoTags=new[]{reference},
                    Layers=artifacts.Where(item=>item.Name.StartsWith("layer-",StringComparison.Ordinal)).Select(item=>"blobs/sha256/"+item.Sha256).ToArray()
                }}));
                for(var i=0;i<artifacts.Length;i++)
                {
                    if(artifacts[i].Name=="manifest.json")continue;
                    await using var source=File.OpenRead(lease.Files[i]);
                    await writer.WriteEntryAsync(Entry("blobs/sha256/"+artifacts[i].Sha256,source),ct);
                }
            }
            File.Move(temporary,destination,true);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }

    private static UstarTarEntry Entry(string name,Stream source)=>new(TarEntryType.RegularFile,name)
    {DataStream=source,ModificationTime=DateTimeOffset.UnixEpoch,Mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead|UnixFileMode.OtherRead};

    public void Dispose(){foreach(var lease in leases.AsEnumerable().Reverse())lease.Dispose();}
}
