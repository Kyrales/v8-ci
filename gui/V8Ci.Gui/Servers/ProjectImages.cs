using System.Text.RegularExpressions;
using System.Text;
using System.Security.Cryptography;

namespace V8Ci.Gui.Servers;

internal static class ProjectImages
{
    internal const string Label = "v8-ci.project";
    internal static string Name(string value) => Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
    internal static string Identity(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Normalize().ToLowerInvariant()))).ToLowerInvariant();
    internal static string Repository(string reference)
    {
        var value=reference.Split('@')[0];var colon=value.LastIndexOf(':');
        return colon>value.LastIndexOf('/')?value[..colon]:value;
    }
    internal static bool Matches(ServerImage image,string name,IEnumerable<string?> related)
    {
        var references=related.Where(value=>!string.IsNullOrWhiteSpace(value)).Select(value=>value!).ToArray();
        if(references.Any(value=>image.Reference==value||image.Id==value||image.Digests.Contains(value)))return true;
        if(!string.IsNullOrWhiteSpace(image.ProjectName))return image.ProjectName==Identity(name);
        var repository=Repository(image.Reference);
        if(references.Any(value=>!value.StartsWith("sha256:",StringComparison.Ordinal)&&Repository(value)==repository))return true;
        var leaf=Name(repository.Split('/').Last());var normalized=Name(name);
        return normalized.Length>0&&("-"+leaf+"-").Contains("-"+normalized+"-",StringComparison.Ordinal);
    }
}
