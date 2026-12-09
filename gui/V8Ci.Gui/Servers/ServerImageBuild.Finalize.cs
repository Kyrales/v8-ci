using System.IO;
using System.Security.Cryptography;
using System.Text;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal static IReadOnlyList<string> PinnedReplacementIds(ServerProfile profile, string targetReference)
    {
        var targetKey = Docker.DockerResourceIdentity.Key("server", targetReference);
        return profile.DirectImages.Values
            .Where(item => !string.IsNullOrWhiteSpace(item.Id) && Hash.IsMatch(item.Id) &&
                Docker.DockerResourceIdentity.Key("server", item.Reference) != targetKey)
            .Select(item => item.Id)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    internal static string OldImageRemovalScript(string dockerCommand, string oldVar, string expectedVar, IReadOnlyList<string> pinnedIds)
    {
        var pinGuard = pinnedIds.Count == 0
            ? ""
            : " && " + string.Join(" && ", pinnedIds.Select(id => $"${oldVar} != {Quote(id)}"));
        return $$"""
            if [[ -n ${{oldVar}} && ${{oldVar}} != "${{expectedVar}}"{{pinGuard}} && $({{dockerCommand}} image inspect --format {{Quote(Execution.DockerRuntime.RepoTagsCountFormat)}} -- "${{oldVar}}" 2>/dev/null || true) == 0 ]]; then
              {{dockerCommand}} image rm --no-prune -- "${{oldVar}}" >> "$op/finalize.log" 2>&1 || true
            fi
            """;
    }

    internal async Task RequireFinalizationIdleAsync(Guid operationId,CancellationToken ct)
    {
        var op=Quote((await ResolveOperationPathAsync(operationId,ct)));
        var result=await ssh.RunAsync($"op={op}; test \"$(realpath -e -- \"$op\")\" = \"$op\" || exit 45; if [ -f \"$op/worker.lock\" ]; then test ! -L \"$op/worker.lock\" || exit 45; exec 8< \"$op/worker.lock\"; flock -n 8 || exit 75; fi; if [ -f \"$op/finalize.lock\" ]; then exec 9< \"$op/finalize.lock\"; flock -n 9 || exit 75; fi",ct);
        if(result.ExitCode!=0) throw new IOException("Финализация образа ещё выполняется либо её состояние недоступно. Повторите проверку позже.");
    }
    internal async Task<RemoteImageBuildState> FinalizeAsync(RemoteImageBuildState candidate,RemoteImageInputs inputs,
        CancellationToken ct,Func<string,Task>? beforeReplace=null)
    {
        if(!candidate.Verified || candidate.ImageId is null) throw new IOException("Сначала требуется проверить собранный образ.");
        var plan=Preview(candidate.OperationId,OperationInputs(candidate,inputs));
        if(candidate.Reference==plan.Reference) return candidate;
        if(candidate.Reference!=plan.CandidateReference) throw new IOException("Кандидат не относится к выбранному составу образа.");
        ServerProjectProfiles.RequireUnsharedBuildTarget(profile,plan.Reference);
        var latest=await GetStatusAsync(candidate.OperationId,ct);
        if(latest is not {Verified:true} || latest.ImageId!=candidate.ImageId || latest.Reference!=candidate.Reference)
            throw new IOException("Состояние кандидата изменилось. Обновите сборку.");
        var imported = await ReadImportReceiptAsync(latest, ct);
        if(imported is {TargetCaptured:true}&&imported.FinalReference!=plan.Reference)
            throw new IOException("Итоговый тег не соответствует записи доставки.");
        var artifactOperation = imported?.BuildOperationId ?? candidate.OperationId;
        var target=Quote(plan.Reference);
        var id=Quote(candidate.ImageId);
        var operation=Quote((await ResolveOperationPathAsync(candidate.OperationId,ct)));
        var repository=plan.Reference[..plan.Reference.LastIndexOf(':')];
        string? previousDigest=null;
        string? recordedDigest=null;
        var recoveringPromotion=false;
        if(imported is not null)
        {
            var marker=(await ResolveOperationPathAsync(candidate.OperationId,ct))+"/promotion-started";
            var journal=await ssh.RunAsync($"if test -e {Quote(marker)}; then test ! -L {Quote(marker)} && test -f {Quote(marker)} && cat -- {Quote(marker)}; else exit 44; fi",ct);
            if(journal.ExitCode is not(0 or 44))throw new IOException("Запись финализации недоступна. Состояние доставки сохранено.");
            if(journal.ExitCode==0&&!string.IsNullOrEmpty(journal.Output))
            {
                var lines=journal.Output.Replace("\r\n","\n").Split('\n');
                if(lines.Length<3||lines[0]!=(imported.PreviousImageId??"")||lines[2]!=candidate.ImageId||
                    lines[1].Length>0&&!Hash.IsMatch(lines[1]))throw new IOException("Запись финализации изменилась. Нужна сверка.");
                recordedDigest=lines[1].Length==0?null:lines[1];
                recoveringPromotion=true;
            }
        }
        if(plan.RequiresPush)
        {
            try { previousDigest=await new ServerRegistry(ssh,null,plan.Reference,profile.DockerConfigPath).GetManifestDigestAsync(plan.Reference,ct); }
            catch(ServerRegistryException error) when(error.HttpStatus==404) { }
            if(recoveringPromotion&&previousDigest!=recordedDigest)
                throw new IOException("Публикация могла завершиться: registry изменился после начала финализации. Доставка сохранена для сверки.");
        }
        if(beforeReplace is not null) await beforeReplace(previousDigest is null?"":repository+"@"+previousDigest);
        var backup=Quote(repository+":v8ci-backup-"+candidate.OperationId.ToString("N"));
        await EnsureStorageLocksAsync(ct,plan.Reference);
        var tagLock=Quote(root+"/"+ImageLockRelativePath(plan.Reference));
        var publish=plan.RequiresPush?$$"""
            publication_started=1
            docker_cmd push "$target" > "$op/push-final.log" 2>&1 || exit 71
            cat "$op/push-final.log" >> "$op/finalize.log"
            pushed=$(awk '$2 == "digest:" && !seen++ {print $3}' "$op/push-final.log")
            [[ $pushed =~ ^sha256:[0-9a-f]{64}$ ]] || exit 72
            actual=$({{RegistryDigest(plan.Reference)}}) || exit 72
            [[ $actual == "$pushed" ]] || exit 72
            digest=$pushed
            """:"digest=-";
        var rollback=previousDigest is null?"":$$"""
            docker_cmd pull {{Quote(repository+"@"+previousDigest)}} >> "$op/finalize.log" 2>&1 &&
            docker_cmd tag {{Quote(repository+"@"+previousDigest)}} "$target" &&
            docker_cmd push "$target" >> "$op/finalize.log" 2>&1 &&
            [[ $({{RegistryDigest(plan.Reference)}}) == {{Quote(previousDigest)}} ]] || restored=0
            """;
        if(previousDigest is null && plan.RequiresPush) rollback="if (( publication_started )); then restored=0; fi";
        var registryGuard=!plan.RequiresPush?"":previousDigest is not null
            ? "[[ $("+RegistryDigest(plan.Reference)+") == "+Quote(previousDigest)+" ]] || exit 45"
            : $$"""
              if existing=$( { {{RegistryDigest(plan.Reference)}}; } 2> "$op/tag-check.err"); then
                exit 45
              else
                grep -Eiq 'not found|manifest unknown|MANIFEST_UNKNOWN' "$op/tag-check.err" || exit 45
              fi
              """;
        var result=await ssh.RunAsync("bash -s",ct,LinuxText($$"""
            set -euo pipefail
            op={{operation}}; target={{target}}; candidate={{Quote(candidate.Reference)}}; expected={{id}}; backup={{backup}}
            docker_cmd() { {{docker}} "$@"; }
            [[ $(realpath -e -- "$op") == "$op" ]] || exit 45
            exec 8> "$op/finalize.lock"; flock -n 8 || exit 75
            if test -e /run/v8-ci-docker-update.lock; then
                test ! -L /run/v8-ci-docker-update.lock
                exec 6</run/v8-ci-docker-update.lock
                flock -s 6
            fi
            tag_lock={{tagLock}}; [[ ! -L $tag_lock ]] || exit 45
            exec 7> "$tag_lock"; flock -n 7 || exit 75
            resumed=0
            {{(imported is not {TargetCaptured:true}?"":$$"""
              if [[ -f $op/promotion-started && ! -L $op/promotion-started ]]; then
                [[ $(sed -n '1p' "$op/promotion-started") == {{Quote(imported.PreviousImageId??"")}} && $(sed -n '2p' "$op/promotion-started") == {{Quote(previousDigest??"")}} && $(sed -n '3p' "$op/promotion-started") == "$expected" ]] || exit 45
                [[ $(docker_cmd image inspect --format {{Quote("{{.Id}}")}} -- "$target" 2>/dev/null || true) == "$expected" ]] && resumed=1
              fi
              """)}}
            {{registryGuard}}
            {{(imported is not {TargetCaptured:true}?"":"[[ $resumed == 1 || $(docker_cmd image inspect --format "+Quote("{{.Id}}")+" -- \"$target\" 2>/dev/null || true) == "+Quote(imported.PreviousImageId??"")+" ]] || exit 45")}}
            {{(imported is null ? "" : "[[ $(" + docker + " info --format " + Quote("{{.ID}}") + ") == " + Quote(imported.RemoteEngineId) + " ]] || exit 45")}}
            [[ $({{ImageIdentity(candidate.Reference)}}) == {{Quote(candidate.ImageId+" "+artifactOperation.ToString("N"))}} ]] || exit 45
            old=$(docker_cmd image inspect --format {{Quote("{{.Id}}")}} -- "$target" 2>/dev/null || true)
            {{(imported is not {TargetCaptured:true}?"":"if [[ $resumed == 1 ]]; then old="+Quote(imported.PreviousImageId??"")+"; fi")}}
            if [[ -n $old ]]; then docker_cmd tag "$old" "$backup"; fi
            changed=0; publication_started=0
            restore() {
              code=$?; trap - EXIT
              if (( code != 0 && changed == 1 )) && [[ ! -f "$op/finalized" ]]; then
                restored=1
                if [[ -n $old ]]; then docker_cmd tag "$old" "$target" || restored=0
                else docker_cmd image rm --no-prune -- "$target" >> "$op/finalize.log" 2>&1 || restored=0; fi
                {{rollback}}
                if [[ $restored == 1 ]]; then
                  if [[ -n $old ]]; then docker_cmd image rm --no-prune -- "$backup" >> "$op/finalize.log" 2>&1 || true; fi
                  rm -f -- "$op/promotion-started"
                  printf 'restored\n'; exit 0
                fi
              fi
              exit "$code"
            }
            trap restore EXIT
            printf '%s\n%s\n%s\n' "$old" {{Quote(previousDigest??"")}} "$expected" > "$op/promotion-started.tmp"
            mv -f -- "$op/promotion-started.tmp" "$op/promotion-started"
            changed=1
            docker_cmd tag "$expected" "$target"
            {{publish}}
            [[ $(docker_cmd image inspect --format {{Quote("{{.Id}}")}} -- "$target") == "$expected" ]]
            printf '%s\nsucceeded\tcomplete\t%s\t%s\t%s\t%s\t%s\n' "$target" "$expected" "$digest" {{Quote(candidate.RunnerCommit??"-")}} {{Quote(candidate.RunnerVersion!)}} {{Quote(candidate.RunnerSha256??"-")}} > "$op/finalized.tmp"
            mv -f -- "$op/finalized.tmp" "$op/finalized"
            date +%s > "$op/finished-at.tmp" && mv -f -- "$op/finished-at.tmp" "$op/finished-at"
            trap - EXIT
            rm -f -- "$op/promotion-started"
            if [[ $({{ImageIdentity(candidate.Reference)}} 2>/dev/null || true) == {{Quote(candidate.ImageId+" "+artifactOperation.ToString("N"))}} ]]; then
              docker_cmd image rm --no-prune -- "$candidate" >> "$op/finalize.log" 2>&1 || true
            fi
            if [[ -n $old && $(docker_cmd image inspect --format {{Quote("{{.Id}}")}} -- "$backup" 2>/dev/null || true) == "$old" ]]; then
              docker_cmd image rm --no-prune -- "$backup" >> "$op/finalize.log" 2>&1 || true
            fi
            {{OldImageRemovalScript("docker_cmd", "old", "expected", PinnedReplacementIds(profile, plan.Reference))}}
            printf 'published\n'
            """),TimeSpan.FromMinutes(30));
        if(result.ExitCode!=0) throw new IOException("Итоговый тег не подтверждён. Сверьте состояние обслуживания перед повтором.");
        if(result.Output.Trim()=="restored") return candidate with {Log=candidate.Log+"\nНе удалось заменить итоговый тег. Прежний образ восстановлен."};
        return await GetStatusAsync(candidate.OperationId,ct) ?? throw new IOException("Итоговое состояние сборки недоступно.");
    }
}
