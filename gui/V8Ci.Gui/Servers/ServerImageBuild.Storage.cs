using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed record ServerStorageBudget(long RequiredBytes,bool RepeatedBuild);

public sealed partial class ServerImageBuild
{
    public async Task<ServerStorageBudget> EnsureStorageAsync(RemoteImageInputs inputs, CancellationToken ct,long? preparedBytes=null)
    {
        var plan = Preview(Guid.NewGuid(), inputs);
        if(preparedBytes<0)throw new ArgumentOutOfRangeException(nameof(preparedBytes));
        var systemBytes=preparedBytes??(inputs.ServerWithoutInternet?OfflineImageBundle.Catalog().Components.Values.SelectMany(files=>files).Sum(file=>file.Bytes):0);
        long inputBytes = 0;
        long seedBytes = 0;
        long savedBytes = 0;
        foreach (var (input, name, destination) in Files(inputs, plan))
        {
            if (input.ExistingServerPath is null)
            {
                ValidateLocalFile(input.LocalPath, name);
                var bytes=new FileInfo(input.LocalPath).Length;
                inputBytes = checked(inputBytes + bytes);
                if(input==inputs.Base)seedBytes=bytes;
            }
            else
            {
                var source=input.ExistingServerPath;
                var size = await ssh.RunAsync($"{StoredInputCheck(input,source,input==inputs.Base)} && stat -c %s -- {Quote(source)}", ct);
                if (size.ExitCode != 0 || !long.TryParse(size.Output.Trim(), out var bytes) || bytes <= 0)
                    throw new IOException("Не удалось определить размер сохранённого файла: " + source);
                inputBytes = checked(inputBytes + bytes);
                savedBytes = checked(savedBytes + bytes);
                if(input==inputs.Base)seedBytes=bytes;
            }
        }
        var installedBytes=await ReadInstalledImageSizeAsync(inputs,plan,ct);
        var repeated=installedBytes>0;
        var required=repeated?EstimateRepeatedStorageBytes(inputBytes,installedBytes,seedBytes,systemBytes)
            :EstimateStorageBytes(checked(inputBytes+systemBytes),inputs.Edt is not null);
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
                    $"для {(repeated?"повторной сборки":"полной сборки без подтверждённого готового образа")} ориентировочно нужно {required / (double)(1L << 30):F1} ГиБ. " +
                    (savedBytes>0?$"Сохранённые дистрибутивы найдены ({savedBytes / (double)(1L << 30):F1} ГиБ), повторная передача этих файлов с ПК не требуется. ":"")+
                    "Оценка включает копии в контексте сборки, распаковку и новые слои Docker. Увеличьте диск или освободите место и повторите сборку.");
        }
        if (count < 2) throw new IOException("Не удалось проверить хранилище файлов и Docker на сервере.");
        return new(required,repeated);
    }

    private async Task<long> ReadInstalledImageSizeAsync(RemoteImageInputs inputs,RemoteImageBuildPlan plan,CancellationToken ct)
    {
        if(inputs.Platform.ExistingServerPath is null||inputs.Edt is {ExistingServerPath:null})return 0;
        var repository=ProjectImages.Repository(plan.Reference);
        foreach(var reference in new[]{plan.Reference,profile.LastBuiltImage,profile.WorkingImage}.OfType<string>().Distinct())
        {
            if(ProjectImages.Repository(reference)!=repository)continue;
            try{ComponentImageRecipe.ValidateReference(reference);}catch(Exception error) when(error is ArgumentException or InvalidOperationException){continue;}
            const string format="{\"Id\":{{json .Id}},\"Size\":{{json .Size}},\"Os\":{{json .Os}},\"Architecture\":{{json .Architecture}},\"Labels\":{{if .Config}}{{json (index .Config \"Labels\")}}{{else}}null{{end}}}";
            var result=await ssh.RunAsync("# v8-ci-storage-image\n"+docker+" image inspect --format "+Quote(format)+" -- "+Quote(reference),ct,timeout:TimeSpan.FromSeconds(20));
            if(result.ExitCode!=0)continue;
            try
            {
                using var json=JsonDocument.Parse(result.Output);var image=json.RootElement;
                var labels=image.GetProperty("Labels");
                string? Label(string name)=>labels.ValueKind==JsonValueKind.Object&&labels.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
                if(image.GetProperty("Os").GetString()!="linux"||image.GetProperty("Architecture").GetString()!="amd64"||
                    !Regex.IsMatch(image.GetProperty("Id").GetString()??"",@"\Asha256:[a-f0-9]{64}\z")||
                    Label("onec.version")!=inputs.PlatformVersion||Label("v8-ci.runtime")!="embedded-musl"||
                    (inputs.Edt is null?!string.IsNullOrEmpty(Label("edt.version")):Label("edt.version")!=inputs.EdtVersion))continue;
                if(!image.GetProperty("Size").TryGetInt64(out var bytes)||bytes<=0||bytes>=long.MaxValue/8)continue;
                // Docker's containerd inspect Size can be packed-only; image-list Size includes unpacked usage.
                var listed=await ssh.RunAsync("# v8-ci-storage-image-list\n"+docker+" image ls --no-trunc --format '{{json .}}' -- "+Quote(reference),ct,timeout:TimeSpan.FromSeconds(20));
                if(listed.ExitCode!=0)continue;
                foreach(var line in listed.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                {
                    using var entry=JsonDocument.Parse(line);var row=entry.RootElement;
                    if(row.GetProperty("ID").GetString()!=image.GetProperty("Id").GetString())continue;
                    var size=Regex.Match(row.GetProperty("Size").GetString()??"",@"\A([0-9]+(?:\.[0-9]+)?)\s*(B|kB|MB|GB|TB)\z");
                    if(!size.Success||!decimal.TryParse(size.Groups[1].Value,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var amount))continue;
                    var scale=size.Groups[2].Value switch{"kB"=>1_000m,"MB"=>1_000_000m,"GB"=>1_000_000_000m,"TB"=>1_000_000_000_000m,_=>1m};
                    // Printed size is rounded; round up by one displayed increment.
                    var precision=size.Groups[1].Value.Split('.');var increment=precision.Length==1?1m:1m/(decimal)Math.Pow(10,precision[1].Length);
                    var rounded=(amount+increment)*scale;
                    if(amount>0&&rounded<long.MaxValue/8)return Math.Max(bytes,(long)decimal.Ceiling(rounded));
                }
            }
            catch(Exception error) when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException){}
        }
        return 0;
    }
    // Full context, full replacement image in unpacked/compressed forms, seed growth and reserve.
    // No credit for shared cache: old layers may be evicted before Docker reaches them.
    internal static long EstimateRepeatedStorageBytes(long inputBytes,long installedBytes,long seedBytes,long systemBytes)=>
        checked(inputBytes+installedBytes*2+seedBytes*5+systemBytes*5+(2L<<30));

    // Include uploaded inputs, BuildKit context, unpacked distributions, layers and image export.
    internal static long EstimateStorageBytes(long inputBytes, bool edt) =>
        Math.Max((edt ? 40L : 20L) << 30, checked(inputBytes * 5 + (10L << 30)));
}
