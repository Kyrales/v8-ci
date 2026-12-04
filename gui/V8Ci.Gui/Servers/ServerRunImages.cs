using System.Text.Json;

namespace V8Ci.Gui.Servers;

public sealed record ServerRunImage(string Reference, string Id);
public sealed record ServerImageApproval(string Reference, string Id, bool EdtChecked, string Endpoint);

internal static class ServerRunImages
{
    private static string Key(LocalProjectKey project)
    {
        var key=project.Canonical();
        return JsonSerializer.Serialize(new[]{key.ProjectId,key.ConfigurationPath});
    }
    internal static ServerRunImage? Direct(ServerProfile profile,LocalProjectKey project)=>profile.DirectImages.GetValueOrDefault(Key(project));
    private static string Endpoint(ServerProfile profile) => JsonSerializer.Serialize(new object?[]
    {
        profile.Host.ToUpperInvariant(), profile.Port, profile.HostKeyFingerprint, profile.Username, profile.DockerConfigPath
    });

    internal static bool IsApproved(ServerProfile profile, LocalProjectKey project, ServerImage image, bool requiresEdt) =>
        string.IsNullOrWhiteSpace(profile.CiProvider) &&
        profile.ImageApprovals.GetValueOrDefault(Key(project)) is { } approvals &&
        approvals.Any(approval => approval.Endpoint == Endpoint(profile) &&
            approval.Reference == image.Reference && approval.Id == image.Id && (!requiresEdt || approval.EdtChecked));

    internal static ServerProfile WithApproval(ServerProfile profile, LocalProjectKey project, ServerImage image, bool edtChecked)
    {
        var key = Key(project);
        var endpoint = Endpoint(profile);
        var approvals = new Dictionary<string, ServerImageApproval[]>(profile.ImageApprovals);
        var current = approvals.GetValueOrDefault(key) ?? [];
        edtChecked |= IsApproved(profile, project, image, requiresEdt: true);
        approvals[key] = [..current.Where(item => item.Endpoint == endpoint && item.Reference != image.Reference),
            new(image.Reference, image.Id, edtChecked, endpoint)];
        return profile with { ImageApprovals = approvals };
    }
    internal static string? Get(ServerProfile profile,LocalProjectKey project)=>string.IsNullOrWhiteSpace(profile.CiProvider)
        ?Direct(profile,project)?.Reference:profile.WorkingImage;
    internal static ServerProfile WithSelection(ServerProfile profile,LocalProjectKey project,string reference,string id="")
    {
        RequireNoPendingDelivery(profile,reference,id);
        var images=new Dictionary<string,ServerRunImage>(profile.DirectImages){[Key(project)]=new(reference,id)};
        return profile with{DirectImages=images};
    }
    internal static void RequireNoPendingDelivery(ServerProfile profile,string reference,string id)
    {
        foreach(var pending in ServerProjectProfiles.Configurations(profile).Select(item=>item.LocalImageDelivery).OfType<LocalServerImageCheckpoint>())
        {
            var artifact=pending.Artifact;
            var inputs=artifact?.Inputs??pending.Inputs;
            var repository=inputs.TargetRepository;
            if(artifact?.Image.Id==id || artifact is not null && Docker.DockerResourceIdentity.Key("server",artifact.Image.Reference)==Docker.DockerResourceIdentity.Key("server",reference) ||
                repository is not null && Docker.DockerResourceIdentity.Key("server",Docker.LocalImageBuild.Reference(inputs,repository))==Docker.DockerResourceIdentity.Key("server",reference))
                throw new System.IO.IOException("Для этого образа ещё выполняется доставка. Завершите её перед выбором образа.");
        }
    }
    internal static bool IsProtected(ServerProfile profile,ServerImage image)=>ServerProjectProfiles.ProtectedImages(profile).Any(value=>
        value==image.Id||value==image.Reference||image.Digests.Contains(value,StringComparer.Ordinal));

    internal static ServerProfile WithoutDirectSelectionProtection(ServerProfile profile)=>profile with{DirectImages=[]};

    internal static bool IsRemovalProtected(ServerProfile profile, ServerImage image) =>
        ServerProjectProfiles.HasOperations(profile) || ServerProjectProfiles.ProtectedImages(profile, includeSelections: false)
            .Any(value => Docker.DockerResourceIdentity.Key("server",value)==Docker.DockerResourceIdentity.Key("server",image.Reference) ||
                value==image.Id || image.Digests.Contains(value,StringComparer.Ordinal));

    internal static async Task RemoveAsync(ServerProfile profile, ServerImage image, IServerSsh transport, CancellationToken ct)
    {
        if(IsRemovalProtected(profile,image))throw new System.IO.IOException("Образ используется для отката или незавершённой операции.");
        var registry = new ServerRegistry(transport,ServerImageTarget.Registry(profile),null,profile.DockerConfigPath,null,
            ServerProjectProfiles.ProtectedImages(profile,includeSelections:false));
        await registry.RemoveAsync(image.Reference,null,null,ct,image.Id);
    }

    private static bool UsesDeletedReference(string reference,ServerImage image,string id="")=>
        Docker.DockerResourceIdentity.Key("server",reference)==Docker.DockerResourceIdentity.Key("server",image.Reference) ||
        image.Reference==image.Id && id==image.Id;

    internal static IReadOnlyList<string> RemovalProjects(ServerProfile profile,ServerImage image)=>profile.DirectImages
        .Where(pair=>UsesDeletedReference(pair.Value.Reference,image,pair.Value.Id))
        .Select(pair=>JsonSerializer.Deserialize<string[]>(pair.Key)?.ElementAtOrDefault(1) is {} path
            ?System.IO.Path.GetDirectoryName(path)??path:pair.Key)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static ServerProfile WithoutDeletedImage(ServerProfile profile,ServerImage image)=>profile with
    {
        DirectImages=profile.DirectImages.Where(pair=>!UsesDeletedReference(pair.Value.Reference,image,pair.Value.Id))
            .ToDictionary(pair=>pair.Key,pair=>pair.Value),
        ImageApprovals=profile.ImageApprovals.ToDictionary(pair=>pair.Key,pair=>pair.Value
            .Where(approval=>!UsesDeletedReference(approval.Reference,image,approval.Id)).ToArray())
    };

    internal static ServerProfile WithVerifiedReplacement(ServerProfile profile,RemoteImageBuildState result,string finalReference)
    {
        if(!result.Verified||result.Reference!=finalReference||result.ImageId is null)return profile;
        static bool Same(string left,string right)=>Docker.DockerResourceIdentity.Key("server",left)==Docker.DockerResourceIdentity.Key("server",right);
        var selections=profile.DirectImages.ToDictionary(pair=>pair.Key,pair=>Same(pair.Value.Reference,finalReference)
            ?pair.Value with{Id=result.ImageId}:pair.Value);
        // Compatibility approvals belong to an immutable image; a new ID needs its own check.
        var approvals=profile.ImageApprovals.ToDictionary(pair=>pair.Key,pair=>pair.Value
            .Where(item=>!Same(item.Reference,finalReference)||item.Id==result.ImageId).ToArray());
        return profile with{DirectImages=selections,ImageApprovals=approvals};
    }
}
