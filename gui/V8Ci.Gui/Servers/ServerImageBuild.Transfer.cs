using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed record ImportedCiImage(Guid DeliveryId, Guid BuildOperationId, string ImageId, string? RunnerCommit,
    string RunnerVersion, string RunnerSha256, string RemoteEngineId);

public sealed partial class ServerImageBuild
{
    internal async Task<string> ProbeTransferEngineAsync(CancellationToken ct)
    {
        var result = await ssh.RunAsync($"# v8-ci-transfer-engine\n{docker} info --format {Quote("{{json .}}")}", ct);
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
        Func<string, string, CancellationToken, Task> send, IProgress<LocalBuildProgress>? progress, CancellationToken ct)
    {
        if (!checkpoint.Matches(profile, checkpoint.Project) || checkpoint.Artifact is not { } artifact || checkpoint.RemoteEngineId is not { } engine ||
            artifact.BuildOperationId == Guid.Empty || !Hash.IsMatch(artifact.Image.Id) || artifact.Inputs.RunnerVersion is not { } runnerVersion ||
            !Version.IsMatch(runnerVersion) || artifact.Inputs.RunnerSha256 is not { } runnerHash || !Regex.IsMatch(runnerHash, @"\A[0-9a-f]{64}\z") ||
            artifact.Inputs.RunnerCommit is { } runnerCommit && !Commit.IsMatch(runnerCommit))
            throw new IOException("Не найден подтверждённый локальный образ для этой доставки.");
        if (await ProbeTransferEngineAsync(ct) != engine) throw new IOException("Docker Engine сервера изменился. Доставка остановлена.");
        var recovered = await GetStatusAsync(checkpoint.DeliveryId, ct);
        if (recovered is { Verified: true, Stage: "imported" or "complete" }) return recovered;
        var plan = Preview(checkpoint.DeliveryId, artifact.Inputs);
        ServerProjectProfiles.RequireUnsharedBuildTarget(profile, plan.Reference);
        var operation = OperationPath(checkpoint.DeliveryId);
        var receipt = new ImportedCiImage(checkpoint.DeliveryId, artifact.BuildOperationId, artifact.Image.Id, artifact.Inputs.RunnerCommit,
            runnerVersion, runnerHash, engine);
        var payload = JsonSerializer.Serialize(receipt);
        var setup = await ssh.RunAsync("bash -s", ct, LinuxText($$"""
            # v8-ci-transfer-record
            set -euo pipefail
            umask 077
            op={{Quote(operation)}}; parent=${op%/*}
            [[ $(realpath -m -- "$parent") == "$parent" ]]
            mkdir -p -- "$parent"
            [[ $(realpath -e -- "$parent") == "$parent" ]]
            if ! mkdir -m 700 -- "$op"; then [[ -d $op && $(realpath -e -- "$op") == "$op" && -O $op ]]; fi
            [[ ! -L $op/worker.lock ]]
            exec 9> "$op/worker.lock"; flock -n 9 || exit 75
            # A prior failed staging/scanner attempt may have left its own bundle. No prune or recursive deletion.
            for attempt in "$op"/scanner-*; do
              [[ -e $attempt ]] || continue
              [[ ${attempt##*/} =~ ^scanner-[0-9a-f]{32}$ && -d $attempt && $(realpath -e -- "$attempt") == "$attempt" ]]
              for name in scanner.tar scanner.py scanner.json; do
                [[ ! -L $attempt/$name ]]
                rm -f -- "$attempt/$name"
              done
              rmdir -- "$attempt"
            done
            if [[ -e $op/import.json ]]; then
              {{RegularFile(operation + "/import.json")}}
              printf '%s' {{Quote(payload)}} | cmp -s - "$op/import.json"
            else
              printf '%s' {{Quote(payload)}} > "$op/import.json.tmp"
              mv -f -- "$op/import.json.tmp" "$op/import.json"
              printf '%s\n' {{Quote(plan.CandidateReference)}} > "$op/reference"
              printf 'staging\ttransfer\t-\t-\t-\t-\n' > "$op/status"
              date +%s > "$op/started-at"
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
        if (probe.ExitCode != 0)
        {
            await RequireComponentStorageAsync(checked(Math.Max(artifact.Image.SizeBytes * 2, 512L << 20)), ct);
            progress?.Report(new("transfer", "Передача готового CI-образа на сервер"));
            var load = LinuxText($$"""
                set -euo pipefail
                umask 077
                op={{Quote(operation)}}
                [[ $(realpath -e -- "$op") == "$op" && -O $op ]]
                {{gate}}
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
                {{docker}} image tag {{Quote(artifact.Image.Id)}} {{Quote(candidate)}}
                """));
            if (tagged.ExitCode != 0) throw new IOException("Имеющийся образ сервера не прошёл проверку. Повторите проверку доставки.");
        }
        progress?.Report(new("transfer", "Образ загружен; подготовка Sonar Scanner и проверка"));
        var attempt = operation + "/scanner-" + Guid.NewGuid().ToString("N");
        await RequireAsync("umask 077; mkdir -m 700 -- " + Quote(attempt), "Не удалось подготовить Sonar Scanner.", ct);
        using var scanner = artifact.Inputs.ServerWithoutInternet ? await prepareScanner(artifact.Inputs, ct, null) : null;
        await StageScannerAsync(scanner, attempt, ct, null, null);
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
              rm -f -- "$scanner/scanner.tar" "$scanner/scanner.py" "$scanner/scanner.json"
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
        var path = OperationPath(state.OperationId) + "/import.json";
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
            return receipt;
        }
        catch (JsonException error) { throw new IOException("Повреждена запись импорта CI-образа.", error); }
    }
}
