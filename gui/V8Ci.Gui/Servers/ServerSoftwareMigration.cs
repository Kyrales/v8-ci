using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed record SoftwareInputMigration(string Source,string Destination,string Sha256,long Size,string? Marker=null,string? Scope=null,
    string? SourceSha256=null,long? SourceSize=null);

internal static class ServerSoftwareMigration
{
    internal static IEnumerable<ServerProfile> StoredConfigurations(ServerProfile profile)
    {
        yield return profile with{ProjectBindings=[]};
        foreach(var binding in profile.ProjectBindings)
        {
            var key=JsonSerializer.Deserialize<string[]>(binding.Key)??throw new IOException("Некорректная привязка проекта.");
            if(key.Length!=2)throw new IOException("Некорректная привязка проекта.");
            yield return ServerProjectProfiles.ForProject(profile,new(key[0],key[1]));
        }
    }
    // Caller holds the endpoint input lease through publication, local save and unlink.
    internal static async Task<ServerProfile> RunAsync(IServerSsh ssh,ServerProfileStore store,ServerProfile connected,CancellationToken ct)
    {
        ssh = ServerStorageSsh.Protect(ssh);
        var profiles=store.Load().Where(item=>SameServer(item,connected)).ToArray();
        var root=profiles.Single(item=>item.Id==connected.Id);
        var clientIdentity=store.SoftwareMigrationClientIdentity();
        var snapshots=profiles.ToDictionary(item=>item.Id,item=>JsonSerializer.Serialize(item));
        foreach(var configuration in profiles.SelectMany(ServerProjectProfiles.Configurations))
        {
            if(configuration.PendingMaintenance is not null||configuration.PendingImageChange is not null)return root;
            foreach(var operation in new[]{configuration.ImageOperationId,configuration.LocalImageDelivery?.DeliveryId}.OfType<Guid>().Distinct())
            {
                var builder=new ServerImageBuild(ssh,configuration);
                var state=await builder.GetStatusAsync(operation,ct);
                if(state?.Status is not ("succeeded" or "failed" or "ready"))return root;
                try{await builder.RequireFinalizationIdleAsync(operation,ct);}
                catch(IOException){return root;}
            }
        }
        var catalogBuilder=new ServerImageBuild(ssh,connected);
        var catalogEntries=await catalogBuilder.ReadSoftwareCatalogAsync(ct);
        // A selected replacement changes the one shared file for every saved project.
        var currentFiles=catalogEntries.SelectMany(input=>new[]{input.Platform,input.Edt}).OfType<RemoteImageInput>()
            .Where(input=>input.ExistingServerPath is {} path&&input.ContentSha256 is not null&&
                System.Text.RegularExpressions.Regex.IsMatch(path,@"\A/srv/v8-ci/inputs/software/(platform|edt)/[^/]+/(platform\.run|edt\.tar\.gz)\z"))
            .DistinctBy(input=>input.ExistingServerPath).ToArray();
        var stale=profiles.SelectMany(StoredConfigurations).SelectMany(configuration=>new[]{configuration.ImageInputs,
                configuration.PendingImageInputs,configuration.LocalImageDelivery?.Inputs,configuration.LocalImageDelivery?.Artifact?.Inputs}
            .Concat(configuration.DistributionCleanupInputs).OfType<RemoteImageInputs>())
            .SelectMany(inputs=>new[]{inputs.Platform,inputs.Edt}).OfType<RemoteImageInput>()
            .Where(input=>currentFiles.Any(current=>current.ExistingServerPath==input.ExistingServerPath&&current.ContentSha256!=input.ContentSha256)).ToArray();
        if(stale.Length>0)
        {
            root=store.UpdateSharedSoftwarePaths(connected,currentFiles.Select(input=>new SoftwareInputMigration(
                input.ExistingServerPath!,input.ExistingServerPath!,input.ContentSha256!,0)).ToArray(),snapshots);
            profiles=store.Load().Where(item=>SameServer(item,connected)).ToArray();
            snapshots=profiles.ToDictionary(item=>item.Id,item=>JsonSerializer.Serialize(item));
        }
        var candidates=new List<object>();
        var checks=new List<string>();
        var sources=new HashSet<string>(StringComparer.Ordinal);
        foreach(var profile in profiles)
        {
            foreach(var configuration in StoredConfigurations(profile))
            foreach(var inputs in new[]{configuration.ImageInputs,configuration.PendingImageInputs,configuration.LocalImageDelivery?.Inputs,
                configuration.LocalImageDelivery?.Artifact?.Inputs}.Concat(configuration.DistributionCleanupInputs).OfType<RemoteImageInputs>())
            {
                var builder=new ServerImageBuild(ssh,configuration);
                // Describe validates that every old path belongs to this exact project.
                _=builder.Describe(Guid.NewGuid(),inputs);
                Add(inputs.Platform,"platform",inputs.PlatformVersion);
                Add(inputs.Edt,"edt",inputs.EdtVersion);
                void Add(RemoteImageInput? input,string component,string version)
                {
                    if(input?.ExistingServerPath is not {} path||!sources.Add(path))return;
                    var target=ServerImageBuild.SharedSoftwarePath(component,version,input.ContentSha256??new string('0',64));
                    if(input.StorageScope==ServerImageBuild.SoftwareStorageScope&&path==target)return;
                    checks.Add(builder.CheckStoredSoftwareInput(input,path));
                    var marker=input.StorageScope is null?null:"/srv/v8-ci/inputs/"+path["/srv/v8-ci/inputs/".Length..].Split('/')[0]+"/.v8-ci-owner";
                    candidates.Add(new{Source=path,Template=ServerImageBuild.SharedSoftwarePath(component,version,new string('0',64)),ExpectedHash=input.ContentSha256,
                        Marker=marker,Scope=input.StorageScope,Preferred=inputs==connected.ImageInputs});
                }
            }
        }
        // Catalog entries can outlive a project; migrate those managed payloads as well.
        foreach(var inputs in catalogEntries)
        {
            AddCatalog(inputs.Platform,"platform",inputs.PlatformVersion);
            AddCatalog(inputs.Edt,"edt",inputs.EdtVersion);
            void AddCatalog(RemoteImageInput? input,string component,string version)
            {
                if(input?.ExistingServerPath is not {} path||!sources.Add(path))return;
                var target=ServerImageBuild.SharedSoftwarePath(component,version,input.ContentSha256!);
                if(path==target)return;
                checks.Add(catalogBuilder.CheckStoredSoftwareInput(input,path));
                candidates.Add(new{Source=path,Template=target,ExpectedHash=input.ContentSha256,
                    Marker="/srv/v8-ci/inputs/software/.v8-ci-owner",Scope=ServerImageBuild.SoftwareStorageScope,Preferred=false});
            }
        }
        var result=await Execute("publish",new{Candidates=candidates},checks);
        if(result.ExitCode==75)return root;
        if(result.ExitCode!=0)throw new IOException("Не удалось перенести общие файлы: "+result.Error);
        var migrations=JsonSerializer.Deserialize<SoftwareInputMigration[]>(result.Output)??throw new IOException("Сервер не подтвердил перенос файлов.");
        var refreshTargets=migrations.DistinctBy(item=>item.Destination).Where(item=>!migrations.Any(other=>other.Source==item.Destination))
            .Select(item=>item with{Source=item.Destination,SourceSha256=item.Sha256,SourceSize=item.Size});
        root=store.UpdateSharedSoftwarePaths(connected,[..migrations,..refreshTargets],snapshots);
        var changed=migrations.Select(item=>item.Destination).ToHashSet(StringComparer.Ordinal);
        var catalog=new ServerImageBuild(ssh,connected);
        foreach(var inputs in store.Load().Where(item=>SameServer(item,connected)).SelectMany(ServerProjectProfiles.Configurations)
            .SelectMany(configuration=>new[]{configuration.ImageInputs,configuration.PendingImageInputs,configuration.LocalImageDelivery?.Inputs,
                configuration.LocalImageDelivery?.Artifact?.Inputs}.Concat(configuration.DistributionCleanupInputs)).OfType<RemoteImageInputs>())
            if(new[]{inputs.Platform.ExistingServerPath,inputs.Edt?.ExistingServerPath,inputs.RunnerServerPath}.OfType<string>().Any(changed.Contains))
                await catalog.PublishSoftwareCatalogAsync(inputs,ct);
        // The saved references are durable before any old link can disappear.
        var cleanup=await Execute("cleanup",new{Migrations=migrations},[]);
        if(cleanup.ExitCode is not (0 or 75))throw new IOException("Общие пути сохранены; удаление прежних копий будет повторено: "+cleanup.Error);
        root=await ServerRunnerStorage.NormalizeAsync(ssh,store,connected,ct);
        await catalog.ConsolidateLegacyCatalogAsync(ct);
        return root;

        Task<ServerCommandResult> Execute(string mode,object payload,IEnumerable<string> ownershipChecks)
        {
            var script=DockerRecipeTemplate.Render("software-input-migration.py",new Dictionary<string,string>(),false);
            var encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
            var request=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new{ClientIdentity=clientIdentity,Payload=payload}));
            var command="set -eu\n"+string.Join("\n",ownershipChecks)+"\npython3 -c "+Quote("import base64;exec(base64.b64decode('"+encoded+"'))")+" "+Quote(mode)+" "+Quote(request);
            return ssh.RunAsync(command,ct,timeout:TimeSpan.FromHours(2));
        }
    }

    private static bool SameServer(ServerProfile first,ServerProfile second)=>first.Host.Equals(second.Host,StringComparison.OrdinalIgnoreCase)&&
        first.Port==second.Port&&first.Username==second.Username&&first.HostKeyFingerprint==second.HostKeyFingerprint&&
        first.Authentication==second.Authentication&&first.PrivateKeyPath==second.PrivateKeyPath;
}
