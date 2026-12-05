using System.IO;
using System.Security.Cryptography;
using System.Text;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal async Task<RegistryPublicationResult?> ReadPublicationAsync(Guid operation,CancellationToken ct)
    {
        var directory=await ResolveOperationPathAsync(operation,ct);
        var path=Quote(directory+"/publication");
        var parent=Quote(directory);
        ServerCommandResult result;
        try {result=await ssh.RunAsync($"test -d {parent} && test -r {parent} && test -x {parent} || exit 45; "+
            $"if test -L {path}; then exit 45; elif test -f {path}; then cat -- {path}; elif test -e {path}; then exit 45; else exit 44; fi",ct);}
        catch(Exception error) when(error is IOException or TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshException)
        { return new(RegistryPublicationStatus.Unconfirmed); }
        if(result.ExitCode==44)return null;
        if(result.ExitCode!=0)return new(RegistryPublicationStatus.Unconfirmed);
        var value=result.Output.Trim();
        if(value.StartsWith("published ",StringComparison.Ordinal)&&Hash.IsMatch(value[10..]))
            return new(RegistryPublicationStatus.Published,value[10..]);
        return value=="warning"?new(RegistryPublicationStatus.Warning,Warning:"Не удалось отправить образ в registry. Собранный образ сохранён."):
            new(RegistryPublicationStatus.Unconfirmed);
    }

    public async Task<RegistryPublicationResult> PublishFinalizedAsync(RemoteImageBuildState finalized,RemoteImageInputs inputs,CancellationToken ct)
    {
        if(!finalized.Verified||finalized.ImageId is null||!Preview(finalized.OperationId,inputs).PublishAfterBuild)
            throw new InvalidOperationException("Сначала требуется проверить итоговый образ и включить публикацию.");
        var config=inputs.RegistryDockerConfigDirectory??throw new IOException("Повторите проверку доступа к registry.");
        var publishDocker=ServerRegistry.DockerCommand(config);
        await EnsureStorageLocksAsync(ct,finalized.Reference);
        var tagLock=root+"/"+ImageLockRelativePath(finalized.Reference);
        try
        {
            var result=await ssh.RunAsync("bash -s",ct,LinuxText($$"""
                set -euo pipefail
                op={{Quote((await ResolveOperationPathAsync(finalized.OperationId,ct)))}}
                [[ $(realpath -e -- "$op") == "$op" ]]
                exec 8> "$op/finalize.lock"; flock -n 8 || exit 75
                [[ ! -L {{Quote(tagLock)}} ]]
                exec 7> {{Quote(tagLock)}}; flock -n 7 || exit 75
                [[ ! -L "$op/publication" ]]
                if [[ -e "$op/publication" ]]; then exit 0; fi
                {{(inputs.RegistryDockerEngineId is {} engine?"[[ $("+publishDocker+" info --format "+Quote("{{.ID}}")+") == "+Quote(engine)+" ]] || exit 45":"")}}
                [[ $({{publishDocker}} image inspect --format {{Quote("{{.Id}}")}} -- {{Quote(finalized.Reference)}}) == {{Quote(finalized.ImageId)}} ]] || exit 45
                printf 'unconfirmed\n' > "$op/publication.tmp"
                mv -- "$op/publication.tmp" "$op/publication"
                if {{publishDocker}} push {{Quote(finalized.Reference)}} > "$op/publication.log" 2>&1; then
                  digest=$(awk '$2 == "digest:" && !seen++ {print $3}' "$op/publication.log")
                  if [[ $digest =~ ^sha256:[0-9a-f]{64}$ ]]; then
                    actual=$({{publishDocker}} buildx imagetools inspect {{Quote(finalized.Reference)}} | awk '$1 == "Digest:" && !seen++ {print $2}')
                    if [[ $actual == "$digest" ]]; then
                      printf 'published %s\n' "$digest" > "$op/publication.tmp"
                      mv -- "$op/publication.tmp" "$op/publication"
                    fi
                  fi
                else
                  printf 'warning\n' > "$op/publication.tmp"
                  mv -- "$op/publication.tmp" "$op/publication"
                fi
                """),TimeSpan.FromMinutes(30));
            if(result.ExitCode!=0)return new(RegistryPublicationStatus.Warning,Warning:"Не удалось выполнить публикацию. Собранный образ сохранён.");
            return await ReadPublicationAsync(finalized.OperationId,ct)??new(RegistryPublicationStatus.Unconfirmed);
        }
        catch(Exception error) when(error is IOException or TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshException)
        { return new(RegistryPublicationStatus.Unconfirmed); }
    }
}
