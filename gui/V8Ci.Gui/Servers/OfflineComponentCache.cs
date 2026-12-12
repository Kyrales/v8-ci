using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

internal sealed record OfflineArtifact(string Name,string Source,string Sha256,long Bytes);
public sealed record OfflinePreparationProgress(string Component,string File,string State,long Bytes=0,long Total=0);
internal sealed record CachedOfflineFile(string RelativePath,string Sha256,long Bytes);
internal sealed record OfflineCacheManifest(string Identity,CachedOfflineFile[] Files,CachedOfflineFile[] Derived,string[] Retired);

// One lease per component is held until the caller has finished reading its files.
// Updates to other components remain independent; no old file is deleted under a reader.
internal sealed class OfflineComponentCache(Func<OfflineArtifact,CancellationToken,Task<Stream>> openSource)
{
    internal static readonly IReadOnlySet<string> Components = new HashSet<string> { "01_AstraLinux", "02_SystemPackages", "03_Scrot", "04_Fonts", "05_v8-runner" };

    internal async Task<OfflineComponentLease> PrepareAsync(string directory,string component,string version,
        IReadOnlyList<OfflineArtifact> artifacts,CancellationToken ct,IProgress<OfflinePreparationProgress>? progress=null,
        Func<IReadOnlyList<string>,CancellationToken,Task>? validate=null)
    {
        if(!Components.Contains(component) || !Regex.IsMatch(version,@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,100}\z"))throw new IOException("Недопустимое имя компонента или версии.");
        if(!Path.IsPathFullyQualified(directory))throw new IOException("Выберите полный путь к каталогу файлов для образа.");
        if(artifacts.Count==0 || artifacts.Select(item=>item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=artifacts.Count)
            throw new IOException("Пустой или неоднозначный состав компонента.");
        foreach(var item in artifacts)
            if(!Regex.IsMatch(item.Name,@"\A[A-Za-z0-9][A-Za-z0-9._%+~-]{0,200}\z") || !Regex.IsMatch(item.Sha256,@"\A[0-9a-f]{64}\z") || item.Bytes<=0)
                throw new IOException("Неверные данные файла компонента.");
        directory=Path.GetFullPath(directory);
        EnsureDirectory(directory);
        var root=Path.Combine(directory,component);EnsureDirectory(root);
        var guard=await LockAsync(Path.Combine(root,".v8-ci-lock"),ct);
        try
        {
            var identity=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(artifacts))));
            var currentDirectory=root;
            var manifestPath=Path.Combine(root,".v8-ci-manifest.json");
            if(File.Exists(manifestPath))SeedPreparation.RequireRegular(manifestPath);
            OfflineCacheManifest? previous=null;
            if(File.Exists(manifestPath))
            {
                try{previous=JsonSerializer.Deserialize<OfflineCacheManifest>(await File.ReadAllTextAsync(manifestPath,ct));}
                catch(JsonException error){throw new IOException("Повреждён manifest компонента: "+component,error);}
                if(previous is null || previous.Files is null || previous.Derived is null || previous.Retired is null ||
                    previous.Files.Any(file=>file is null) || previous.Derived.Any(file=>file is null) || previous.Retired.Any(string.IsNullOrEmpty))
                    throw new IOException("Повреждён manifest компонента: "+component);
            }
            var files=artifacts.Select(item=>new CachedOfflineFile(item.Name,item.Sha256,item.Bytes)).ToArray();
            var pending=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var backups=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var installed=new List<string>();
            var committed=false;
            try
            {
                for(var i=0;i<files.Length;i++)
                {
                    var item=artifacts[i];var file=files[i];var destination=OwnedPath(root,file.RelativePath);
                    progress?.Report(new(component,item.Name,"Проверка файлов на ПК"));
                    if(await ValidAsync(root,file,ct))
                    {
                        progress?.Report(new(component,item.Name,"Готов, без изменений"));continue;
                    }
                    var reusable=previous?.Files.FirstOrDefault(old=>old.Sha256==file.Sha256 && old.Bytes==file.Bytes);
                    var temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
                    try
                    {
                        await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,128*1024,FileOptions.Asynchronous))
                        {
                            if(reusable is not null && await ValidAsync(root,reusable,ct))
                            {
                                await using var source=File.OpenRead(OwnedPath(root,reusable.RelativePath));
                                await source.CopyToAsync(output,ct);
                            }
                            else
                            {
                                progress?.Report(new(component,item.Name,"Загружается",0,item.Bytes));
                                await using var source=await openSource(item,ct);
                                var buffer=new byte[128*1024];long received=0;
                                while(true)
                                {
                                    var count=await source.ReadAsync(buffer,ct);if(count==0)break;
                                    received=checked(received+count);
                                    if(received>item.Bytes)throw new IOException("Источник вернул файл больше ожидаемого: "+item.Name);
                                    await output.WriteAsync(buffer.AsMemory(0,count),ct);
                                    progress?.Report(new(component,item.Name,"Загружается",received,item.Bytes));
                                }
                            }
                        }
                        await using(var check=File.OpenRead(temporary))
                            if(check.Length!=item.Bytes || Convert.ToHexStringLower(await SHA256.HashDataAsync(check,ct))!=item.Sha256)
                                throw new IOException("Загруженный файл не прошёл проверку: "+item.Name);
                        _=OwnedPath(root,file.RelativePath);
                        pending.Add(destination,temporary);temporary="";
                        progress?.Report(new(component,item.Name,"Готов"));
                    }
                    finally{if(File.Exists(temporary))File.Delete(temporary);}
                }
                // Validate semantic content before retiring the previous usable component.
                if(validate is not null)await validate(files.Select(file=>
                {
                    var destination=OwnedPath(root,file.RelativePath);
                    return pending.GetValueOrDefault(destination,destination);
                }).ToArray(),ct);
                var retained=files.Select(item=>item.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var derived=new List<CachedOfflineFile>();
                if(previous?.Identity==identity)
                    foreach(var old in previous.Derived)
                    {
                        if(!await ValidAsync(root,old,ct))continue;
                        var name=Path.GetFileName(old.RelativePath);var destination=OwnedPath(root,name);
                        if(retained.Contains(name))throw new IOException("Производный файл совпадает с дистрибутивом.");
                        if(old.RelativePath!=name)
                        {
                            var temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
                            File.Copy(OwnedPath(root,old.RelativePath),temporary);pending.Add(destination,temporary);
                        }
                        derived.Add(old with{RelativePath=name});
                    }
                retained.UnionWith(derived.Select(item=>item.RelativePath));
                var retired=(previous?.Retired??[]).Concat((previous?.Files??[]).Concat(previous?.Derived??[]).Select(item=>item.RelativePath))
                    .Where(path=>!retained.Contains(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var manifest=new OfflineCacheManifest(identity,files,derived.ToArray(),retired);
                foreach(var (destination,temporary) in pending)
                {
                    _=OwnedPath(root,Path.GetRelativePath(root,destination));
                    if(File.Exists(destination))
                    {
                        var relative=Path.GetRelativePath(root,destination).Replace('\\','/');
                        if(!(previous?.Files??[]).Concat(previous?.Derived??[]).Any(file=>
                            string.Equals(file.RelativePath,relative,StringComparison.OrdinalIgnoreCase)))
                            throw new IOException("Файл уже существует и не принадлежит набору v8-ci: "+destination);
                        var backup=destination+"."+Guid.NewGuid().ToString("N")+".backup";
                        File.Move(destination,backup);backups.Add(destination,backup);
                    }
                    File.Move(temporary,destination);installed.Add(destination);
                }
                await SaveAsync(manifestPath,manifest,ct);
                committed=true;
                // Save retirement before deleting: an interrupted cleanup resumes on the next acquisition.
                foreach(var relative in retired)
                {
                    var path=OwnedPath(root,relative);
                    if(File.Exists(path)){SeedPreparation.RequireRegular(path);File.Delete(path);}
                    var parent=Path.GetDirectoryName(path)!;
                    if(parent!=root && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())Directory.Delete(parent);
                }
                manifest=manifest with{Retired=[]};await SaveAsync(manifestPath,manifest,ct);
                return new(root,currentDirectory,manifestPath,manifest,guard);
            }
            catch
            {
                if(!committed)
                {
                    foreach(var file in installed)if(File.Exists(file))File.Delete(file);
                    foreach(var (destination,backup) in backups)File.Move(backup,destination,true);
                }
                throw;
            }
            finally
            {
                foreach(var temporary in pending.Values)if(File.Exists(temporary))File.Delete(temporary);
                // Failed rollback must retain the only remaining copy of the old component.
                if(committed)foreach(var backup in backups.Values)if(File.Exists(backup))File.Delete(backup);
            }
        }
        catch{guard.Dispose();throw;}
    }

    internal static string OwnedPath(string root,string relative)
    {
        if(Path.IsPathRooted(relative) || relative.Split('/','\\').Any(part=>part is ".." or "." or ""))throw new IOException("Неверный путь в manifest компонента.");
        var path=Path.GetFullPath(relative,root);
        if(!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new IOException("Файл вне каталога компонента.");
        for(var current=path;current is not null;current=Path.GetDirectoryName(current))
            if(File.Exists(current)||Directory.Exists(current))SeedPreparation.RequireRegular(current);
        return path;
    }

    private static void EnsureDirectory(string directory)
    {
        var ancestor=directory;while(!Directory.Exists(ancestor))ancestor=Path.GetDirectoryName(ancestor)??throw new IOException("Каталог недоступен.");
        SeedPreparation.RequireRegular(ancestor);Directory.CreateDirectory(directory);SeedPreparation.RequireRegular(directory);
    }

    internal static async Task<bool> ValidAsync(string root,CachedOfflineFile file,CancellationToken ct)
    {
        var path=OwnedPath(root,file.RelativePath);if(!File.Exists(path))return false;
        await using var source=File.OpenRead(path);
        return source.Length==file.Bytes && Convert.ToHexStringLower(await SHA256.HashDataAsync(source,ct))==file.Sha256;
    }

    internal static async Task SaveAsync(string path,OfflineCacheManifest manifest,CancellationToken ct)
    {
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{await File.WriteAllTextAsync(temporary,JsonSerializer.Serialize(manifest,V8Ci.Gui.Storage.SettingsJson.Options),ct);File.Move(temporary,path,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }

    private static async Task<FileStream> LockAsync(string path,CancellationToken ct)
    {
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            if(File.Exists(path))SeedPreparation.RequireRegular(path);
            try{return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
            catch(IOException error) when((error.HResult&0xffff) is 32 or 33){await Task.Delay(100,ct);}
        }
    }
}

internal sealed class OfflineComponentLease(string root,string directory,string manifestPath,OfflineCacheManifest manifest,FileStream guard):IDisposable
{
    internal string DirectoryPath=>directory;
    internal IReadOnlyList<string> Files=>manifest.Files.Select(file=>OfflineComponentCache.OwnedPath(root,file.RelativePath)).ToArray();
    internal async Task<string?> FindDerivedAsync(string name,CancellationToken ct)
    {
        var file=manifest.Derived.FirstOrDefault(file=>Path.GetFileName(file.RelativePath)==name);
        return file is not null && await OfflineComponentCache.ValidAsync(root,file,ct)?OfflineComponentCache.OwnedPath(root,file.RelativePath):null;
    }
    internal async Task RegisterDerivedAsync(string path,CancellationToken ct)
    {
        var relative=Path.GetRelativePath(root,path).Replace('\\','/');_=OfflineComponentCache.OwnedPath(root,relative);
        await using var source=File.OpenRead(path);
        var file=new CachedOfflineFile(relative,Convert.ToHexStringLower(await SHA256.HashDataAsync(source,ct)),source.Length);
        manifest=manifest with{Derived=manifest.Derived.Where(item=>item.RelativePath!=relative).Append(file).ToArray()};
        await OfflineComponentCache.SaveAsync(manifestPath,manifest,ct);
    }
    public void Dispose()=>guard.Dispose();
}
