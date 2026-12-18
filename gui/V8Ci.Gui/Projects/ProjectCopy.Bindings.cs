using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Projects;

internal sealed partial class ProjectCopy
{
    private bool generatedAllureLockRoot;
    private readonly Dictionary<string,string> launchEnvironment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .ToDictionary(item=>(string)item.Key,item=>(string)item.Value!,StringComparer.OrdinalIgnoreCase);
    private async Task CopyBindingsAsync(LocalProjectKey sourceKey,LocalProjectKey targetKey,CancellationToken ct)
    {
        foreach(var folder in new[]{"environments","build-environments"})
            await CopyEnvironmentAsync(folder,sourceKey,targetKey,ct);
        await CopyProjectSecretsAsync(sourceKey.ProjectId,targetKey.ProjectId,ct);
        CopyLocalImages(sourceKey,targetKey);
        CopyServers(sourceKey,targetKey);
        await CopyBasePasswordAsync(sourceKey,targetKey,ct);
        CopyPolicy(sourceKey,targetKey);
        CopyPreferences(sourceKey,targetKey);
    }
    private async Task CopyEnvironmentAsync(string folder,LocalProjectKey sourceKey,LocalProjectKey targetKey,CancellationToken ct)
    {
        var original=Path.Combine(UserRoot,"preferences",folder,Hash(sourceKey.ProjectId),"environment.bin");
        var target=Path.Combine(UserRoot,"preferences",folder,Hash(targetKey.ProjectId),"environment.bin");
        var bytes=Read(original);
        JsonObject state;
        if(bytes is not null)
        {
            var document=new ConfigurationDocument(original,DocumentRole.ProtectedEnvironment,bytes);
            state=JsonNode.Parse(document.Draft)?.AsObject() ?? throw new IOException("Не удалось прочитать окружение источника.");
        }
        else state=new JsonObject{["Version"]=1,["ProjectId"]=sourceKey.ProjectId,["Source"]=0,["Entries"]=new JsonArray(),["PlaintextAcceptedPaths"]=new JsonArray(),["DeclaredNames"]=new JsonArray()};
        state["ProjectId"]=targetKey.ProjectId;
        if(state["Source"]?.GetValue<int>()==1 || folder=="environments"&&bytes is null&&File.Exists(Path.Combine(source.RepositoryPath,".env")))
        {
            var plain=state["PlainPath"]?.GetValue<string>() ?? Path.Combine(source.RepositoryPath,".env");
            var next=Destination(plain);var content=ReadOptional(plain);
            if(content is not null)
            {
                var env=EnvDocument.Parse(Decode(content));
                if(!env.IsValid)
                {
                    Add(plain,next,content);Issue("env-syntax",next,null,"Проверить синтаксис окружения; файл скопирован исходными байтами.");
                }
                else
                {
                foreach(var entry in env.Entries.ToArray())
                {
                    if(entry.Kind is EnvValueKind.Value or EnvValueKind.Empty && entry.Value is { } text)
                    {
                        if(folder=="environments"&&entry.Name.Equals(allureLockVariableName,StringComparison.OrdinalIgnoreCase)&&sharedAllure&&allureLockVariableName is not null&&text.Length>0)
                        {
                            preservedAllureRoot=SharedLockPath(text,sourceKey.ConfigurationPath);
                            if(preservedAllureRoot!=text)env.Set(entry.Name,entry.Kind,preservedAllureRoot);
                            continue;
                        }
                        var mapped=entry.Name.Equals("CI_PROJECT_NAME",StringComparison.OrdinalIgnoreCase)&&entry.Kind==EnvValueKind.Value?Path.GetFileName(request.Target.RepositoryPath):Rebase(text);
                        if(mapped!=text)env.Set(entry.Name,entry.Kind,mapped);
                    }
                    if(entry.Kind==EnvValueKind.SecretReference&&entry.Value is { } name)variables.Add(name);
                }
                Add(plain,next,env.Text==Decode(content)?content:Encoding.UTF8.GetBytes(env.Text));
                }
            }
            else Issue("missing-env",next,null,"Доперенести исходный файл окружения.");
            state["Source"]=1;state["PlainPath"]=next;state["PlaintextAcceptedPaths"]=new JsonArray(JsonValue.Create(next));
        }
        else if(state["Entries"] is JsonArray entries)
        {
            foreach(var entry in entries.OfType<JsonObject>())
            {
                if(entry["Name"] is not JsonValue key || !key.TryGetValue<string>(out var name))continue;
                if(entry["Value"] is not JsonValue val||!val.TryGetValue<string>(out var text))continue;
                if(folder=="environments"&&name.Equals(allureLockVariableName,StringComparison.OrdinalIgnoreCase)&&sharedAllure&&allureLockVariableName is not null&&text.Length>0)
                {
                    preservedAllureRoot=SharedLockPath(text,sourceKey.ConfigurationPath);
                    entry["Value"]=preservedAllureRoot;continue;
                }
                // Protected entries contain the real secret, not a path even when it resembles one.
                if(entry["Kind"]?.GetValue<int>()==(int)EnvValueKind.SecretReference)continue;
                var next=name.Equals("CI_PROJECT_NAME",StringComparison.OrdinalIgnoreCase)&&entry["Kind"]?.GetValue<int>()==(int)EnvValueKind.Value?Path.GetFileName(request.Target.RepositoryPath):Rebase(text);
                entry["Value"]=next;
            }
        }
        if(folder=="environments")
        {
            var plainPath=state["PlainPath"]?.GetValue<string>();
            var plainFile=plainPath is not null&&files.TryGetValue(plainPath,out var prepared)?prepared:null;
            IEnumerable<EnvEntry> snapshotEntries=state["Source"]?.GetValue<int>()==1&&plainFile?.Desired is { } plainBytes
                ?EnvDocument.Parse(Decode(plainBytes)).Entries
                :(state["Entries"] as JsonArray??[]).OfType<JsonObject>().Select(e=>new EnvEntry(e["Name"]!.GetValue<string>(),(EnvValueKind)e["Kind"]!.GetValue<int>(),e["Value"]?.GetValue<string>()));
            foreach(var entry in snapshotEntries)
            {
                if(entry.Kind==EnvValueKind.Unset)launchEnvironment.Remove(entry.Name);
                else if(entry.Value is not null)launchEnvironment[entry.Name]=entry.Value;
            }
            if(allureLockVariableName is { } variable&&string.IsNullOrWhiteSpace(launchEnvironment.GetValueOrDefault(variable)))
            {
                // The same Allure service/project must resolve to one common lock directory.
                var config=Parse(Read(sourceKey.ConfigurationPath)!);
                var allure=config?["report"]?["publish"]?["allure"];
                string Resolve(string? value)=>value is not null&&value.StartsWith("${")&&value.EndsWith('}')
                    ?launchEnvironment.GetValueOrDefault(value[2..^1],value):value??"";
                var identity=Resolve(allure?["service_url"]?.ToString())+"\0"+Resolve(allure?["project_id"]?.ToString());
                var lockRoot=Path.Combine(UserRoot,"service","allure-locks",Hash(identity));
                var assigned=false;
                if(state["Source"]?.GetValue<int>()==1&&plainPath is not null)
                {
                    var env=EnvDocument.Parse(plainFile?.Desired is { } desired?Decode(desired):"");
                    if(env.IsValid){env.Set(variable,EnvValueKind.Value,lockRoot);Add(plainFile?.SourcePath,plainPath,Encoding.UTF8.GetBytes(env.Text));assigned=true;}
                }
                else
                {
                    if(state["Entries"] is not JsonArray list){list=new JsonArray();state["Entries"]=list;}
                    var existing=list.OfType<JsonObject>().FirstOrDefault(e=>string.Equals(e["Name"]?.ToString(),variable,StringComparison.OrdinalIgnoreCase));
                    if(existing is null)list.Add(new JsonObject{["Name"]=variable,["Kind"]=(int)EnvValueKind.Value,["Value"]=lockRoot});
                    else{existing["Kind"]=(int)EnvValueKind.Value;existing["Value"]=lockRoot;}
                    assigned=true;
                }
                if(assigned)
                {
                    directories.Add(lockRoot);launchEnvironment[variable]=lockRoot;preservedAllureRoot=lockRoot;generatedAllureLockRoot=true;
                    adaptations.Add(new("v8ci.yaml",variable,"Каталог блокировок Allure назначен автоматически."));
                }
            }
        }
        var targetDocument=new ConfigurationDocument(target,DocumentRole.ProtectedEnvironment,null);
        Add(original,target,targetDocument.EncodeText(state.ToJsonString(SettingsJson.Options)));
        await Task.CompletedTask;
    }
    private string SharedLockPath(string text,string config)
    {
        if(text.StartsWith('/')||text.StartsWith('\\')||text.StartsWith('$'))
        {
            Issue("host-path",request.TargetConfigurationPath,allureLockVariableName??"report.publish.allure.locks.root","Путь другого исполнителя сохранён; проверить доступность на выбранном хосте.");
            return text;
        }
        return Path.IsPathFullyQualified(text)?text:Path.GetFullPath(text,Path.GetDirectoryName(config)!);
    }
    private void CopyPreferences(LocalProjectKey sourceKey,LocalProjectKey targetKey)
    {
        foreach(var (original,target) in destinations)
        {
            var preference=Path.Combine(UserRoot,"preferences","formats",Hash(sourceKey.ProjectId),Hash(original.ToUpperInvariant())+".json");
            var bytes=Read(preference);if(bytes is null)continue;
            Add(preference,Path.Combine(UserRoot,"preferences","formats",Hash(targetKey.ProjectId),Hash(target.ToUpperInvariant())+".json"),bytes);
        }
    }
    private async Task CopyProjectSecretsAsync(string sourceScope,string targetScope,CancellationToken ct)
    {
        var retained=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var name in variables)
        {
            ct.ThrowIfCancellationRequested();
            var value=ReadSecret(sourceScope,name);
            if(value is null)continue;
            PrepareSecret(sourceScope,targetScope,name,value);retained.Add(SecretPath(targetScope,name));
        }
        // The project scope can also serve alternate configurations. Never sweep unidentified blobs.
        var targetFolder=Path.Combine(UserRoot,"security","secrets",Hash(targetScope));
        if(Directory.Exists(targetFolder)&&Directory.EnumerateFiles(targetFolder).Any(path=>!retained.Contains(path)))
            Issue("retained-secrets",null,null,"Дополнительные защищённые значения назначения сохранены для других конфигураций проекта.");
        await Task.CompletedTask;
    }
    private string SecretPath(string scope,string name)=>Path.Combine(UserRoot,"security","secrets",Hash(scope),Hash(name.ToUpperInvariant())+".bin");
    private string? ReadSecret(string scope,string name)
    {
        var bytes=Read(SecretPath(scope,name));if(bytes is null)return null;
        var entropy=System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(scope+"\0"+name.ToUpperInvariant()));
        var plain=System.Security.Cryptography.ProtectedData.Unprotect(bytes,entropy,System.Security.Cryptography.DataProtectionScope.CurrentUser);
        try{return new UTF8Encoding(false,true).GetString(plain);}
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain);}
    }
    private void PrepareSecret(string sourceScope,string targetScope,string name,string value)
    {
        string Location(string scope)=>Path.Combine(UserRoot,"security","secrets",Hash(scope),Hash(name.ToUpperInvariant())+".bin");
        var original=Location(sourceScope);Read(original);
        var entropy=System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(targetScope+"\0"+name.ToUpperInvariant()));
        var plaintext=Encoding.UTF8.GetBytes(value);
        try{Add(original,Location(targetScope),System.Security.Cryptography.ProtectedData.Protect(plaintext,entropy,System.Security.Cryptography.DataProtectionScope.CurrentUser));}
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext);}
    }
    private async Task CopyBasePasswordAsync(LocalProjectKey sourceKey,LocalProjectKey targetKey,CancellationToken ct)
    {
        static string Scope(LocalProjectKey key){key=key.Canonical();return string.Join('\0',"local-image-base",key.ProjectId,key.ConfigurationPath);}
        var value=ReadSecret(Scope(sourceKey),"BASE_PASSWORD");
        if(value is not null)PrepareSecret(Scope(sourceKey),Scope(targetKey),"BASE_PASSWORD",value);
        else if(File.Exists(SecretPath(Scope(targetKey),"BASE_PASSWORD")))Add(null,SecretPath(Scope(targetKey),"BASE_PASSWORD"),null);
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
    }
    private JsonObject? ReadObject(string path)
    {var bytes=Read(path);return bytes is null?null:JsonNode.Parse(Decode(bytes))?.AsObject()??throw new IOException("Не удалось прочитать пользовательские настройки.");}
    private JsonNode RewriteBindings(JsonNode node)
    {
        if(node is JsonObject obj)
        {
            foreach(var (key,child) in obj.ToArray())
            {
                if(key is "RegistryDockerConfigDirectory" or "RegistryDockerEndpoint" or "RegistryDockerEngineId")
                {obj[key]=null;continue;}
                if(key=="UpdateRegistry"){obj[key]=false;continue;}
                if(key is "LastRegistryPublicationBuildId" or "LastRegistryPublicationReference"){obj[key]=null;continue;}
                if(key is "PendingApply" or "PendingMaintenance" or "PendingImageChange" or "ImageOperationId" or "PendingImageInputs")
                {if(child is not null)Issue("pending-state",null,key,"Незавершённая операция остаётся у исходного проекта.");obj[key]=null;continue;}
                if(child is not null)obj[key]=RewriteBindings(child.DeepClone());
            }
        }
        else if(node is JsonArray array)
        {
            for(var i=0;i<array.Count;i++)
            {
                if(array[i] is { } child)array[i]=RewriteBindings(child.DeepClone());
            }
        }
        else if(node is JsonValue value&&value.TryGetValue<string>(out var text))
        {
            return JsonValue.Create(Rebase(text))!;
        }
        return node;
    }
    private void CopyLocalImages(LocalProjectKey sourceKey,LocalProjectKey targetKey)
    {
        var path=Path.Combine(UserRoot,"local-images.json");var state=ReadObject(path);if(state is null)return;
        if(state["Entries"] is not JsonArray entries)throw new IOException("Повреждён список локальных образов.");
        var entry=entries.OfType<JsonObject>().FirstOrDefault(e=>e["Key"]?.Deserialize<LocalProjectKey>()?.Canonical()==sourceKey.Canonical());
        if(entry is null)
        {
            foreach(var stale in entries.OfType<JsonObject>().Where(e=>e["Key"]?.Deserialize<LocalProjectKey>()?.Canonical()==targetKey.Canonical()).ToArray())entries.Remove(stale);
            Add(path,path,Encoding.UTF8.GetBytes(state.ToJsonString(SettingsJson.Options)));return;
        }
        var copied=RewriteBindings(entry.DeepClone());copied["Key"]=JsonSerializer.SerializeToNode(targetKey.Canonical());
        foreach(var old in entries.OfType<JsonObject>().Where(e=>e["Key"]?.Deserialize<LocalProjectKey>()?.Canonical()==targetKey.Canonical()).ToArray())entries.Remove(old);
        entries.Add(copied);Add(path,path,Encoding.UTF8.GetBytes(state.ToJsonString(SettingsJson.Options)));
    }
    private void CopyServers(LocalProjectKey sourceKey,LocalProjectKey targetKey)
    {
        var path=Path.Combine(UserRoot,"servers.json");var bytes=Read(path);if(bytes is null)return;
        var profiles=JsonNode.Parse(Decode(bytes))?.AsArray()??throw new IOException("Повреждён список серверов.");
        var sourceId=ServerProjectProfiles.Key(sourceKey);var targetId=ServerProjectProfiles.Key(targetKey);var changed=false;
        string[] fields=["CiProvider","ProjectUrl","CiProjectId","WorkingImage","LastBuiltImage","ImageRepository","RollbackImage","RollbackImageId","RollbackImageDigest","Registry","GitLabActivationLockPath","LaunchRunnerName","ImageInputs"];
        foreach(var profile in profiles.OfType<JsonObject>())
        {
            if(profile["ProjectBindings"] is JsonObject existingBindings&&existingBindings.Remove(targetId))changed=true;
            if(profile["DirectImages"] is JsonObject existingImages&&existingImages.Remove(targetId))changed=true;
            foreach(var pending in new[]{"PendingMaintenance","PendingImageChange","ImageOperationId","PendingImageInputs"})
                if(profile[pending] is not null)Issue("pending-state",null,pending,"Незавершённая серверная операция остаётся у исходного проекта.");
            if(profile["DirectImages"] is JsonObject direct&&direct[sourceId] is { } image)
            {direct[targetId]=image.DeepClone();changed=true;}
            var bindings=profile["ProjectBindings"] as JsonObject;
            var original=bindings?[sourceId] as JsonObject;
            if(original is null)
            {
                // Same fallback as the server UI: root legacy configuration remains usable.
                if(!fields.Any(field=>profile[field] is JsonValue v&&v.TryGetValue<string>(out var text)&&text.Length!=0)&&profile["ImageInputs"] is null)continue;
                original=new JsonObject();foreach(var field in fields)original[field]=profile[field]?.DeepClone();
            }
            bindings??=new JsonObject();if(profile["ProjectBindings"] is null)profile["ProjectBindings"]=bindings;
            bindings[targetId]=RewriteBindings(original.DeepClone());
            changed=true;
        }
        if(changed)Add(path,path,Encoding.UTF8.GetBytes(profiles.ToJsonString(SettingsJson.Options)));
    }
    private void CopyPolicy(LocalProjectKey sourceKey,LocalProjectKey targetKey)
    {
        var oldRoot=Path.Combine(UserRoot,"security","policies",Hash(sourceKey.ProjectId));
        var nextRoot=Path.Combine(UserRoot,"security","policies",Hash(targetKey.ProjectId));
        var settingsPath=Path.Combine(oldRoot,"settings.json");
        var settingsBytes=Read(settingsPath);
        var settings=settingsBytes is null?null:Parse(settingsBytes) as JsonObject;
        var external=settings?["ExternalPath"]?.GetValue<string>();
        var sourcePolicy=string.IsNullOrWhiteSpace(external)?Path.Combine(oldRoot,"host-policy.yaml"):SafeFile(external);
        var targetPolicy=string.IsNullOrWhiteSpace(external)?Path.Combine(nextRoot,"host-policy.yaml"):Destination(sourcePolicy);
        var originalPolicy=ReadOptional(sourcePolicy);
        if(originalPolicy is not null)
        {
            var node=Parse(originalPolicy);var values=new Dictionary<string,string>();
            if(node is not null)foreach(var (keys,text) in Leaves(node,[]))
            {var mapped=Rebase(text);if(mapped!=text)values[FieldKey(keys)]=mapped;}
            Add(sourcePolicy,targetPolicy,Patch(originalPolicy,values));
            if(node is null)Issue("policy-syntax",targetPolicy,null,"Проверить синтаксис скопированной политики перед запуском.");
        }
        else if(external is not null)Issue("missing-policy",targetPolicy,null,"Доперенести недоступную внешнюю политику.");
        if(settingsBytes is not null)
        {
            var values=new Dictionary<string,string>();
            if(settings is not null)foreach(var (keys,text) in Leaves(settings,[]))
            {var mapped=Rebase(text);if(mapped!=text)values[FieldKey(keys)]=mapped;}
            if(external is not null)values[FieldKey(["ExternalPath"])]=targetPolicy;
            Add(settingsPath,Path.Combine(nextRoot,"settings.json"),Patch(settingsBytes,values));
        }
        else Add(null,Path.Combine(nextRoot,"settings.json"),JsonSerializer.SerializeToUtf8Bytes(new PolicySettings(),SettingsJson.Options));
        var approval=Path.Combine(UserRoot,"security","policies","trust",Hash(targetKey.ProjectId)+".json");
        try
        {
            if(string.IsNullOrWhiteSpace(external)&&(originalPolicy is null||generatedAllureLockRoot))
            {
                var configuration=files[targetKey.ConfigurationPath].Desired!;
                var documents=DocumentSet.ForPolicy(request.Target,targetKey.ConfigurationPath,configuration);
                var options=JsonSerializer.Deserialize<PolicySettings>(files[Path.Combine(nextRoot,"settings.json")].Desired!)??new();
                var draft=new PolicyBuilder(Path.Combine(UserRoot,"security","policies")).Build(request.Target,documents,options.Staged,
                    launchEnvironment,options.Manual,options.Continuation,preparedDirectories:directories);
                Add(sourcePolicy,targetPolicy,Encoding.UTF8.GetBytes(draft.Text));
            }
            if(!string.IsNullOrWhiteSpace(external)&&generatedAllureLockRoot&&preservedAllureRoot is { } lockRoot&&
                files.TryGetValue(targetPolicy,out var externalPolicy)&&externalPolicy.Desired is { } externalPolicyBytes)
            {
                var adapted=Parse(externalPolicyBytes) as JsonObject??throw new InvalidOperationException("Некорректная политика.");
                void Permit(string field,string value)
                {
                    if(adapted[field] is not JsonArray list){list=new JsonArray();adapted[field]=list;}
                    if(!list.Any(item=>item?.ToString()==value))list.Add(value);
                }
                Permit("allowed_env",allureLockVariableName!);
                Permit("approved_shared_lock_roots",lockRoot);
                Add(sourcePolicy,targetPolicy,JsonSerializer.SerializeToUtf8Bytes(adapted,SettingsJson.Options));
            }
            if(files.TryGetValue(targetPolicy,out var policy)&&policy.Desired is { } policyBytes)
            {
                var document=new ConfigurationDocument(targetPolicy,DocumentRole.HostPolicy,policyBytes);
                if(!document.IsSyntaxValid)throw new InvalidOperationException("Некорректная политика.");
                var grants=PolicyGrant.Read(Decode(policyBytes),targetPolicy);
                // Copying is the user's explicit approval of these exact adapted settings.
                Add(null,approval,JsonSerializer.SerializeToUtf8Bytes(new{Version=2,ProjectId=targetKey.ProjectId,ContentHash=Hash(policyBytes),PolicyPath=targetPolicy,Grants=grants},SettingsJson.Options));
                return;
            }
        }
        catch(Exception e)when(e is IOException or InvalidOperationException or ArgumentException or JsonException or YamlDotNet.Core.YamlException)
        {
            Issue("policy-generation",request.TargetConfigurationPath,null,"Не удалось сформировать доступы: проверьте наличие каталогов, указанных в конфигурации, и её синтаксис.");
        }
        if(originalPolicy is null&&File.Exists(targetPolicy))Add(sourcePolicy,targetPolicy,null);
        Add(null,approval,null);
    }
}
