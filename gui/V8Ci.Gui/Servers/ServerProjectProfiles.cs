using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace V8Ci.Gui.Servers;

internal static class ServerProjectProfiles
{
    private static readonly string[] Fields=[nameof(ServerProfile.CiProvider),nameof(ServerProfile.ProjectUrl),nameof(ServerProfile.CiProjectId),
        nameof(ServerProfile.WorkingImage),nameof(ServerProfile.LastBuiltImage),nameof(ServerProfile.LastBuiltImageId),nameof(ServerProfile.ImageRepository),nameof(ServerProfile.RollbackImage),
        nameof(ServerProfile.RollbackImageId),nameof(ServerProfile.RollbackImageDigest),nameof(ServerProfile.PendingImageChange),nameof(ServerProfile.PendingMaintenance),
        nameof(ServerProfile.Registry),nameof(ServerProfile.GitLabActivationLockPath),nameof(ServerProfile.LaunchRunnerName),nameof(ServerProfile.ImageOperationId),
        nameof(ServerProfile.ImageInputs),nameof(ServerProfile.DistributionCleanupInputs),nameof(ServerProfile.PendingImageInputs),nameof(ServerProfile.LastLocalImage),nameof(ServerProfile.LocalImageDelivery)];
    internal static string Key(LocalProjectKey project)
    {
        var key=project.Canonical();return JsonSerializer.Serialize(new[]{key.ProjectId,key.ConfigurationPath});
    }
    internal static ServerProfile ForProject(ServerProfile profile,LocalProjectKey project)
    {
        var key=Key(project);
        if(profile.ProjectScope==key)return profile;
        var json=JsonSerializer.SerializeToNode(profile)!.AsObject();
        var defaults=JsonSerializer.SerializeToNode(new ServerProfile())!.AsObject();
        profile.ProjectBindings.TryGetValue(key,out var binding);
        foreach(var field in Fields)json[field]=(binding?[field]??defaults[field])?.DeepClone();
        return json.Deserialize<ServerProfile>()! with {ProjectScope=key,LegacyProfile=profile.LegacyProfile??profile};
    }
    internal static ServerProfile Persist(ServerProfile profile,ServerProfile? latest,bool updateConnectedFields = false)
    {
        if(profile.ProjectScope is not {} key)
            return latest is null ? profile : profile with
            {
                ProjectBindings = latest.ProjectBindings, DirectImages = latest.DirectImages,
                ImageApprovals = latest.ImageApprovals, LocalBinaryPath = latest.LocalBinaryPath
            };
        var json=JsonSerializer.SerializeToNode(profile)!.AsObject();
        if(latest is not null&&(!latest.Host.Equals(profile.Host,StringComparison.OrdinalIgnoreCase)||latest.Port!=profile.Port))
        {
            if(HasOperations(latest))throw new IOException("Сначала завершите или восстановите операции всех проектов на этом сервере.");
            latest=null;
        }
        var original=JsonSerializer.SerializeToNode(latest??new ServerProfile())!.AsObject();
        var binding=new JsonObject();
        foreach(var field in Fields)
        {
            binding[field]=json[field]?.DeepClone();
            json[field]=original[field]?.DeepClone();
        }
        var bindings=latest?.ProjectBindings.ToDictionary(pair=>pair.Key,pair=>(JsonObject)pair.Value.DeepClone())??[];
        bindings[key]=binding;
        var result=json.Deserialize<ServerProfile>()!;
        var direct = updateConnectedFields || latest is null ? profile.DirectImages : latest.DirectImages;
        var approvals = updateConnectedFields || latest is null ? profile.ImageApprovals : latest.ImageApprovals;
        var binaryPath = updateConnectedFields || latest is null ? profile.LocalBinaryPath : latest.LocalBinaryPath;
        return result with { ProjectBindings = bindings, DirectImages = direct, ImageApprovals = approvals, LocalBinaryPath = binaryPath };
    }
    internal static IEnumerable<ServerProfile> Configurations(ServerProfile profile)
    {
        yield return profile;
        if(profile.LegacyProfile is {} legacy)yield return legacy;
        foreach(var binding in profile.ProjectBindings.Values)
        {
            var json=JsonSerializer.SerializeToNode(new ServerProfile())!.AsObject();
            foreach(var field in Fields)if(binding.TryGetPropertyValue(field,out var value))json[field]=value?.DeepClone();
            yield return json.Deserialize<ServerProfile>()!;
        }
    }

    internal static IReadOnlyList<string> ProtectedImages(ServerProfile profile, bool includeSelections = true)=>Configurations(profile).SelectMany(item=>new[]{includeSelections?item.WorkingImage:null,item.RollbackImage,
        item.RollbackImageId,item.RollbackImageDigest,item.PendingImageChange?.PreviousReference,item.PendingImageChange?.PreviousId,item.PendingImageChange?.PreviousDigest,
        item.PendingImageChange?.NextReference,item.PendingImageChange?.NextId,item.PendingImageChange?.NextDigest})
        .Concat(Configurations(profile).SelectMany(item=>new[]{item.LocalImageDelivery?.Artifact?.Image.Id,item.LocalImageDelivery?.Artifact?.Image.Reference,
            item.LocalImageDelivery is {} delivery&&delivery.Artifact?.Inputs.TargetRepository is {} repository?repository+":"+delivery.DeliveryId.ToString("N"):null}))
        .Concat(includeSelections?profile.DirectImages.Values.SelectMany(value=>new[]{value.Reference,value.Id}):[]).OfType<string>().Where(value=>value.Length>0).Distinct(StringComparer.Ordinal).ToArray();

    internal static bool HasOperations(ServerProfile profile)=>Configurations(profile).Any(item=>
        item.PendingMaintenance is not null||item.PendingImageChange is not null||item.ImageOperationId is not null||item.LocalImageDelivery is not null);

    internal static ServerProfile ApplyLegacyRecovery(ServerProfile updated,ServerProfile latest)
    {
        var json=JsonSerializer.SerializeToNode(latest)!.AsObject();
        var changes=JsonSerializer.SerializeToNode(updated)!.AsObject();
        foreach(var field in Fields)json[field]=changes[field]?.DeepClone();
        return json.Deserialize<ServerProfile>()!;
    }

    internal static void RequireUnsharedBuildTarget(ServerProfile profile,string reference)
    {
        var others=profile.ProjectBindings.Where(pair=>pair.Key!=profile.ProjectScope).Select(pair=>pair.Value).ToArray();
        var check=new ServerProfile {ProjectBindings=others.Select((value,index)=>(value,index)).ToDictionary(pair=>pair.index.ToString(),pair=>pair.value),
            // Direct SSH selections follow a verified tag replacement. They do not own the mutable tag.
            LegacyProfile=profile.ProjectScope is not null&&profile.LegacyProfile is {} legacy
                ?legacy with{ProjectBindings=[],DirectImages=[]}:null};
        static string Normalize(string value)=>V8Ci.Gui.Docker.DockerResourceIdentity.Key("server",value);
        var coordinated=Configurations(check).SelectMany(item=>new[]{item.WorkingImage,item.RollbackImage,
            item.PendingImageChange?.PreviousReference,item.PendingImageChange?.NextReference}).OfType<string>();
        if(coordinated.Any(value=>Normalize(value)==Normalize(reference)))
            throw new IOException("Итоговый тег закреплён за другим репозиторием или прежней настройкой сервера. Укажите другое имя образа.");
    }
}
