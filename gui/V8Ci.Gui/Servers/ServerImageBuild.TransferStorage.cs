using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal async Task<(long RequiredBytes,string Detail)> CheckTransferStorageAsync(long imageBytes,
        IReadOnlyList<ImageLayer>? layers,CancellationToken ct)
    {
        var required=checked(Math.Max(imageBytes*2,512L<<20));
        var archiveBytes=imageBytes;
        var detail=$"Приблизительная оценка без данных о слоях: {required/(double)(1L<<30):F1} ГиБ с запасом на импорт.";
        if(layers is not null)
        {
            try
            {
                var result=await ssh.RunAsync("bash -s",ct,LinuxText($$"""
                    # v8-ci-transfer-layer-inventory
                    set -euo pipefail
                    ids=$({{docker}} image ls -aq --no-trunc | sort -u)
                    if [[ -n $ids ]]; then
                      mapfile -t images <<< "$ids"
                      for ((offset=0;offset<${#images[@]};offset+=50)); do
                        {{docker}} image inspect --format {{Quote("{{json .RootFS.Layers}}")}} "${images[@]:offset:50}"
                      done
                    fi
                    """));
                if(result.ExitCode!=0)throw new IOException("Сведения о слоях недоступны.");
                var shared=0;
                foreach(var line in result.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                {
                    var existing=JsonSerializer.Deserialize<string[]>(line)??throw new IOException("Неверные сведения о слоях.");
                    var common=0;
                    // A matching diff ID after different parent layers does not prove its unpacked snapshot is reusable.
                    while(common<existing.Length&&common<layers.Count&&existing[common]==layers[common].DiffId)common++;
                    shared=Math.Max(shared,common);
                }
                var missing=layers.Skip(shared).Sum(layer=>layer.SizeBytes);
                archiveBytes=checked(layers.Sum(layer=>layer.SizeBytes)+(512L<<20));
                // docker load may stage the full archive before deduplicating layers; never discount that temporary copy.
                required=checked(archiveBytes+missing);
                detail=$"Недостающие слои: {missing/(double)(1L<<30):F2} ГиБ; уже есть {shared} из {layers.Count}. Временный импорт полного архива с запасом: {archiveBytes/(double)(1L<<30):F2} ГиБ; всего: {required/(double)(1L<<30):F1} ГиБ.";
            }
            catch(Exception error) when(error is IOException or JsonException or TimeoutException or Renci.SshNet.Common.SshException)
            { /* Keep the explicitly approximate full-image estimate when inventory is unavailable. */ }
        }
        await RequireComponentStorageAsync(required,ct,includeStateStorage:false,component:"CI-образа",estimateDetail:detail,temporaryBytes:archiveBytes);
        return(required,detail);
    }
}
