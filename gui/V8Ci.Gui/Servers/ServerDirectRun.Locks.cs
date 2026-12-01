using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    private (string[] Roots, string[] SharedRoots) RewriteLockRoots(JsonNode config, string directory,
        IReadOnlyDictionary<string,string> environment)
    {
        var roots=new HashSet<string>(StringComparer.Ordinal);
        var shared=new HashSet<string>(StringComparer.Ordinal);
        var home=ServerSsh.ValidateAbsolutePath(profile.StateRoot).TrimEnd('/')+"/direct-locks/";
        void Visit(JsonNode node)
        {
            if(node is JsonObject obj)
            {
                if(obj["locks"] is JsonObject locks && locks["root"] is JsonValue path && path.TryGetValue<string>(out var original))
                {
                    var expanded=Regex.Replace(original,@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",match=>
                        environment.TryGetValue(match.Groups[1].Value,out var value)?value:
                        throw new IOException("Не задана переменная каталога блокировок: "+match.Groups[1].Value));
                    if(string.IsNullOrWhiteSpace(expanded) || expanded.Any(char.IsControl))
                        throw new IOException("Укажите корректный каталог блокировок проекта.");
                    var identity=expanded.StartsWith('/') ? expanded.TrimEnd('/') :
                        Path.GetFullPath(expanded,directory).Replace('\\','/').TrimEnd('/').ToUpperInvariant();
                    // Shared locks must survive submissions; never place them in a private workspace.
                    var remote=home+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
                    locks["root"]=remote;
                    roots.Add(remote);
                    if(locks["mode"]?.GetValue<string>()=="shared") shared.Add(remote);
                }
                foreach(var child in obj.Select(pair=>pair.Value).OfType<JsonNode>()) Visit(child);
            }
            else if(node is JsonArray array) foreach(var child in array.OfType<JsonNode>()) Visit(child);
        }
        Visit(config);
        return (roots.Order(StringComparer.Ordinal).ToArray(),shared.Order(StringComparer.Ordinal).ToArray());
    }
}
