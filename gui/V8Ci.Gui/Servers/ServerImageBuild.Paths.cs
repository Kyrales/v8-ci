using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    private readonly Dictionary<Guid,string> operationPaths=[];
    private string OperationProjectIdentity=>profile.ProjectScope??profile.ProjectUrl??scope;
    internal static string? RepositoryName(string? remote)
    {
        if(string.IsNullOrWhiteSpace(remote))return null;
        var path=Uri.TryCreate(remote,UriKind.Absolute,out var uri)&&!uri.IsFile
            ?Uri.UnescapeDataString(uri.AbsolutePath):remote.Replace('\\','/');
        var name=path.TrimEnd('/').Split('/').Last().Split(':').Last();
        if(name.EndsWith(".git",StringComparison.OrdinalIgnoreCase))name=name[..^4];
        return string.IsNullOrWhiteSpace(name)?null:name;
    }
    private string? LocalProjectDirectoryName
    {
        get
        {
            if(profile.ProjectScope is not {} bound)return null;
            try
            {
                var parts=JsonSerializer.Deserialize<string[]>(bound);
                return parts is {Length:2}?Path.GetFileName(Path.GetDirectoryName(parts[1].Replace('\\',Path.DirectorySeparatorChar))):null;
            }
            catch(JsonException){return null;}
        }
    }
    private string LegacyOperationPath(Guid id)=>id!=Guid.Empty?$"{root}/ci-image-builds/{scope}/{id:N}":throw new ArgumentException("Не указан идентификатор сборки.");
    private async Task<string> ResolveOperationPathAsync(Guid id,CancellationToken ct,bool create=false,string[]? buildDirectories=null,bool confirmAbsence=false)
    {
        if(id==Guid.Empty)throw new ArgumentException("Не указан идентификатор сборки.");
        if(operationPaths.TryGetValue(id,out var cached))return cached;
        if(create)await EnsureStorageLocksAsync(ct,directories:buildDirectories);
        var label=profile.ProjectUrl is {} url&&Uri.TryCreate(url,UriKind.Absolute,out var uri)?Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').Last()):profile.ImageRepository??profile.Name;
        label=LocalProjectDirectoryName??label;
        if(label.EndsWith(".git",StringComparison.OrdinalIgnoreCase))label=label[..^4];
        var payload=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new{Root=root,Legacy=LegacyOperationPath(id),Scope=OperationProjectIdentity,Label=label,Id=id.ToString("N"),Create=create,ConfirmAbsence=confirmAbsence}));
        var script=DockerRecipeTemplate.Render("readable-image-operation.py",new Dictionary<string,string>(),false);
        var result=await ssh.RunAsync("# v8-ci-operation-path\npython3 - "+Quote(payload),ct,script);
        if(result.ExitCode!=0)throw new IOException("Не удалось определить каталог операции образа: "+result.Error);
        var path=result.Output.Trim();
        // Empty adapters have no remote filesystem; all real resolver executions print one absolute path.
        if(path.Length==0)return LegacyOperationPath(id);
        ValidateAbsolutePath(path);
        if(!path.StartsWith(root+"/ci-image-builds/",StringComparison.Ordinal))throw new IOException("Неверный каталог операции образа.");
        if(create||path!=LegacyOperationPath(id))operationPaths[id]=path;
        return path;
    }
}
