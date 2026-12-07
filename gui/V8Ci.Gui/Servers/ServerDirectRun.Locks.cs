using System.IO;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    private static string DirectStoragePermissions =>
        DockerRecipeTemplate.Render("storage-permissions.py",new Dictionary<string,string>(),false)+"\n"+"""
import pathlib
home=pathlib.Path(p['home'])
root=pathlib.Path(p['stateRoot'])
storage_root(root,create=True)
if home.parent != root:
 working_directory(home.parent,create=True)
working_directory(home,create=True)
"""+"\n";

    private async Task<(string[] Roots, string[] SharedRoots)> RewriteLockRootsAsync(JsonNode config, string directory,
        IReadOnlyDictionary<string,string> environment,CancellationToken ct, IReadOnlySet<string>? serverEnvKeys = null)
    {
        var locations=new List<(JsonObject Locks,string Identity)>();
        var roots=new HashSet<string>(StringComparer.Ordinal);
        var shared=new HashSet<string>(StringComparer.Ordinal);
        var home=DirectStateRoot+"/locks/direct";
        void Visit(JsonNode node)
        {
            if(node is JsonObject obj)
            {
                if(obj["locks"] is JsonObject locks && locks["root"] is JsonValue path && path.TryGetValue<string>(out var original))
                {
                    var expanded=Regex.Replace(original,@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",match=>
                        environment.TryGetValue(match.Groups[1].Value,out var value)?value:
                        serverEnvKeys?.Contains(match.Groups[1].Value)==true
                            ? throw new IOException($"Переменная каталога блокировок {match.Groups[1].Value} задана только в серверном CI_ENV_FILE и не может использоваться для локального пути до упаковки.")
                            : throw new IOException("Не задана переменная каталога блокировок: "+match.Groups[1].Value));
                    if(string.IsNullOrWhiteSpace(expanded) || expanded.Any(char.IsControl))
                        throw new IOException("Укажите корректный каталог блокировок проекта.");
                    var identity=expanded.StartsWith('/') ? expanded.TrimEnd('/') :
                        Path.GetFullPath(expanded,directory).Replace('\\','/').TrimEnd('/').ToUpperInvariant();
                    locations.Add((locks,identity));
                }
                foreach(var child in obj.Select(pair=>pair.Value).OfType<JsonNode>()) Visit(child);
            }
            else if(node is JsonArray array) foreach(var child in array.OfType<JsonNode>()) Visit(child);
        }
        Visit(config);
        if(locations.Count>0)
        {
            var allocation=await ssh.RunAsync("python3 -",ct,PythonParameters(new {stateRoot=DirectStateRoot,home,legacyHome=DirectStateRoot+"/direct-locks",identities=locations.Select(value=>value.Identity).Distinct().ToArray()})+DirectStoragePermissions+AllocateDirectory+"\n"+AllocateLockDirectories);
            if(allocation.ExitCode!=0)
                throw new IOException("Не удалось подготовить общие каталоги блокировок. "+allocation.Error);
            var mapped=JsonSerializer.Deserialize<Dictionary<string,string>>(allocation.Output)!;
            foreach(var (locks,identity) in locations)
            {
                var remote=mapped[identity]; locks["root"]=remote; roots.Add(remote);
                if(locks["mode"]?.GetValue<string>()=="shared") shared.Add(remote);
            }
        }
        return (roots.Order(StringComparer.Ordinal).ToArray(),shared.Order(StringComparer.Ordinal).ToArray());
    }
    internal const string AllocateLockDirectories="""
import hashlib
result={}
# Check the complete batch before allocating anything; old workers may open these paths later.
for identity in p['identities']:
 legacy=pathlib.Path(p['legacyHome'])/hashlib.sha256(identity.encode('utf-8')).hexdigest()
 if legacy.exists() or legacy.is_symlink(): raise RuntimeError('legacy direct locks require migration; finish operations and migrate server locks')
for identity in p['identities']:
 name=pathlib.PurePosixPath(identity).name.lower()
 result[identity]=str(allocate(pathlib.Path(p['home']),name,identity,'.resource.json'))
print(json.dumps(result))
""";

}
