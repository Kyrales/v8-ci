using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal static string SystemStorageScript(string root,string operation,string revision,string mode,
        IReadOnlyList<OfflineComponentFile> files,OfflineImageBundle? bundle=null)
    {
        var manifest=files.Select(file=>new
            {path=file.RelativePath,sha256=file.Sha256,bytes=file.Bytes}).ToArray();
        var metadata=bundle is null?null:new {bundle.BaseLayers,bundle.LocalReference,bundle.SourceManifestDigest,bundle.RecipeRevision};
        var payload=Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {entries=manifest,metadata})));
        var script=DockerRecipeTemplate.Render("remote-system-storage.py",new Dictionary<string,string>(),false);
        return "# v8-ci-system-storage "+mode+"\npython3 - "+string.Join(" ",new[]{root,operation,revision,mode,payload}.Select(Quote))+" <<'V8CI_SYSTEM_STORAGE'\n"+script+"\nV8CI_SYSTEM_STORAGE\n";
    }

    internal async Task<OfflineImageBundle?> TryReadServerSystemBundleAsync(CancellationToken ct)
    {
        await EnsureStorageLocksAsync(ct);
        var expected=OfflineImageBundle.InstalledSystemDescription();
        var result=await ssh.RunAsync(SystemStorageScript(root,root,expected.RecipeRevision,"describe",[]),ct,timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode==44)return null;
        if(result.ExitCode!=0)throw new IOException("Не удалось проверить сохранённый системный набор: "+result.Error);
        using var document=JsonDocument.Parse(result.Output);
        var data=document.RootElement;var metadata=data.GetProperty("metadata");
        var bundle=new OfflineImageBundle
        {
            RecipeRevision=metadata.GetProperty("RecipeRevision").GetString()!,
            LocalReference=metadata.GetProperty("LocalReference").GetString()!,
            SourceManifestDigest=metadata.GetProperty("SourceManifestDigest").GetString()!,
            BaseLayers=metadata.GetProperty("BaseLayers").EnumerateArray().Select(item=>item.GetString()!).ToArray(),
            ServerSourcesOnly=true,
            Files=data.GetProperty("entries").EnumerateArray().Select(item=>
            {
                var relative=item.GetProperty("path").GetString()!;
                return new OfflineComponentFile(relative.Split('/')[0],relative.Split('/')[1],relative,
                    item.GetProperty("sha256").GetString()!,item.GetProperty("bytes").GetInt64());
            }).ToArray()
        };
        if(bundle.RecipeRevision!=expected.RecipeRevision||bundle.LocalReference!=expected.LocalReference||bundle.SourceManifestDigest!=expected.SourceManifestDigest)
            throw new IOException("Сохранённый системный набор не соответствует текущему каталогу.");
        _=new OfflineSystemBuild(bundle.RecipeRevision,bundle.LocalReference,bundle.SourceManifestDigest,bundle.BaseLayers);
        var catalog=OfflineImageBundle.Catalog();
        var expectedFiles=catalog.Components.Where(pair=>pair.Key!="01_AstraLinux").SelectMany(pair=>pair.Value.Select(file=>
            (Path:pair.Key+"/"+file.Name,file.Sha256,file.Bytes))).OrderBy(item=>item.Path,StringComparer.Ordinal).ToArray();
        var savedFiles=bundle.Files.Where(file=>file.Component!="01_AstraLinux").Select(file=>
            (Path:file.RelativePath,file.Sha256,file.Bytes)).OrderBy(item=>item.Path,StringComparer.Ordinal).ToArray();
        if(!expectedFiles.SequenceEqual(savedFiles)||bundle.Files.Count(file=>file.RelativePath=="01_AstraLinux/base-image.tar")!=1)
            throw new IOException("Сохранённые системные файлы не соответствуют каталогу.");
        return bundle;
    }

    private async Task<HashSet<string>> ReuseSystemSourcesAsync(string operation,OfflineSystemBuild definition,
        IReadOnlyList<OfflineComponentFile> files,CancellationToken ct)
    {
        await EnsureStorageLocksAsync(ct);
        var result=await ssh.RunAsync(SystemStorageScript(root,operation,definition.Revision,"reuse",files),ct,
            timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode!=0)throw new IOException("Не удалось проверить общие системные источники: "+result.Error);
        return result.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(line=>line.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
    }
}
