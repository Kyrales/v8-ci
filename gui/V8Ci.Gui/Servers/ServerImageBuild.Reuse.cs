using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed record ReusableCiImage(Guid OperationId,string ImageId,string? RunnerCommit,string RunnerVersion,string RunnerSha256,Dictionary<string,string> Checksums,string? Digest=null);

public sealed partial class ServerImageBuild
{
    // User-selected composition, independent from the separately installed scanner or GUI runtime.
    private static string CompositionIdentity(RemoteImageInputs inputs)=>JsonSerializer.Serialize(new
    {
        inputs.BaseFormat,inputs.BaseLogin,inputs.PlatformVersion,
        Edt=inputs.Edt is not null,EdtVersion=inputs.Edt is null?null:inputs.EdtVersion,
        inputs.RunnerRepository,inputs.RunnerRevision,inputs.ServerWithoutInternet,inputs.ProjectName
    });

    internal async Task<ReusableCiImage?> FindReusableImageAsync(RemoteImageInputs inputs,CancellationToken ct,string? runnerLocalPath=null)
    {
        if(profile.ImageInputs is not {} saved||profile.LastBuiltImage is not {} reference||inputs.RunnerServerPath is null&&runnerLocalPath is null||
            CompositionIdentity(inputs)!=CompositionIdentity(saved))return null;
        var plan=Preview(Guid.NewGuid(),inputs);var previous=Preview(Guid.NewGuid(),saved);
        if(reference!=plan.Reference||plan.BasePath!=previous.BasePath||plan.PlatformPath!=previous.PlatformPath||plan.EdtPath!=previous.EdtPath)return null;
        var localHashes=new Dictionary<string,string>(StringComparer.Ordinal);
        var serverFiles=new Dictionary<string,string>(StringComparer.Ordinal);
        var serverChecks=new List<string>();
        var stored=Files(saved,previous).ToDictionary(file=>file.Name,file=>file.Input,StringComparer.Ordinal);
        foreach(var (input,name,_) in Files(inputs,plan))
        {
            var baseline=input.ExistingServerPath is not null?input:stored[name];
            if(baseline.ExistingServerPath is not {} path)return null;
            serverFiles[name]=path;serverChecks.Add(StoredInputCheck(baseline,path,name is "base.dt" or "1Cv8.1CD"));
            if(input.ExistingServerPath is not null)continue;
            ValidateLocalFile(input.LocalPath,name);
            SeedPreparation.RequireRegular(input.LocalPath);
            await using var source=File.OpenRead(input.LocalPath);
            if(name=="platform.run"&&input.LocalPath.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))
            {
                var temporary=Path.Combine(V8Ci.Gui.Storage.UserStorage.TemporaryRoot,"v8-ci-reuse-"+Guid.NewGuid().ToString("N"));
                await using var extracted=new FileStream(temporary,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,128*1024,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
                await BuildContext.CopyZipInstallerAsync(source,extracted,ct);extracted.Position=0;
                localHashes[name]=Convert.ToHexStringLower(await SHA256.HashDataAsync(extracted,ct));
            }
            else localHashes[name]=Convert.ToHexStringLower(await SHA256.HashDataAsync(source,ct));
        }
        var runnerPath=inputs.RunnerServerPath??saved.RunnerServerPath;
        if(runnerPath is null)return null;
        serverFiles["v8-runner"]=runnerPath;
        serverChecks.Add(StoredInputCheck(new("",runnerPath){StorageScope=inputs.RunnerServerPath is null?saved.RunnerStorageScope:inputs.RunnerStorageScope,
            ContentSha256=inputs.RunnerServerPath is null?saved.RunnerSha256:inputs.RunnerSha256},runnerPath));
        if(runnerLocalPath is not null)
        {
            SeedPreparation.RequireRegular(runnerLocalPath);
            await using var stream=File.OpenRead(runnerLocalPath);
            localHashes["v8-runner"]=Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,ct));
        }
        var permission=await ssh.RunAsync(string.Join(" && ",serverChecks),ct);
        if(permission.ExitCode!=0)return null;
        var payload=JsonSerializer.Serialize(new {Docker=docker,Reference=reference,Operations=root+"/ci-image-builds/"+scope+"/",OperationRoot=root+"/ci-image-builds",Scope=OperationProjectIdentity,ServerFiles=serverFiles,LocalHashes=localHashes,
            inputs.PlatformVersion,EdtVersion=inputs.Edt is null?null:inputs.EdtVersion});
        var result=await ssh.RunAsync("python3 -",ct,"import json\np=json.loads("+JsonSerializer.Serialize(payload)+")\n"+ReuseProbe,TimeSpan.FromMinutes(10));
        if(result.ExitCode==44)return null;
        if(result.ExitCode!=0)throw new IOException("Не удалось проверить состав готового CI-образа. "+result.Error);
        try
        {
            var receipt=JsonSerializer.Deserialize<ReusableCiImage>(result.Output);
            if(receipt is null||receipt.OperationId==Guid.Empty||!Hash.IsMatch(receipt.ImageId)||receipt.RunnerCommit is not null&&!Commit.IsMatch(receipt.RunnerCommit)||
                !Version.IsMatch(receipt.RunnerVersion)||!Regex.IsMatch(receipt.RunnerSha256,@"\A[0-9a-f]{64}\z")||
                !receipt.Checksums.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(serverFiles.Keys.Concat(localHashes.Keys))||receipt.Checksums.Any(pair=>!Regex.IsMatch(pair.Value,@"\A[0-9a-f]{64}\z"))||
                receipt.Digest is not null&&!Hash.IsMatch(receipt.Digest)||
                localHashes.Any(pair=>!receipt.Checksums.TryGetValue(pair.Key,out var hash)||hash!=pair.Value))return null;
            if(inputs.RunnerSha256 is {} expected&&expected!=receipt.RunnerSha256)return null;
            return receipt;
        }
        catch(JsonException error){throw new IOException("Неверный результат проверки состава CI-образа.",error);}
    }

    private async Task RequireComponentStorageAsync(long bytes,CancellationToken ct,bool includeStateStorage=true,string component="Sonar Scanner",string? estimateDetail=null,long temporaryBytes=0)
    {
        var result=await ssh.RunAsync($$"""
            # v8-ci-component-storage-probe
            set -eu
            docker_root=$({{docker}} info --format {{Quote("{{.DockerRootDir}}")}})
            test -n "$docker_root"
            storage={{Quote(root)}}
            while ! test -e "$storage"; do storage=$(dirname -- "$storage"); done
            for directory in {{(includeStateStorage?"\"$storage\" ":"")}}"$docker_root" /var/lib/containerd; do
              test -d "$directory" || continue
              available=$(LC_ALL=C df -B1 --output=avail -- "$directory" | tail -n 1)
              printf '%s\t%s\n' "$directory" "$available"
            done
            {{(temporaryBytes>0?$"available=$(LC_ALL=C df -B1 --output=avail -- /tmp | tail -n 1); printf '/tmp\\t%s\\t{temporaryBytes}\\n' \"$available\"":"")}}
            """,ct);
        if(result.ExitCode!=0)throw new IOException("Не удалось проверить место для отдельных образов.");
        var rows=0;
        foreach(var line in result.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries))
        {
            var fields=line.Split('\t');
            if(fields.Length is not(2 or 3)||!long.TryParse(fields[1].Trim(),out var available)||available<0)throw new IOException("Неверные данные о свободном месте.");
            var needed=bytes;
            if(fields.Length==3&&(!long.TryParse(fields[2],out needed)||needed<0))throw new IOException("Неверные данные об объёме временного импорта.");
            rows++;
            if(available<needed)throw new IOException($"Недостаточно места для {component}: {fields[0]}. Свободно {available/(double)(1L<<30):F1} ГиБ, требуется ориентировочно {needed/(double)(1L<<30):F1} ГиБ. {estimateDetail} CI-образ не пересобирается.");
        }
        if(rows<(includeStateStorage?2:1))throw new IOException("Не удалось проверить хранилище файлов и Docker.");
    }

    private string ReuseWorkerScript(ReusableCiImage reusable,string reference,string cacheCleanup="")=>DockerRecipeTemplate.Render("remote-image-reuse",new Dictionary<string,string>
    {
        ["DOCKER"]=docker,["REFERENCE"]=Quote(reference),["IMAGE_ID"]=Quote(reusable.ImageId),["ORIGINAL_OPERATION"]=Quote(reusable.OperationId.ToString("N")),
        ["RUNNER_COMMIT"]=Quote(reusable.RunnerCommit??"-"),["RUNNER_VERSION"]=Quote(reusable.RunnerVersion),["RUNNER_SHA"]=Quote(reusable.RunnerSha256),["DIGEST"]=Quote(reusable.Digest??"-"),["CACHE_CLEANUP"]=cacheCleanup
    },false);

    internal static string ReuseProbe=>DockerRecipeTemplate.Render("remote-image-reuse-probe.py",new Dictionary<string,string>(),false);

}
