using System.Globalization;
using System.IO;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    public async Task EnsureStorageAsync(RemoteImageInputs inputs, CancellationToken ct,long preparedBytes=0)
    {
        var plan = Preview(Guid.NewGuid(), inputs);
        if(preparedBytes<0)throw new ArgumentOutOfRangeException(nameof(preparedBytes));
        long inputBytes = preparedBytes;
        long savedBytes = 0;
        foreach (var (input, name, destination) in Files(inputs, plan))
        {
            if (input.ExistingServerPath is null)
            {
                ValidateLocalFile(input.LocalPath, name);
                inputBytes = checked(inputBytes + new FileInfo(input.LocalPath).Length);
            }
            else
            {
                var source=input.ExistingServerPath;
                var size = await ssh.RunAsync($"{StoredInputCheck(input,source)} && stat -c %s -- {Quote(source)}", ct);
                if (size.ExitCode != 0 || !long.TryParse(size.Output.Trim(), out var bytes) || bytes <= 0)
                    throw new IOException("Не удалось определить размер сохранённого файла: " + source);
                inputBytes = checked(inputBytes + bytes);
                savedBytes = checked(savedBytes + bytes);
            }
        }
        var required = EstimateStorageBytes(inputBytes, inputs.Edt is not null);
        var probe = await ssh.RunAsync($$"""
            # v8-ci-storage-probe
            set -eu
            docker_root=$({{docker}} info --format {{Quote("{{.DockerRootDir}}")}})
            test -n "$docker_root"
            storage={{Quote(root)}}
            while ! test -e "$storage"; do storage=$(dirname -- "$storage"); done
            for directory in "$storage" "$docker_root" /var/lib/containerd; do
              test -d "$directory" || continue
              available=$(LC_ALL=C df -B1 --output=avail -- "$directory" | tail -n 1)
              printf '%s\t%s\n' "$directory" "$available"
            done
            """, ct);
        if (probe.ExitCode != 0) throw new IOException("Не удалось проверить свободное место на сервере перед сборкой.");
        var count = 0;
        foreach (var line in probe.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('\t');
            if (fields.Length != 2 || !long.TryParse(fields[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var available) || available < 0)
                throw new IOException("Сервер вернул некорректные данные о свободном месте.");
            count++;
            if (available < required)
                throw new IOException($"Недостаточно места на сервере: {fields[0]} — свободно {available / (double)(1L << 30):F1} ГиБ, " +
                    $"для сборки ориентировочно нужно {required / (double)(1L << 30):F1} ГиБ. " +
                    (savedBytes>0?$"Сохранённые дистрибутивы найдены ({savedBytes / (double)(1L << 30):F1} ГиБ), повторная передача этих файлов с ПК не требуется. ":"")+
                    "Оценка включает копии в контексте сборки, распаковку и новые слои Docker. Увеличьте диск или освободите место и повторите сборку.");
        }
        if (count < 2) throw new IOException("Не удалось проверить хранилище файлов и Docker на сервере.");
    }

    // Include uploaded inputs, BuildKit context, unpacked distributions, layers and image export.
    internal static long EstimateStorageBytes(long inputBytes, bool edt) =>
        Math.Max((edt ? 40L : 20L) << 30, checked(inputBytes * 5 + (10L << 30)));
}
