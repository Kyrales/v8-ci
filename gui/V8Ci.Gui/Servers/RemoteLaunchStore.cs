using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace V8Ci.Gui.Servers;

internal sealed record RemoteLaunchReceipt(string? PipelineId, bool Unknown);

internal sealed class RemoteLaunchStore(string? directory = null)
{
    private readonly string root = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".v8-ci","launches");

    private string Location(ServerProfile profile) => Path.Combine(root,Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('|',profile.Id,profile.CiProvider,profile.ProjectUrl,profile.CiProjectId)))) + ".json");

    public RemoteLaunchReceipt? Read(ServerProfile profile)
    {
        var file = Location(profile);
        return File.Exists(file) ? JsonSerializer.Deserialize<RemoteLaunchReceipt>(File.ReadAllBytes(file)) : null;
    }

    public bool TryBegin(ServerProfile profile)
    {
        Directory.CreateDirectory(root);
        var path = Location(profile);
        FileStream gate;
        try
        {
            gate = new FileStream(path + ".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        }
        catch (IOException) when (File.Exists(path + ".lock")) { return false; }
        using (gate)
        {
            if (Read(profile)?.Unknown == true) return false;
            Store(profile,new RemoteLaunchReceipt(null,true));
            return true;
        }
    }

    public void Store(ServerProfile profile,RemoteLaunchReceipt receipt)
    {
        Directory.CreateDirectory(root);
        var path = Location(profile);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                JsonSerializer.Serialize(file,receipt);
                file.Flush(true);
            }
            File.Move(temporary,path,true);
        }
        finally { File.Delete(temporary); }
    }
}
