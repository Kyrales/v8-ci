using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed record ServerInputReuse(RemoteImageInput Input,string Path,long Bytes,string Device,string? Sha256,string Mode="600");
public sealed record ServerStorageBudget(long RequiredBytes,bool RepeatedBuild)
{
    public string Detail {get;init;}="";
    internal Dictionary<string,ServerInputReuse> ReusedInputs {get;init;}=[];
}

public sealed partial class ServerImageBuild
{
    // Known staging allocation, not the Docker peak. Image.Size does not reveal BuildKit cache hits.
    public async Task<ServerStorageBudget> EnsureStorageAsync(RemoteImageInputs inputs,CancellationToken ct,long? preparedBytes=null,string? stagingDirectory=null)
    {
        if(preparedBytes<0)throw new ArgumentOutOfRangeException(nameof(preparedBytes));
        var plan=Preview(Guid.NewGuid(),inputs);
        var probe=await ssh.RunAsync($$"""
            # v8-ci-storage-probe
            set -eu
            storage={{Quote(stagingDirectory??root+"/ci-image-builds")}}
            while ! test -e "$storage"; do storage=$(dirname -- "$storage"); done
            available=$(LC_ALL=C df -B1 --output=avail -- "$storage" | tail -n 1)
            device=$(stat -c %d -- "$storage")
            printf 'state\t%s\t%s\t%s\n' "$storage" "$device" "$available"
            """,ct);
        if(probe.ExitCode!=0)throw new IOException("Не удалось проверить свободное место перед подготовкой сборки.");
        var volumes=probe.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(line=>line.TrimEnd('\r').Split('\t')).ToArray();
        if(volumes.Length!=1||volumes.Any(row=>row.Length!=4||!long.TryParse(row[2],out var device)||device<0||
            !long.TryParse(row[3].Trim(),out var available)||available<0)||volumes[0][0]!="state")
            throw new IOException("Сервер вернул некорректные данные о хранилище сборки.");
        var state=volumes[0];
        long required=preparedBytes??0,reusedBytes=0,baseBytes=0,uploadBytes=0,copyBytes=0;
        var reused=new Dictionary<string,ServerInputReuse>(StringComparer.Ordinal);
        var files=Files(inputs,plan).ToList();
        if(inputs.RunnerLocalPath is not null||inputs.RunnerServerPath is not null)
            files.Add((new(inputs.RunnerLocalPath??"",inputs.RunnerServerPath){StorageScope=inputs.RunnerStorageScope,ContentSha256=inputs.RunnerSha256},"v8-runner",plan.RunnerPath));
        foreach(var (input,name,destination) in files)
        {
            var isBase=name is "base.dt" or "1Cv8.1CD";
            ServerInputReuse? source;
            long bytes;
            if(input.ExistingServerPath is {} stored)
            {
                var result=await ssh.RunAsync("# v8-ci-storage-file\n"+StoredInputCheck(input,stored,isBase)+
                    " && stat -c '%s\t%d\t%a' -- "+Quote(stored),ct,timeout:TimeSpan.FromMinutes(10));
                if(result.ExitCode!=0)throw new IOException("Не удалось проверить сохранённый вход: "+stored);
                var info=ReadInputStat(result.Output);
                bytes=info.Bytes;
                source=new(input,stored,bytes,info.Device,input.ContentSha256,info.Mode);
            }
            else
            {
                if(name=="v8-runner")SeedPreparation.RequireRegular(input.LocalPath);
                else ValidateLocalFile(input.LocalPath,name);
                await using var local=File.OpenRead(input.LocalPath);
                bytes=local.Length;
                var hash=input.ContentSha256;
                if(name=="platform.run"&&input.LocalPath.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))
                {
                    using var archive=new ZipArchive(local,ZipArchiveMode.Read,true);
                    var installer=BuildContext.ZipInstaller(archive);
                    bytes=installer.Length;
                    if(hash is null){await using var extracted=installer.Open();hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(extracted,ct));}
                }
                else if(hash is null)hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(local,ct));
                var candidate=new RemoteImageInput("",destination){StorageScope=isBase?null:SoftwareStorageScope,ContentSha256=hash};
                var result=await ssh.RunAsync("# v8-ci-storage-reuse\nif "+StoredInputCheck(candidate,destination,isBase)+
                    (isBase?" && test \"$(sha256sum -- "+Quote(destination)+" | cut -d' ' -f1)\" = "+Quote(hash):"")+
                    "; then stat -c '%s\t%d\t%a' -- "+Quote(destination)+"; else exit 44; fi",ct,timeout:TimeSpan.FromMinutes(10));
                if(result.ExitCode is not(0 or 44))throw new IOException("Не удалось сверить серверную копию: "+destination);
                source=null;
                if(result.ExitCode==0)
                {
                    var info=ReadInputStat(result.Output);
                    if(info.Bytes==bytes)source=new(candidate,destination,bytes,info.Device,hash,info.Mode);
                }
            }
            if(isBase)baseBytes=bytes;
            if(source is not null)
            {
                reused[name]=source;
                reusedBytes=checked(reusedBytes+bytes);
                if(source.Device!=state[2]||source.Mode!=(name=="v8-runner"?"700":"600"))copyBytes=checked(copyBytes+bytes);
            }
            else uploadBytes=checked(uploadBytes+bytes);
        }
        // Even different st_dev values can support CoW (e.g. Btrfs subvolumes).
        // Only the actual failed hardlink AND reflink prove a full data copy is needed.
        required=checked(required+uploadBytes);
        var detail=$"Известный объём размещения входов до запуска: {required/(double)(1L<<30):F3} ГиБ "+
            $"(новые входы {uploadBytes/(double)(1L<<30):F3}, служебные файлы {(preparedBytes??0)/(double)(1L<<30):F3} ГиБ). "+
            (copyBytes>0?$"Условные копии при отсутствии hardlink/reflink: {copyBytes/(double)(1L<<30):F3} ГиБ, в предварительное требование не включены. ":"")+
            $"Повторно используются серверные файлы: {reusedBytes/(double)(1L<<30):F3} ГиБ. "+
            (inputs.BaseFormat==RemoteBaseFormat.File?$"Проверка 1С создаст временную копию базы {baseBytes/(double)(1L<<30):F3} ГиБ в контейнере и check.cf. ":"")+
            "При отказе hardlink сначала проверяется reflink, место под обычную копию — перед её записью. "+
            "Системные дистрибутивы и Scanner проверяются по фактической загрузке или копированию после проверки серверного кэша. "+
            "Пик и итоговый прирост Docker неизвестны до сборки: зависят от кэша, распаковки и новых слоёв. Уже занятые файлы и старый образ повторно не прибавлены.";
        if(long.Parse(state[3].Trim(),CultureInfo.InvariantCulture)<required)
            throw new IOException($"Недостаточно места для подготовки: {state[1]}. "+detail);
        return new(required,reused.Count>0){Detail=detail,ReusedInputs=reused};
    }

    private static (long Bytes,string Device,string Mode) ReadInputStat(string output)
    {
        var fields=output.Trim().Split('\t');
        if(fields.Length!=3||!long.TryParse(fields[0],NumberStyles.None,CultureInfo.InvariantCulture,out var bytes)||bytes<=0||
            !long.TryParse(fields[1],NumberStyles.None,CultureInfo.InvariantCulture,out var device)||device<0||
            fields[2].Length is <3 or >4||fields[2].Any(ch=>ch is <'0' or >'7'))
            throw new IOException("Неверные данные о размере серверного входа.");
        return(bytes,fields[1],fields[2]);
    }

    private async Task RequireFileStorageAsync(string destination,long bytes,CancellationToken ct)
    {
        var result=await ssh.RunAsync($$"""
            # v8-ci-file-storage
            set -eu
            directory={{Quote(destination)}}
            while ! test -d "$directory"; do directory=$(dirname -- "$directory"); done
            available=$(LC_ALL=C df -B1 --output=avail -- "$directory" | tail -n 1)
            test "$available" -ge {{bytes.ToString(CultureInfo.InvariantCulture)}}
            """,ct);
        if(result.ExitCode!=0)throw new IOException($"Недостаточно места для записи {bytes/(double)(1L<<30):F3} ГиБ: {destination}");
    }

    private async Task<bool> TryStageReusedInputAsync(ServerInputReuse source,string target,bool baseInput,CancellationToken ct)
    {
        var result=await ssh.RunAsync($$"""
            # v8-ci-stage-reused-input
            set -eu
            gate={{Quote(root+"/locks/inputs.lock")}}
            test -f "$gate" && test ! -L "$gate"
            exec 7<"$gate"; flock -s 7
            {{StoredInputCheck(source.Input,source.Path,baseInput)}} || exit 44
            test "$(stat -c %s -- {{Quote(source.Path)}})" = {{source.Bytes}} || exit 44
            {{(source.Sha256 is {} hash?"test \"$(sha256sum -- "+Quote(source.Path)+" | cut -d' ' -f1)\" = "+Quote(hash)+" || exit 44":"true")}}
            if ! { test "$(stat -c %a -- {{Quote(source.Path)}})" = {{(target.EndsWith("/v8-runner",StringComparison.Ordinal)?"700":"600")}} && ln -- {{Quote(source.Path)}} {{Quote(target)}} 2>/dev/null; }; then
              if ! cp --reflink=always -- {{Quote(source.Path)}} {{Quote(target)}} 2>/dev/null; then
                rm -f -- {{Quote(target)}}
                available=$(LC_ALL=C df -B1 --output=avail -- {{Quote(target[..target.LastIndexOf('/')])}} | tail -n 1)
                test "$available" -ge {{source.Bytes}} || exit 46
                cp --reflink=never -- {{Quote(source.Path)}} {{Quote(target)}}
              fi
              chmod {{(target.EndsWith("/v8-runner",StringComparison.Ordinal)?"700":"600")}} -- {{Quote(target)}}
            fi
            """,ct,timeout:TimeSpan.FromMinutes(30));
        if(result.ExitCode==44)return false;
        if(result.ExitCode==46)throw new IOException("Недостаточно места для копии после отказа hardlink: "+source.Path);
        if(result.ExitCode!=0)throw new IOException("Не удалось подключить серверный вход: "+source.Path+" "+result.Error);
        return true;
    }
}
