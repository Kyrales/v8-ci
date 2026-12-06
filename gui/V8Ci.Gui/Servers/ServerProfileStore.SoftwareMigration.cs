using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerProfileStore
{
    internal string SoftwareMigrationClientIdentity()
    {
        string? identity=null;
        WithWriteLock(()=>
        {
            Directory.CreateDirectory(directory);
            var path=Path.Combine(directory,"software-migration-client-id");
            if(!File.Exists(path))
            {
                using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                stream.Write(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")));
                stream.Flush(true);
            }
            var token=File.ReadAllText(path).Trim();
            if(!Guid.TryParseExact(token,"N",out _))throw new IOException("Некорректный идентификатор клиента миграции.");
            var location=OperatingSystem.IsWindows()?directory.ToUpperInvariant():directory;
            identity=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
                Environment.MachineName,Environment.UserDomainName,Environment.UserName,location,token))));
        });
        return identity!;
    }

    internal ServerProfile UpdateSharedSoftwarePaths(ServerProfile connected,IReadOnlyList<SoftwareInputMigration> migrations,
        IReadOnlyDictionary<Guid,string>? verifiedSnapshots=null)
    {
        ServerProfile? result=null;
        WithWriteLock(()=>
        {
            var profiles=Load().ToArray();
            var current=profiles.Single(item=>item.Id==connected.Id);
            if(!SameEndpoint(current,connected)||current.DockerConfigPath!=connected.DockerConfigPath)
                throw new IOException("Подключение изменилось во время переноса файлов.");
            foreach(var profile in profiles.Where(item=>SameEndpoint(item,connected)))
                if(verifiedSnapshots is not null
                    ? !verifiedSnapshots.TryGetValue(profile.Id,out var snapshot)||snapshot!=JsonSerializer.Serialize(profile)
                    : ServerProjectProfiles.HasOperations(profile))
                    throw new IOException("Перенос файлов отложен до завершения операций сервера.");
            for(var index=0;index<profiles.Length;index++)
            {
                var profile=profiles[index];
                if(!SameEndpoint(profile,connected))continue;
                var json=JsonSerializer.SerializeToNode(profile)!.AsObject();
                Update(json);
                foreach(var binding in json[nameof(ServerProfile.ProjectBindings)]!.AsObject())Update(binding.Value!.AsObject());
                profiles[index]=json.Deserialize<ServerProfile>()!;
            }
            Write(profiles);
            result=profiles.Single(item=>item.Id==connected.Id);
        });
        return result!;

        void Update(JsonObject profile)
        {
            if(profile[nameof(ServerProfile.ImageInputs)]?.Deserialize<RemoteImageInputs>() is {} inputs)
                profile[nameof(ServerProfile.ImageInputs)]=JsonSerializer.SerializeToNode(Replace(inputs,migrations));
            if(profile[nameof(ServerProfile.PendingImageInputs)]?.Deserialize<RemoteImageInputs>() is {} terminal)
                profile[nameof(ServerProfile.PendingImageInputs)]=JsonSerializer.SerializeToNode(Replace(terminal,migrations));
            if(profile[nameof(ServerProfile.LocalImageDelivery)] is JsonObject delivery)
            {
                if(delivery["Inputs"]?.Deserialize<RemoteImageInputs>() is {} delivered)
                    delivery["Inputs"]=JsonSerializer.SerializeToNode(Replace(delivered,migrations));
                if(delivery["Artifact"] is JsonObject artifact&&artifact["Inputs"]?.Deserialize<RemoteImageInputs>() is {} built)
                    artifact["Inputs"]=JsonSerializer.SerializeToNode(Replace(built,migrations));
            }
            if(profile[nameof(ServerProfile.DistributionCleanupInputs)]?.Deserialize<RemoteImageInputs[]>() is {} cleanup)
                profile[nameof(ServerProfile.DistributionCleanupInputs)]=JsonSerializer.SerializeToNode(cleanup.Select(inputs=>Replace(inputs,migrations)).ToArray());
        }
    }

    internal static RemoteImageInputs Replace(RemoteImageInputs inputs,IReadOnlyList<SoftwareInputMigration> migrations)
    {
        RemoteImageInput? Input(RemoteImageInput? input)
        {
            var migration=migrations.SingleOrDefault(item=>item.Source==input?.ExistingServerPath);
            return input is null||migration is null?input:input with{ExistingServerPath=migration.Destination,
                StorageScope=ServerImageBuild.SoftwareStorageScope,ContentSha256=migration.Sha256};
        }
        var runner=migrations.SingleOrDefault(item=>item.Source==inputs.RunnerServerPath);
        return inputs with{Platform=Input(inputs.Platform)!,Edt=Input(inputs.Edt),
            RunnerServerPath=runner?.Destination??inputs.RunnerServerPath,
            RunnerStorageScope=runner is null?inputs.RunnerStorageScope:ServerImageBuild.SoftwareStorageScope,
            RunnerSha256=runner?.Sha256??inputs.RunnerSha256};
    }
}
