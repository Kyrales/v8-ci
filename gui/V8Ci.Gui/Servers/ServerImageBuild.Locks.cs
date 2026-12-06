using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;
public sealed partial class ServerImageBuild
{
    internal static string ImageLockRelativePath(string reference)
    {
        ComponentImageRecipe.ValidateReference(reference);
        var split=reference.LastIndexOf(':');
        var repository=split>reference.LastIndexOf('/')?reference[..split]:reference;
        var tag=split>reference.LastIndexOf('/')?reference[(split+1)..]:"latest";
        return "locks/images/"+string.Join('/',repository.Split('/').Select(Uri.EscapeDataString))+"/"+Uri.EscapeDataString(tag)+".lock";
    }
    private async Task EnsureStorageLocksAsync(CancellationToken ct,string? reference=null,string[]? directories=null)
    {
        var locks=new List<string[]>{new[]{".input-store.lock","locks/inputs.lock"},
            new[]{".software-manifest.lock","locks/software-manifest.lock"},new[]{".system-inputs.lock","locks/system-inputs.lock"}};
        if(reference is not null)locks.Add([".image-tag-"+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reference)))+".lock",ImageLockRelativePath(reference)]);
        var payload=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new{Root=root,Locks=locks,Directories=directories??[]}));
        var result=await ssh.RunAsync("# v8-ci-storage-locks\npython3 - "+Quote(payload),ct,
            DockerRecipeTemplate.Render("readable-storage-locks.py",new Dictionary<string,string>(),false));
        if(result.ExitCode!=0)throw new IOException("Не удалось подготовить блокировки серверного хранилища: "+result.Error);
    }
}
