using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed record ImportedCiImage(Guid DeliveryId, Guid BuildOperationId, string ImageId, string? RunnerCommit,
    string RunnerVersion, string RunnerSha256, string RemoteEngineId)
{
    public bool TargetCaptured { get; init; }
    public string? PreviousImageId { get; init; }
    public string? FinalReference { get; init; }
}

public sealed partial class ServerImageBuild
{
    internal async Task<string?> ReadTransferTargetIdAsync(string reference,CancellationToken ct)
    {
        ComponentImageRecipe.ValidateReference(reference);
        var result=await ssh.RunAsync($"id=$({docker} image inspect --format {Quote("{{.Id}}") } -- {Quote(reference)} 2>/dev/null) || {{ {docker} info >/dev/null || exit 45; exit 44; }}; printf '%s' \"$id\"",ct);
        if(result.ExitCode==44)return null;
        var id=result.Output.Trim();
        if(result.ExitCode!=0||!Hash.IsMatch(id))throw new IOException("Не удалось проверить прежний тег на сервере.");
        return id;
    }
    internal async Task<string> ProbeTransferEngineAsync(CancellationToken ct)
    {
        var result = await ssh.RunAsync($"# v8-ci-transfer-engine\ncommand -v bash >/dev/null && command -v python3 >/dev/null && {docker} info --format {Quote("{{json .}}")}", ct);
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var data = document.RootElement;
            var id = data.GetProperty("ID").GetString();
            if (result.ExitCode != 0 || data.GetProperty("OSType").GetString() != "linux" ||
                data.GetProperty("Architecture").GetString() is not ("amd64" or "x86_64") ||
                id is null || !Regex.IsMatch(id, @"\A[A-Za-z0-9:_.-]{1,200}\z"))
                throw new IOException("На сервере требуется доступный Docker Linux x64 с подтверждённым Engine ID.");
            return id;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw new IOException("Не удалось проверить Docker сервера.", error); }
    }

    internal async Task<RemoteImageBuildState> ImportLocalAsync(LocalServerImageCheckpoint checkpoint,
        Func<string, string, CancellationToken, Task> send, IProgress<LocalBuildProgress>? progress, CancellationToken ct,
        Func<CancellationToken,Task<IReadOnlyList<ImageLayer>?>>? readLayers=null)
    {
        if (!checkpoint.Matches(profile, checkpoint.Project) || checkpoint.Artifact is not { } artifact || checkpoint.RemoteEngineId is not { } engine ||
            artifact.BuildOperationId == Guid.Empty || !Hash.IsMatch(artifact.Image.Id) || artifact.Inputs.RunnerVersion is not { } runnerVersion ||
            !Version.IsMatch(runnerVersion) || artifact.Inputs.RunnerSha256 is not { } runnerHash || !Regex.IsMatch(runnerHash, @"\A[0-9a-f]{64}\z") ||
            artifact.Inputs.RunnerCommit is { } runnerCommit && !Commit.IsMatch(runnerCommit))
            throw new IOException("Не найден подтверждённый локальный образ для этой доставки.");
        if (await ProbeTransferEngineAsync(ct) != engine) throw new IOException("Docker Engine сервера изменился. Доставка остановлена.");
        var plan = Preview(checkpoint.DeliveryId, artifact.Inputs);
        var recovered = await GetStatusAsync(checkpoint.DeliveryId, ct);
        if (recovered is { Verified: true, Stage: "imported" or "complete" })
        {
            var imported=await ReadImportReceiptAsync(recovered,ct);
            if(imported?.BuildOperationId!=artifact.BuildOperationId||recovered.ImageId!=artifact.Image.Id||
                recovered.RunnerCommit!=artifact.Inputs.RunnerCommit||recovered.RunnerVersion!=runnerVersion||recovered.RunnerSha256!=runnerHash||
                imported.RemoteEngineId!=engine||imported.TargetCaptured!=checkpoint.RemoteTargetCaptured||imported.PreviousImageId!=checkpoint.PreviousRemoteImageId||
                imported.FinalReference is {} final&&final!=plan.Reference||recovered.Reference!=plan.Reference&&recovered.Reference!=plan.CandidateReference)
                throw new IOException("Состояние сервера не соответствует локальному образу доставки.");
            if(recovered.Reference==plan.Reference)await CleanupCompletedImportAsync(checkpoint,plan,ct);
            return recovered;
        }
        ServerProjectProfiles.RequireUnsharedBuildTarget(profile, plan.Reference);
        var operation = await ResolveOperationPathAsync(checkpoint.DeliveryId,ct,true);
        var receipt = new ImportedCiImage(checkpoint.DeliveryId, artifact.BuildOperationId, artifact.Image.Id, artifact.Inputs.RunnerCommit,
            runnerVersion, runnerHash, engine) { TargetCaptured=checkpoint.RemoteTargetCaptured,PreviousImageId=checkpoint.PreviousRemoteImageId,FinalReference=plan.Reference };
        var payload = JsonSerializer.Serialize(receipt);
        var setup = await ssh.RunAsync("bash -s", ct, LinuxText($$"""
            # v8-ci-transfer-record
            set -euo pipefail
            umask 077
            op={{Quote(operation)}}; parent=${op%/*}
            [[ $(realpath -m -- "$parent") == "$parent" ]]
            mkdir -p -- "$parent"
            [[ $(realpath -e -- "$parent") == "$parent" ]]
            [[ ! -L {{Quote(root+"/locks/inputs.lock")}} ]]
            exec 7>>{{Quote(root+"/locks/inputs.lock")}}; flock -s 7
            if ! mkdir -m 700 -- "$op"; then [[ -d $op && $(realpath -e -- "$op") == "$op" && -O $op ]]; fi
            [[ ! -L $op/worker.lock ]]
            exec 9> "$op/worker.lock"; flock -n 9 || exit 75
            [[ ! -e $op/discarded ]] || exit 45
            # A prior failed staging/scanner attempt may have left its own bundle. No prune or recursive deletion.
            for attempt in "$op"/scanner-*; do
              [[ -e $attempt ]] || continue
              [[ ${attempt##*/} =~ ^scanner-[0-9a-f]{32}$ && -d $attempt && $(realpath -e -- "$attempt") == "$attempt" ]]
              for name in scanner.tar scanner.py scanner.json scanner-installed.json scanner-installed.json.tmp; do
                [[ ! -L $attempt/$name ]]
                rm -f -- "$attempt/$name"
              done
              for partial in "$attempt"/scanner.tar.*.partial; do
                [[ -e $partial ]] || continue
                [[ ${partial##*/} =~ ^scanner\.tar\.[0-9a-f]{32}\.partial$ && ! -L $partial && -f $partial ]]
                rm -f -- "$partial"
              done
              rmdir -- "$attempt"
            done
            if [[ -e $op/import.json ]]; then
              {{RegularFile(operation + "/import.json")}}
              printf '%s' {{Quote(payload)}} | cmp -s - "$op/import.json"
            else
              printf '%s' {{Quote(payload)}} > "$op/import.json.tmp"
              printf '%s\n' {{Quote(plan.CandidateReference)}} > "$op/reference"
              printf 'staging\ttransfer\t-\t-\t-\t-\n' > "$op/status"
              date +%s > "$op/started-at"
              mv -f -- "$op/import.json.tmp" "$op/import.json"
            fi
            """));
        if (setup.ExitCode != 0) throw new IOException("Доставка уже выполняется либо запись операции изменилась. Обновите состояние.");
        var candidate = plan.CandidateReference;
        var imageCheck = $"test \"$({ImageIdentity(artifact.Image.Id)})\" = {Quote(artifact.Image.Id + " " + artifact.BuildOperationId.ToString("N"))}";
        var probe = await ssh.RunAsync("# v8-ci-local-image-probe\n" + imageCheck, ct);
        var gate = $$"""
            [[ ! -L $op/worker.lock ]]
            exec 9> "$op/worker.lock"; flock -n 9 || exit 75
            if test -e /run/v8-ci-docker-update.lock; then
              test ! -L /run/v8-ci-docker-update.lock
              exec 8</run/v8-ci-docker-update.lock; flock -s 8
            fi
            [[ $({{docker}} info --format {{Quote("{{.ID}}")}}) == {{Quote(engine)}} ]] || exit 45
            """;
        var verification = $$"""
            {{imageCheck}}
            [[ $({{docker}} image inspect --format {{Quote("{{.Os}} {{.Architecture}} {{index .Config.Labels \"v8-ci.runner-sha256\"}}")}} -- {{Quote(artifact.Image.Id)}}) == {{Quote("linux amd64 " + runnerHash)}} ]]
            """;
        var candidateGuard=$$"""
            existing=$({{ImageIdentity(candidate)}} 2>/dev/null || true)
            [[ -z $existing || $existing == {{Quote(artifact.Image.Id+" "+artifact.BuildOperationId.ToString("N"))}} ]] || exit 45
            """;
        if (probe.ExitCode != 0)
        {
            var space=await CheckTransferStorageAsync(artifact.Image.SizeBytes,readLayers is null?null:await readLayers(ct),ct);
            progress?.Report(new("transfer", "Передача готового CI-образа на сервер. "+space.Detail));
            var load = LinuxText($$"""
                set -euo pipefail
                umask 077
                op={{Quote(operation)}}
                [[ $(realpath -e -- "$op") == "$op" && -O $op ]]
                {{gate}}
                {{candidateGuard}}
                printf 'running\tload\t-\t-\t-\t-\n' > "$op/status.tmp"; mv -f -- "$op/status.tmp" "$op/status"
                trap 'code=$?; if ((code!=0)); then printf "failed\tload\t-\t-\t-\t-\n" > "$op/status.tmp"; mv -f -- "$op/status.tmp" "$op/status"; fi; exit "$code"' EXIT
                {{docker}} image load > "$op/load.log" 2>&1
                {{verification}}
                [[ $({{ImageIdentity(candidate)}}) == {{Quote(artifact.Image.Id + " " + artifact.BuildOperationId.ToString("N"))}} ]]
                printf 'staging\tscanner\t-\t-\t-\t-\n' > "$op/status.tmp"; mv -f -- "$op/status.tmp" "$op/status"
                """);
            // No shell text is ever placed on stdin: that channel is exclusively the binary Docker stream.
            await send(candidate, "bash -c " + Quote(load), ct);
        }
        else
        {
            var tagged = await ssh.RunAsync("bash -s", ct, LinuxText($$"""
                set -euo pipefail
                op={{Quote(operation)}}
                [[ $(realpath -e -- "$op") == "$op" && -O $op ]]
                {{gate}}
                {{verification}}
                {{candidateGuard}}
                {{docker}} image tag {{Quote(artifact.Image.Id)}} {{Quote(candidate)}}
                """));
            if (tagged.ExitCode != 0) throw new IOException("Имеющийся образ сервера не прошёл проверку. Повторите проверку доставки.");
        }
        progress?.Report(new("transfer", "Образ загружен; подготовка Sonar Scanner и проверка"));
        var attempt = operation + "/scanner-" + Guid.NewGuid().ToString("N");
        var discardScanner = $$"""
            set -eu
            op={{Quote(operation)}}; scanner={{Quote(attempt)}}
            test -d "$scanner" || exit 0
            test "$(realpath -e -- "$scanner")" = "$scanner" && test -O "$scanner"
            test ! -L "$op/worker.lock"
            exec 9> "$op/worker.lock"; flock -n 9
            rm -f -- "$scanner/scanner.tar" "$scanner/scanner.py" "$scanner/scanner.json"
            rmdir -- "$scanner"
            """;
        try
        {
            using var scanner = artifact.Inputs.ServerWithoutInternet ? await prepareScanner(artifact.Inputs, ct, null) : null;
            if(scanner is not null&&!await IsScannerInstalledAsync(scanner.Metadata,ct))
                await RequireComponentStorageAsync(Math.Max(512L<<20,checked(scanner.ArchiveBytes*3)),ct);
            await RequireAsync("umask 077; mkdir -m 700 -- " + Quote(attempt) + " || exit 45;\n" + WatchStaging(attempt,discardScanner),
                "Не удалось подготовить Sonar Scanner.",ct);
            await StageScannerAsync(scanner, attempt, ct, null, null,checkStorage:true);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try { await RequireAsync(discardScanner,"Не удалось очистить временные файлы Sonar Scanner.",cleanup.Token); }
            catch(Exception error)when(error is IOException or TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshException) { }
            throw;
        }
        var scan = await ssh.RunAsync("bash -s", ct, LinuxText($$"""
            # v8-ci-transfer-scanner
            set -euo pipefail
            op={{Quote(operation)}}; scanner={{Quote(attempt)}}
            [[ $(realpath -e -- "$op") == "$op" && -O $op && $(realpath -e -- "$scanner") == "$scanner" ]]
            {{gate}}
            {{verification}}
            printf 'running\tsonar-scanner\t-\t-\t-\t-\n' > "$op/status.tmp"; mv -f -- "$op/status.tmp" "$op/status"
            finish() {
              code=$?; trap - EXIT
              rm -f -- "$scanner/scanner.tar" "$scanner/scanner.py" "$scanner/scanner.json" "$scanner/scanner-installed.json" "$scanner/scanner-installed.json.tmp"
              rmdir -- "$scanner" || true
              if ((code!=0)); then printf 'failed\tsonar-scanner\t-\t-\t-\t-\n' > "$op/status.tmp"; mv -f -- "$op/status.tmp" "$op/status"; fi
              exit "$code"
            }
            trap finish EXIT
            cd -- "$scanner"
            python3 scanner.py scanner.json > "$op/scanner.log" 2>&1
            {{verification}}
            printf 'succeeded\timported\t%s\t-\t%s\t%s\t%s\n' {{Quote(artifact.Image.Id)}} {{Quote(artifact.Inputs.RunnerCommit ?? "-")}} {{Quote(runnerVersion)}} {{Quote(runnerHash)}} > "$op/status.tmp"
            mv -f -- "$op/status.tmp" "$op/status"
            """), TimeSpan.FromHours(2));
        if (scan.ExitCode != 0) throw new IOException("Образ доставлен, но Sonar Scanner или итоговая проверка не завершены. Повторите доставку для продолжения без пересборки.");
        return await GetStatusAsync(checkpoint.DeliveryId, ct) is { Verified: true } result ? result :
            throw new IOException("Импорт CI-образа ещё не подтверждён.");
    }

    private async Task<ImportedCiImage?> ReadImportReceiptAsync(RemoteImageBuildState state, CancellationToken ct)
    {
        var path = (await ResolveOperationPathAsync(state.OperationId,ct)) + "/import.json";
        var result = await ssh.RunAsync($"# v8-ci-import-receipt\nif test -e {Quote(path)}; then {RegularFile(path)} && head -c 16384 -- {Quote(path)}; fi", ct);
        if (result.ExitCode != 0) throw new IOException("Не удалось проверить запись импорта CI-образа.");
        if (string.IsNullOrWhiteSpace(result.Output)) return null;
        try
        {
            var receipt = JsonSerializer.Deserialize<ImportedCiImage>(result.Output);
            if (receipt is null || receipt.DeliveryId != state.OperationId || receipt.BuildOperationId == Guid.Empty ||
                receipt.ImageId != state.ImageId || receipt.RunnerCommit != state.RunnerCommit || receipt.RunnerVersion != state.RunnerVersion ||
                receipt.RunnerSha256 != state.RunnerSha256 || !Regex.IsMatch(receipt.RemoteEngineId, @"\A[A-Za-z0-9:_.-]{1,200}\z"))
                throw new IOException("Запись импорта не соответствует проверяемому образу.");
            if(receipt.PreviousImageId is {} previous&&!Hash.IsMatch(previous)||receipt.TargetCaptured&&string.IsNullOrEmpty(receipt.FinalReference))
                throw new IOException("Повреждена исходная запись итогового тега.");
            return receipt;
        }
        catch (JsonException error) { throw new IOException("Повреждена запись импорта CI-образа.", error); }
    }

    internal async Task DiscardLocalTransferAsync(LocalServerImageCheckpoint checkpoint,CancellationToken ct)
    {
        if(!checkpoint.Matches(profile,checkpoint.Project)||checkpoint.Artifact is not {} artifact)
            throw new IOException("Не найден образ незавершённой доставки.");
        if(profile.PendingMaintenance is not null||profile.PendingImageChange is not null)
            throw new IOException("Сначала завершите проверку обслуживания и восстановление Runner.");
        if(await ProbeTransferEngineAsync(ct)!=checkpoint.RemoteEngineId)throw new IOException("Docker Engine сервера изменился.");
        var state=await GetStatusAsync(checkpoint.DeliveryId,ct);
        if(state is null)return;
        var plan=Preview(checkpoint.DeliveryId,artifact.Inputs);
        if(state.Verified&&state.Reference==plan.Reference)
            throw new IOException("Образ уже сохранён на сервере. Повторите проверку доставки для завершения операции.");
          if(checkpoint.RemoteTargetCaptured&&await ReadTransferTargetIdAsync(plan.Reference,ct)!=checkpoint.PreviousRemoteImageId)
              throw new IOException("Итоговый тег изменился. Доставка сохранена: сначала сверьте состояние финализации.");
        var expected=new RemoteImageBuildState(checkpoint.DeliveryId,"staging","transfer",plan.CandidateReference,
            artifact.Image.Id,null,artifact.Inputs.RunnerCommit,artifact.Inputs.RunnerVersion,"",false){RunnerSha256=artifact.Inputs.RunnerSha256};
        var receipt=await ReadImportReceiptAsync(expected,ct);
        if(receipt is not null&&receipt.BuildOperationId!=artifact.BuildOperationId)throw new IOException("Не удалось подтвердить принадлежность временного образа.");
        var op=(await ResolveOperationPathAsync(checkpoint.DeliveryId,ct));
        var result=await ssh.RunAsync("bash -s",ct,LinuxText($$"""
            # v8-ci-discard-local-transfer
            set -euo pipefail
            op={{Quote(op)}}
            [[ $(realpath -e -- "$op") == "$op" && -O $op && ! -L $op/worker.lock && ! -L $op/finalize.lock ]]
            exec 9> "$op/worker.lock"; flock -n 9 || exit 75
            exec 8> "$op/finalize.lock"; flock -n 8 || exit 75
            [[ ! -e $op/finalized ]]
              {{(!checkpoint.RemoteTargetCaptured?"":"[[ $("+docker+" image inspect --format "+Quote("{{.Id}}")+" -- "+Quote(plan.Reference)+" 2>/dev/null || true) == "+Quote(checkpoint.PreviousRemoteImageId??"")+" ]]")}}
              [[ ! -e $op/promotion-started ]]
            if test -e /run/v8-ci-docker-update.lock; then
              test ! -L /run/v8-ci-docker-update.lock
              exec 7</run/v8-ci-docker-update.lock; flock -s 7
            fi
            [[ $({{docker}} info --format {{Quote("{{.ID}}")}}) == {{Quote(checkpoint.RemoteEngineId!)}} ]]
            existing=$({{ImageIdentity(plan.CandidateReference)}} 2>/dev/null || true)
            {{(receipt is not null?"":"[[ ! -e $op/import.json && -z $existing ]]")}}
            if [[ -n $existing ]]; then
              [[ $existing == {{Quote(artifact.Image.Id+" "+artifact.BuildOperationId.ToString("N"))}} ]]
              {{docker}} image rm --no-prune -- {{Quote(plan.CandidateReference)}}
            fi
            for attempt in "$op"/scanner-*; do
              [[ -e $attempt ]] || continue
              [[ ${attempt##*/} =~ ^scanner-[0-9a-f]{32}$ && -d $attempt && $(realpath -e -- "$attempt") == "$attempt" ]]
              for name in scanner.tar scanner.py scanner.json scanner-installed.json scanner-installed.json.tmp; do
                [[ ! -L $attempt/$name ]]; rm -f -- "$attempt/$name"
              done
              for partial in "$attempt"/scanner.tar.*.partial; do
                [[ -e $partial ]] || continue
                [[ ${partial##*/} =~ ^scanner\.tar\.[0-9a-f]{32}\.partial$ && ! -L $partial && -f $partial ]]
                rm -f -- "$partial"
              done
              rmdir -- "$attempt"
            done
            rm -f -- "$op/load.log" "$op/scanner.log"
            printf 'failed\tdiscarded\t-\t-\t-\t-\n' > "$op/status.tmp"; mv -f -- "$op/status.tmp" "$op/status"
            printf 'discarded\n' > "$op/discarded"
            """),TimeSpan.FromMinutes(2));
        if(result.ExitCode!=0)throw new IOException("Временная операция ещё выполняется или изменилась. Состав пока сохранён.");
    }

    private async Task CleanupCompletedImportAsync(LocalServerImageCheckpoint checkpoint,RemoteImageBuildPlan plan,CancellationToken ct)
    {
        var artifact=checkpoint.Artifact!;
        var backup=plan.Reference[..plan.Reference.LastIndexOf(':')]+":v8ci-backup-"+checkpoint.DeliveryId.ToString("N");
        var cleanup=await ssh.RunAsync("bash -s",ct,LinuxText($$"""
            # v8-ci-completed-import-cleanup
            set -euo pipefail
            op={{Quote((await ResolveOperationPathAsync(checkpoint.DeliveryId,ct)))}}
            [[ $(realpath -e -- "$op") == "$op" && -O $op && -f $op/finalized && ! -L $op/finalize.lock ]]
            exec 8> "$op/finalize.lock"; flock -n 8 || exit 75
            if test -e /run/v8-ci-docker-update.lock; then
              test ! -L /run/v8-ci-docker-update.lock
              exec 7</run/v8-ci-docker-update.lock; flock -s 7
            fi
            [[ $({{docker}} info --format {{Quote("{{.ID}}")}}) == {{Quote(checkpoint.RemoteEngineId!)}} ]]
            if [[ $({{ImageIdentity(plan.CandidateReference)}} 2>/dev/null || true) == {{Quote(artifact.Image.Id+" "+artifact.BuildOperationId.ToString("N"))}} ]]; then
              {{docker}} image rm --no-prune -- {{Quote(plan.CandidateReference)}}
            fi
            if [[ -n {{Quote(checkpoint.PreviousRemoteImageId??"")}} && $({{docker}} image inspect --format {{Quote("{{.Id}}")}} -- {{Quote(backup)}} 2>/dev/null || true) == {{Quote(checkpoint.PreviousRemoteImageId??"")}} ]]; then
              {{docker}} image rm --no-prune -- {{Quote(backup)}}
            fi
            old={{Quote(checkpoint.RemoteTargetCaptured ? checkpoint.PreviousRemoteImageId ?? "" : "")}}; expected={{Quote(artifact.Image.Id)}}
            {{OldImageRemovalScript(docker, "old", "expected", PinnedReplacementIds(profile, plan.Reference))}}
            rm -f -- "$op/promotion-started"
            """),TimeSpan.FromMinutes(2));
        if(cleanup.ExitCode!=0)throw new IOException("Не удалось завершить очистку временных тегов доставки.");
    }

    internal async Task RestoreInterruptedImportTargetAsync(LocalServerImageCheckpoint checkpoint,RemoteImageBuildState candidate,CancellationToken ct)
    {
        if(checkpoint.Inputs.TargetRepository is {} repository)
            await EnsureStorageLocksAsync(ct,LocalImageBuild.Reference(checkpoint.Inputs,repository));
        var op=(await ResolveOperationPathAsync(checkpoint.DeliveryId,ct));
        var marker=op+"/promotion-started";
        var read=await ssh.RunAsync($"if test -e {Quote(marker)}; then {RegularFile(marker)} && cat -- {Quote(marker)}; else exit 44; fi",ct);
        if(read.ExitCode==44||read.ExitCode==0&&string.IsNullOrEmpty(read.Output))return;
        var lines=read.Output.Replace("\r\n","\n").Split('\n');
        if(read.ExitCode!=0||!checkpoint.RemoteTargetCaptured||lines.Length<3||lines[0]!=(checkpoint.PreviousRemoteImageId??"")||
            lines[2]!=checkpoint.Artifact?.Image.Id||lines[1].Length>0&&!Hash.IsMatch(lines[1]))
            throw new IOException("Не удалось сверить прерванную финализацию. Доставка сохранена.");
        var plan=Preview(checkpoint.DeliveryId,checkpoint.Artifact!.Inputs);
        var registryGuard=!plan.RequiresPush?"":lines[1].Length>0
            ?"[[ $("+RegistryDigest(plan.Reference)+") == "+Quote(lines[1])+" ]]"
            :"if "+RegistryDigest(plan.Reference)+" > /dev/null 2> "+Quote(op+"/tag-check.err")+"; then exit 45; else grep -Eiq 'not found|manifest unknown|MANIFEST_UNKNOWN' "+Quote(op+"/tag-check.err")+"; fi";
        var result=await ssh.RunAsync("bash -s",ct,LinuxText($$"""
            # v8-ci-restore-interrupted-import-target
            set -euo pipefail
            op={{Quote(op)}}; target={{Quote(plan.Reference)}}
            [[ $(realpath -e -- "$op") == "$op" && ! -e $op/finalized && ! -L $op/worker.lock && ! -L $op/finalize.lock ]]
            exec 9> "$op/worker.lock"; flock -n 9 || exit 75
            exec 8> "$op/finalize.lock"; flock -n 8 || exit 75
            if test -e /run/v8-ci-docker-update.lock; then
              test ! -L /run/v8-ci-docker-update.lock
              exec 7</run/v8-ci-docker-update.lock; flock -s 7
            fi
            tag_lock={{Quote(root+"/"+ImageLockRelativePath(plan.Reference))}}
            [[ ! -L $tag_lock ]]; exec 6> "$tag_lock"; flock -n 6 || exit 75
            [[ $({{docker}} info --format {{Quote("{{.ID}}")}}) == {{Quote(checkpoint.RemoteEngineId!)}} ]]
            printf '%s' {{Quote(read.Output)}} | cmp -s - "$op/promotion-started"
            {{registryGuard}}
            actual=$({{docker}} image inspect --format {{Quote("{{.Id}}")}} -- "$target" 2>/dev/null || true)
            [[ $actual == {{Quote(checkpoint.PreviousRemoteImageId??"")}} || $actual == {{Quote(candidate.ImageId!)}} ]]
            if [[ $actual == {{Quote(candidate.ImageId!)}} ]]; then
              {{(checkpoint.PreviousRemoteImageId is {} previous?docker+" image tag "+Quote(previous)+" \"$target\"":docker+" image rm --no-prune -- \"$target\"")}}
            fi
            rm -f -- "$op/promotion-started"
            """),TimeSpan.FromMinutes(2));
        if(result.ExitCode!=0)throw new IOException("Прерванную публикацию не удалось однозначно восстановить. Runner и запись доставки сохранены.");
    }
}
