using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed record SoftwareInputMigration(string Source,string Destination,string Sha256,long Size,string? Marker=null,string? Scope=null);

internal static class ServerSoftwareMigration
{
    // Caller holds the endpoint input lease through publication, local save and unlink.
    internal static async Task<ServerProfile> RunAsync(IServerSsh ssh,ServerProfileStore store,ServerProfile connected,CancellationToken ct)
    {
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
        var candidates=new List<object>();
        var checks=new List<string>();
        var sources=new HashSet<string>(StringComparer.Ordinal);
        foreach(var profile in profiles)
        {
            var configurations=new List<ServerProfile>{profile with{ProjectBindings=[]}};
            foreach(var binding in profile.ProjectBindings)
            {
                var key=JsonSerializer.Deserialize<string[]>(binding.Key)??throw new IOException("Некорректная привязка проекта.");
                if(key.Length!=2)throw new IOException("Некорректная привязка проекта.");
                configurations.Add(ServerProjectProfiles.ForProject(profile,new(key[0],key[1])));
            }
            foreach(var configuration in configurations)
            foreach(var inputs in new[]{configuration.ImageInputs,configuration.PendingImageInputs,configuration.LocalImageDelivery?.Inputs,
                configuration.LocalImageDelivery?.Artifact?.Inputs}.Concat(configuration.DistributionCleanupInputs).OfType<RemoteImageInputs>())
            {
                var builder=new ServerImageBuild(ssh,configuration);
                // Describe validates that every old path belongs to this exact project.
                _=builder.Describe(Guid.NewGuid(),inputs);
                Add(inputs.Platform,"platform",inputs.PlatformVersion);
                Add(inputs.Edt,"edt",inputs.EdtVersion);
                Add(new("",inputs.RunnerServerPath){StorageScope=inputs.RunnerStorageScope,ContentSha256=inputs.RunnerSha256},"v8-runner",inputs.RunnerRevision);
                void Add(RemoteImageInput? input,string component,string version)
                {
                    if(input?.ExistingServerPath is not {} path||input.StorageScope==ServerImageBuild.SoftwareStorageScope||!sources.Add(path))return;
                    checks.Add(builder.CheckStoredSoftwareInput(input,path));
                    var marker=input.StorageScope is null?null:"/srv/v8-ci/inputs/"+path["/srv/v8-ci/inputs/".Length..].Split('/')[0]+"/.v8-ci-owner";
                    candidates.Add(new{Source=path,Template=ServerImageBuild.SharedSoftwarePath(component,version,new string('0',64)),ExpectedHash=input.ContentSha256,
                        Marker=marker,Scope=input.StorageScope});
                }
            }
        }
        var result=await Execute("publish",new{Candidates=candidates},checks);
        if(result.ExitCode==75)return root;
        if(result.ExitCode!=0)throw new IOException("Не удалось перенести общие файлы: "+result.Error);
        var migrations=JsonSerializer.Deserialize<SoftwareInputMigration[]>(result.Output)??throw new IOException("Сервер не подтвердил перенос файлов.");
        root=store.UpdateSharedSoftwarePaths(connected,migrations,snapshots);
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
