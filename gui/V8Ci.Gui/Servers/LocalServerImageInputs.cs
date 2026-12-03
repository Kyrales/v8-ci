using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    // Keep ExistingServerPath/StorageScope: the physical local cache does not change provenance.
    internal async Task<RemoteImageInputs> PrepareLocalInputsAsync(RemoteImageInputs inputs, string cacheRoot, CancellationToken ct)
    {
        var id=Guid.NewGuid();
        var plan=Preview(id,inputs); // Includes ownership/path checks for every saved input.
        var files=Files(inputs,plan).ToArray();
        if(inputs.RunnerServerPath is null&&files.All(file=>file.Input.ExistingServerPath is null))
            return await MaterializeLocalInputsAsync(inputs,files,cacheRoot,"",ct);

        var operation=OperationPath(id);
        var inputLock=Quote(root+"/.input-store.lock");
        var completed=false;
        try
        {
            await RequireAsync(LinuxText($$"""
                # v8-ci-local-input-read-start
                set -eu
                umask 077; op={{Quote(operation)}}; parent=${op%/*}
                test "$(realpath -m -- "$parent")" = "$parent"
                mkdir -p -- "$parent"
                test "$(realpath -e -- "$parent")" = "$parent"
                test ! -L {{inputLock}}
                exec 7>>{{inputLock}}; flock -s 7
                pending=$(mktemp -d -- "$parent/.read-preparing.XXXXXXXX")
                trap 'rm -f -- "$pending/reference" "$pending/started-at" "$pending/status"; rmdir -- "$pending"' EXIT
                printf '%s\n' {{Quote(plan.Reference)}} > "$pending/reference"
                date +%s > "$pending/started-at"
                printf '%s\n' {{Quote(EmptyState)}} > "$pending/status"
                test ! -e "$op" && test ! -L "$op"
                mv -T -- "$pending" "$op"
                trap - EXIT
                exec 7>&-
                {{WatchStaging(operation,DiscardStagingCommand(operation),"grep -q '^staging' -- \"$1/status\"")}}
                """),"Не удалось зарегистрировать чтение файлов на сервере.",ct);
            // Refresh before each remote read. Every individual SSH read or SFTP download is bounded.
            var status=Quote(operation+"/status");
            var heartbeat=$"grep -q '^staging' -- {status} && touch -- {status} && ";
            var prepared=await MaterializeLocalInputsAsync(inputs,files,cacheRoot,heartbeat,ct);
            completed=true;
            return prepared;
        }
        finally
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                var terminal=(completed?"ready":"failed")+"\tlocal-inputs\t-\t-\t-\t-";
                await RequireAsync(LinuxText($$"""
                    # v8-ci-local-input-read-finish
                    set -eu
                    op={{Quote(operation)}}
                    test -e "$op" || exit 0
                    test "$(realpath -e -- "$op")" = "$op" && test -O "$op" && test ! -L "$op/worker.lock"
                    exec 9> "$op/worker.lock"; flock -x 9
                    test ! -f "$op/status" || grep -q '^staging' -- "$op/status" || exit 0
                    printf '%s\n' {{Quote(terminal)}} > "$op/status.tmp"
                    mv -- "$op/status.tmp" "$op/status"
                    """),"Не удалось завершить чтение файлов на сервере.",cleanup.Token);
            }
            catch(Exception error) when(!completed&&(error is IOException or TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshException))
            { /* Preserve the read failure. The server watchdog will close the abandoned reservation. */ }
        }
    }

    private async Task<RemoteImageInputs> MaterializeLocalInputsAsync(RemoteImageInputs inputs,
        IReadOnlyList<(RemoteImageInput Input,string Name,string Destination)> files,string cacheRoot,string heartbeat,CancellationToken ct)
    {
        var prepared = inputs;
        foreach (var (input, name, _) in files)
        {
            var materialized = await MaterializeLocalInputAsync(input, name, cacheRoot, heartbeat, ct);
            prepared = name switch
            {
                "base.dt" or "1Cv8.1CD" => prepared with { Base = materialized },
                "platform.run" => prepared with { Platform = materialized },
                _ => prepared with { Edt = materialized }
            };
        }
        if (inputs.RunnerServerPath is { } runnerPath)
        {
            var runnerInput=new RemoteImageInput("",runnerPath){StorageScope=inputs.RunnerStorageScope,ContentSha256=inputs.RunnerSha256};
            var runner = await MaterializeLocalInputAsync(runnerInput, "v8-runner", cacheRoot, heartbeat, ct);
            var hash = await FileHashAsync(runner.LocalPath, ct);
            var version = inputs.RunnerVersion;
            if (version is null)
            {
                var probe = await ssh.RunAsync(heartbeat+StoredInputCheck(runnerInput, runnerPath) +
                    " && " + Quote(runnerPath) + " --version", ct);
                var text = probe.Output.Trim();
                if (probe.ExitCode != 0 || !text.StartsWith("v8-runner ") || !Version.IsMatch(text[10..]))
                    throw new IOException("Не удалось проверить сохранённый v8-runner.");
                version = text[10..];
            }
            if (inputs.RunnerSha256 is { } expected && hash != expected)
                throw new IOException("Сохранённый v8-runner изменился. Выберите репозиторий и версию заново.");
            prepared = prepared with { RunnerLocalPath = runner.LocalPath, RunnerVersion = version, RunnerSha256 = hash };
        }
        return prepared;
    }

    private async Task<RemoteImageInput> MaterializeLocalInputAsync(RemoteImageInput input, string name, string cacheRoot,string heartbeat,CancellationToken ct)
    {
        if (input.ExistingServerPath is not { } path)
        {
            ValidateLocalFile(input.LocalPath, name);
            return input;
        }
        var command = heartbeat+StoredInputCheck(input, path) + " && printf '%s\\t%s\\n' \"$(sha256sum -- " + Quote(path) +
            " | cut -d' ' -f1)\" \"$(stat -c %s -- " + Quote(path) + ")\"";
        async Task<(string Hash, long Bytes)> Inspect()
        {
            var probe = await ssh.RunAsync(command, ct, timeout: TimeSpan.FromMinutes(10));
            var fields = probe.Output.Trim().Split('\t');
            if (probe.ExitCode != 0 || fields.Length != 2 || !Regex.IsMatch(fields[0], "\\A[0-9a-f]{64}\\z") ||
                !long.TryParse(fields[1], out var size) || size <= 0)
                throw new IOException("Сохранённый файл недоступен или изменён: " + path);
            return (fields[0], size);
        }
        var expected = await Inspect();
        var directory = Path.Combine(Path.GetFullPath(cacheRoot), expected.Hash);
        Directory.CreateDirectory(directory); SeedPreparation.RequireRegular(directory);
        var local = Path.Combine(directory, name);
        if (File.Exists(local))
        {
            SeedPreparation.RequireRegular(local);
            if (new FileInfo(local).Length == expected.Bytes && await FileHashAsync(local, ct) == expected.Hash)
                return input with { LocalPath = local };
        }
        var drive = new DriveInfo(Path.GetPathRoot(directory)!);
        if (drive.AvailableFreeSpace < checked(expected.Bytes + (256L << 20)))
            throw new IOException("Недостаточно места на ПК для выбранного файла: " + name);
        var partial = local + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
                await ssh.DownloadAsync(path, target, ct);
            if (new FileInfo(partial).Length != expected.Bytes || await FileHashAsync(partial, ct) != expected.Hash || await Inspect() != expected)
                throw new IOException("Контрольная сумма скачанного файла не совпала: " + name);
            File.Move(partial, local, true);
            return input with { LocalPath = local };
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    private static async Task<string> FileHashAsync(string path, CancellationToken ct)
    {
        SeedPreparation.RequireRegular(path);
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}
