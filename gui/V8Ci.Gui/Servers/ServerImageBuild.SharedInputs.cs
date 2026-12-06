using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed record SharedInputHashes(string Platform,string? Edt)
{
    public string? BasePath {get;init;}
    public string? BaseStorageScope {get;init;}
}

public sealed partial class ServerImageBuild
{
    private async Task<OfflineImageBundle?> FindInstalledSystemAsync(CancellationToken ct)
    {
        var description=OfflineImageBundle.InstalledSystemDescription();
        var definition=new OfflineSystemBuild(description.RecipeRevision,description.LocalReference,description.SourceManifestDigest,[],installedSystemOnly:true);
        if(await IsOfflineImageReadyAsync(definition,false,ct))return description;
        description.Dispose();
        return null;
    }
    private async Task<RemoteImageInputs> ResolveSoftwareHashesAsync(RemoteImageInputs inputs,CancellationToken ct)
    {
        async Task<RemoteImageInput> Resolve(RemoteImageInput input,string name)
        {
            if(input.ExistingServerPath is not null&&input.ContentSha256 is {} known&&Regex.IsMatch(known,@"\A[0-9a-f]{64}\z"))return input;
            string hash;
            if(input.ExistingServerPath is {} path)
            {
                var probe=await ssh.RunAsync("# v8-ci-input-sha\n"+StoredInputCheck(input,path)+
                    " && sha256sum -- "+Quote(path)+" | cut -d' ' -f1",ct,timeout:TimeSpan.FromMinutes(10));
                hash=probe.Output.Trim();
                if(probe.ExitCode!=0||!Regex.IsMatch(hash,@"\A[0-9a-f]{64}\z"))throw new IOException("Не удалось проверить SHA-256 сохранённого файла: "+path);
            }
            else
            {
                ValidateLocalFile(input.LocalPath,name);
                await using var source=File.OpenRead(input.LocalPath);
                if(name=="platform.run"&&input.LocalPath.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))
                {
                    var temporary=Path.Combine(Storage.UserStorage.TemporaryRoot,"platform-hash-"+Guid.NewGuid().ToString("N"));
                    await using var extracted=new FileStream(temporary,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,128*1024,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
                    await BuildContext.CopyZipInstallerAsync(source,extracted,ct);
                    extracted.Position=0;
                    hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(extracted,ct));
                }
                else hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(source,ct));
            }
            return input with{ContentSha256=hash};
        }
        var runnerHash=inputs.RunnerSha256;
        if(inputs.RunnerServerPath is {} runner&&runnerHash is null)
            runnerHash=(await Resolve(new("",runner){StorageScope=inputs.RunnerStorageScope},"v8-runner")).ContentSha256;
        return inputs with{Platform=await Resolve(inputs.Platform,"platform.run"),
            Edt=inputs.Edt is {} edt?await Resolve(edt,"edt.tar.gz"):null,RunnerSha256=runnerHash};
    }

    private async Task<SharedInputHashes?> ReadSharedInputHashesAsync(Guid operation,CancellationToken ct)
    {
        var path=(await ResolveOperationPathAsync(operation,ct))+"/input-hashes.json";
        var result=await ssh.RunAsync($"if test -e {Quote(path)}; then {RegularFile(path)} && head -c 1024 -- {Quote(path)}; fi",ct);
        if(result.ExitCode!=0)throw new IOException("Не удалось прочитать контрольные суммы входов сборки.");
        if(string.IsNullOrWhiteSpace(result.Output))return null;
        var hashes=JsonSerializer.Deserialize<SharedInputHashes>(result.Output);
        if(hashes is null||!Regex.IsMatch(hashes.Platform,@"\A[0-9a-f]{64}\z")||
            hashes.Edt is {} edt&&!Regex.IsMatch(edt,@"\A[0-9a-f]{64}\z"))throw new IOException("Некорректные контрольные суммы входов сборки.");
        return hashes;
    }

    internal async Task<bool> CanRestoreLegacyPublishedBaseAsync(Guid operation,RemoteImageInputs inputs,CancellationToken ct)
    {
        var plan=Preview(operation,inputs);
        var checksums=(await ResolveOperationPathAsync(operation,ct))+"/inputs.sha256";
        var seed=inputs.BaseFormat==RemoteBaseFormat.Dump?"base.dt":"1Cv8.1CD";
        var result=await ssh.RunAsync($$"""
            # v8-ci-restore-published-base
            set -eu
            {{RegularFile(checksums)}}
            {{StoredInputCheck(inputs.Base,plan.BasePath,true)}}
            expected=$(awk -v name={{Quote("context/inputs/"+seed)}} '$2 == name {print $1}' {{Quote(checksums)}})
            printf '%s' "$expected" | grep -Eq '^[0-9a-f]{64}$'
            actual=$(sha256sum -- {{Quote(plan.BasePath)}})
            test "${actual%% *}" = "$expected"
            printf verified
            """,ct,timeout:TimeSpan.FromMinutes(10));
        return result.ExitCode==0&&result.Output.Trim()=="verified";
    }
}
