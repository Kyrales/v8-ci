using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal static class ServerRunnerStorage
{
    internal static string PruneScript=>"python3 - <<'V8CI_RUNNER_PRUNE'\n"+"""
        import hashlib,os,pathlib,re,stat
        root=pathlib.Path('/srv/v8-ci/inputs/software/v8-runner')
        mounts=[re.sub(r'\\([0-7]{3})',lambda m:chr(int(m[1],8)),row.split()[4]) for row in open('/proc/self/mountinfo')]
        for source in root.glob('*/*/v8-runner'):
            if not re.fullmatch('[0-9a-f]{64}',source.parent.name):continue
            info=source.lstat()
            if source.resolve()!=source or not stat.S_ISREG(info.st_mode) or info.st_uid!=os.geteuid():continue
            if any((m=='/srv/v8-ci/inputs' or m.startswith('/srv/v8-ci/inputs/')) and (str(source)==m or str(source).startswith(m+'/')) for m in mounts):continue
            with source.open('rb') as stream:
                checksum=hashlib.sha256()
                for block in iter(lambda:stream.read(1024*1024),b''):
                    checksum.update(block)
                sha=checksum.hexdigest()
            if sha!=source.parent.name:continue
            source.unlink()
            for parent in (source.parent,source.parent.parent):
                try:parent.rmdir()
                except OSError:pass
        """+"\nV8CI_RUNNER_PRUNE\n";

    internal static async Task<ServerProfile> NormalizeAsync(IServerSsh ssh,ServerProfileStore store,ServerProfile connected,CancellationToken ct)
    {
        ssh = ServerStorageSsh.Protect(ssh);
        var builder=new ServerImageBuild(ssh,connected);
        var catalog=await builder.ReadSoftwareCatalogAsync(ct);
        var profiles=store.Load().Where(profile=>ServerDistributionCleanup.SameServer(profile,connected)).ToArray();
        var entries=profiles.SelectMany(ServerSoftwareMigration.StoredConfigurations).SelectMany(configuration=>
            new[]{configuration.ImageInputs}.Concat(configuration.DistributionCleanupInputs).OfType<RemoteImageInputs>()
                .Select(inputs=>(Configuration:configuration,Inputs:inputs))).ToArray();
        var saved=entries.Select(entry=>entry.Inputs).ToArray();
        var candidates=catalog.Where(input=>input.RunnerServerPath==ServerImageBuild.SharedRunnerPath)
            .Concat(new[]{connected.ImageInputs}).Concat(catalog).Concat(saved).OfType<RemoteImageInputs>();
        var choice=candidates.FirstOrDefault(input=>input.RunnerServerPath is not null&&input.RunnerSha256 is not null&&input.RunnerVersion is not null);
        if(choice is null)return store.Load().Single(profile=>profile.Id==connected.Id);
        var source=choice.RunnerServerPath!;
        var owner=entries.FirstOrDefault(entry=>entry.Inputs==choice).Configuration??connected;
        var check=new ServerImageBuild(ssh,owner).CheckStoredSoftwareInput(new("",source){StorageScope=choice.RunnerStorageScope,ContentSha256=choice.RunnerSha256},source);
        var idle=DockerRecipeTemplate.Render("remote-distribution-idle.py",new Dictionary<string,string>(),false);
        var destination=ServerImageBuild.SharedRunnerPath;
        var result=await ssh.RunAsync($$"""
            set -eu
            test ! -L /srv/v8-ci/locks/inputs.lock
            exec 7>>/srv/v8-ci/locks/inputs.lock; flock -x 7
            python3 - /srv/v8-ci/ci-image-builds <<'V8CI_RUNNER_IDLE'
            {{idle}}
            V8CI_RUNNER_IDLE
            {{check}}
            directory=/srv/v8-ci/inputs/software/v8-runner
            test "$(realpath -m -- "$directory")" = "$directory"; mkdir -p -- "$directory"
            test ! -L {{Quote(destination)}}
            if test -e {{Quote(destination)}}; then
              test ! -L {{Quote(destination)}}
              test "$(sha256sum -- {{Quote(destination)}} | cut -d' ' -f1)" = {{Quote(choice.RunnerSha256!)}} || exit 75
            else
              temporary=$(mktemp "$directory/.input.XXXXXXXX")
              trap 'rm -f -- "$temporary"' EXIT
              cp -- {{Quote(source)}} "$temporary"; chmod 700 "$temporary"
              mv -fT -- "$temporary" {{Quote(destination)}}
            fi
            """,ct,timeout:TimeSpan.FromMinutes(2));
        if(result.ExitCode==75)return store.Load().Single(profile=>profile.Id==connected.Id);
        if(result.ExitCode!=0)throw new IOException("Не удалось перенести v8-runner в общий файл.");
        choice=choice with{Platform=new(""),Edt=null,RunnerServerPath=destination,RunnerStorageScope=ServerImageBuild.SoftwareStorageScope};
        await builder.PublishSoftwareCatalogAsync(choice,ct);
        var legacy=new List<string>();
        foreach(var entry in entries.DistinctBy(entry=>entry.Inputs.RunnerServerPath))
        {
            if(entry.Inputs.RunnerServerPath is not {} old||old==destination||old.StartsWith("/srv/v8-ci/inputs/software/",StringComparison.Ordinal)&&
                System.Text.RegularExpressions.Regex.IsMatch(old,@"/[0-9a-f]{64}/v8-runner\z"))continue;
            var service=new ServerImageBuild(ssh,entry.Configuration);
            _=service.Describe(Guid.NewGuid(),entry.Inputs);
            legacy.Add("if test -e "+Quote(old)+"; then "+service.CheckStoredSoftwareInput(new("",old)
                {StorageScope=entry.Inputs.RunnerStorageScope,ContentSha256=entry.Inputs.RunnerSha256},old)+" && rm -f -- "+Quote(old)+"; fi");
        }
        var updated=store.UpdateSharedRunner(connected,choice);
        var cleanup=await ssh.RunAsync("set -eu\nexec 7>>/srv/v8-ci/locks/inputs.lock; flock -x 7\n"+
            "python3 - /srv/v8-ci/ci-image-builds <<'V8CI_RUNNER_IDLE'\n"+idle+"\nV8CI_RUNNER_IDLE\n"+PruneScript+string.Join("\n",legacy),ct);
        if(cleanup.ExitCode is not (0 or 75))throw new IOException("Общий v8-runner сохранён; удаление прежних копий нужно повторить.");
        return updated;
    }
}

public sealed partial class ServerProfileStore
{
    internal ServerProfile UpdateSharedRunner(ServerProfile connected,RemoteImageInputs runner)
    {
        ServerProfile? result=null;
        WithWriteLock(()=>
        {
            var profiles=Load().ToArray();
            var current=profiles.Single(profile=>profile.Id==connected.Id);
            if(!SameEndpoint(current,connected)||current.DockerConfigPath!=connected.DockerConfigPath)
                throw new IOException("Подключение изменилось во время сохранения v8-runner.");
            for(var index=0;index<profiles.Length;index++)
            {
                if(!ServerDistributionCleanup.SameServer(profiles[index],connected))continue;
                var json=JsonSerializer.SerializeToNode(profiles[index])!.AsObject();
                void Update(JsonObject configuration)
                {
                    RemoteImageInputs Replace(RemoteImageInputs input)=>input.RunnerServerPath is null?input:input with
                    {RunnerServerPath=runner.RunnerServerPath,RunnerStorageScope=runner.RunnerStorageScope,RunnerRepository=runner.RunnerRepository,
                        RunnerRevision=runner.RunnerRevision,RunnerCommit=runner.RunnerCommit,RunnerVersion=runner.RunnerVersion,RunnerSha256=runner.RunnerSha256,
                        RunnerLocalPath=null,RunnerFilePath=input.RunnerSha256==runner.RunnerSha256?input.RunnerFilePath:null};
                    if(configuration[nameof(ServerProfile.ImageInputs)]?.Deserialize<RemoteImageInputs>() is {} inputs)
                        configuration[nameof(ServerProfile.ImageInputs)]=JsonSerializer.SerializeToNode(Replace(inputs));
                    if(configuration[nameof(ServerProfile.DistributionCleanupInputs)]?.Deserialize<RemoteImageInputs[]>() is {} cleanup)
                        configuration[nameof(ServerProfile.DistributionCleanupInputs)]=JsonSerializer.SerializeToNode(cleanup.Select(Replace).ToArray());
                }
                Update(json);
                foreach(var binding in json[nameof(ServerProfile.ProjectBindings)]!.AsObject())Update(binding.Value!.AsObject());
                profiles[index]=json.Deserialize<ServerProfile>()!;
            }
            Write(profiles);result=profiles.Single(profile=>profile.Id==connected.Id);
        });
        return result!;
    }
}
