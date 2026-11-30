using System.Text.Json;

namespace V8Ci.Gui.Servers;

public sealed record ServerRunImage(string Reference, string Id);

internal static class ServerRunImages
{
    private static string Key(LocalProjectKey project)
    {
        var key=project.Canonical();
        return JsonSerializer.Serialize(new[]{key.ProjectId,key.ConfigurationPath});
    }
    internal static ServerRunImage? Direct(ServerProfile profile,LocalProjectKey project)=>profile.DirectImages.GetValueOrDefault(Key(project));
    internal static string? Get(ServerProfile profile,LocalProjectKey project)=>string.IsNullOrWhiteSpace(profile.CiProvider)
        ?Direct(profile,project)?.Reference:profile.WorkingImage;
    internal static ServerProfile WithSelection(ServerProfile profile,LocalProjectKey project,string reference,string id="")
    {
        var images=new Dictionary<string,ServerRunImage>(profile.DirectImages){[Key(project)]=new(reference,id)};
        return profile with{DirectImages=images};
    }
    internal static bool IsProtected(ServerProfile profile,ServerImage image)=>profile.DirectImages.Values.Any(value=>
        value.Id==image.Id||value.Reference==image.Reference||image.Digests.Contains(value.Reference,StringComparer.Ordinal));
}
