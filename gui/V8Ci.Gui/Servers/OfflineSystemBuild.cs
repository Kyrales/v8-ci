using System.IO;
using System.Text.RegularExpressions;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal sealed class OfflineSystemBuild
{
    internal string Revision {get;}
    internal string BaseReference {get;}
    internal string SystemReference=>"local/v8-ci-offline-system:"+Revision;
    private readonly string manifest;
    private readonly string layers;
    private const string Images="/srv/v8-ci/offline-cache/images";
    private const string BaseIdentity="{{.Id}} {{.Architecture}} {{.Os}} {{range $index, $layer := .RootFS.Layers}}{{if $index}} {{end}}{{$layer}}{{end}}";
    private const string SystemIdentity="{{.Id}} {{.Architecture}} {{.Os}} {{index .Config.Labels \"v8-ci.offline-recipe\"}}";
    private const string EngineIdentity="{{.ID}}";
    internal OfflineSystemBuild(string revision,string baseReference,string sourceManifest,IReadOnlyList<string> baseLayers,bool installedSystemOnly=false)
    {
        if(!Regex.IsMatch(revision,@"\A[0-9a-f]{64}\z")||!Regex.IsMatch(sourceManifest,@"\Asha256:[0-9a-f]{64}\z")||
            !Regex.IsMatch(baseReference,@"\Alocal/v8-ci-offline-astra:[0-9a-f]{12}\z")||baseLayers.Count==0&&!installedSystemOnly||
            baseLayers.Any(layer=>!Regex.IsMatch(layer,@"\Asha256:[0-9a-f]{64}\z")))throw new IOException("Неверная идентичность автономного системного образа.");
        Revision=revision;BaseReference=baseReference;manifest=sourceManifest;layers=string.Join(' ',baseLayers);
    }

    private string Functions()=>$$"""
        offline_images_root={{Quote(Images)}}
        offline_engine=$(docker_cmd info --format {{Quote(EngineIdentity)}})
        test -n "$offline_engine"
        offline_engine_key=$(printf '%s' "$offline_engine" | sha256sum | cut -d' ' -f1)
        offline_images="$offline_images_root/$offline_engine_key"
        offline_receipt() {
          local path=$1
          test "$(realpath -e -- "$offline_images")" = "$offline_images" && test -O "$offline_images" || return 1
          test -f "$path" && test ! -L "$path" && test -O "$path" || return 1
          test "$(realpath -e -- "$path")" = "$path" || return 1
          test "$(stat -c %s -- "$path")" -le 100 || return 1
          IFS= read -r saved < "$path" || return 1
          [[ $saved =~ ^sha256:[0-9a-f]{64}$ ]] || return 1
        }
        offline_system_ready() {
          local saved actual
          offline_receipt "$offline_images/system-{{Revision}}.image" || return 1
          actual=$(docker_cmd image inspect --format {{Quote(SystemIdentity)}} "$saved" 2>/dev/null) || return 1
          [[ $actual == "$saved amd64 linux {{Revision}}" ]] || return 1
          system_image=$saved
        }
        offline_astra_ready() {
          local saved actual
          {{(layers.Length==0?"return 1":"true")}}
          offline_receipt "$offline_images/base-{{manifest[7..]}}.image" || return 1
          actual=$(docker_cmd image inspect --format {{Quote(BaseIdentity)}} "$saved" 2>/dev/null) || return 1
          [[ $actual == "$saved amd64 linux {{layers}}" ]] || return 1
          astra_image=$saved
        }
        """;

    internal string ProbeScript(string docker,bool baseOnly)=>
        "set -eu\ndocker_cmd() { "+docker+" \"$@\"; }\n"+Functions()+"\nif "+(baseOnly?"offline_astra_ready":"offline_system_ready")+
        "; then printf '%s\\n' \"$"+(baseOnly?"astra_image":"system_image")+"\"; else exit 44; fi\n";

    internal string WorkerScript(string checksum)
    {
        if(checksum!="-"&&!Regex.IsMatch(checksum,@"\A[0-9a-f]{64}\z"))throw new IOException("Неверная контрольная сумма системного набора.");
        return Functions()+"\n"+$$"""
            prepare_offline_system() {
              stage=system; state running
              test "$(realpath -m -- "$offline_images_root")" = "$offline_images_root"
              if ! test -d "$offline_images_root"; then mkdir -m 700 -- "$offline_images_root" || test -d "$offline_images_root"; fi
              test "$(realpath -e -- "$offline_images_root")" = "$offline_images_root" && test -O "$offline_images_root"
              test "$(realpath -m -- "$offline_images")" = "$offline_images"
              if ! test -d "$offline_images"; then mkdir -m 700 -- "$offline_images" || test -d "$offline_images"; fi
              { test "$(realpath -e -- "$offline_images")" = "$offline_images" && test -O "$offline_images" && test -w "$offline_images" && test -x "$offline_images"; } ||
                { printf '%s: нужен обычный каталог SSH-пользователя с правами записи и входа\n' "$offline_images" >&2; return 45; }
              if test -e "$offline_images/.system.lock" || test -L "$offline_images/.system.lock"; then
                { test ! -L "$offline_images/.system.lock" && test -f "$offline_images/.system.lock" && test -O "$offline_images/.system.lock" &&
                  test -r "$offline_images/.system.lock" && test -w "$offline_images/.system.lock"; } ||
                  { printf '%s: нужен обычный lock-файл SSH-пользователя с правами чтения и записи\n' "$offline_images/.system.lock" >&2; return 45; }
              fi
              exec 6>>"$offline_images/.system.lock"
              flock 6
              if offline_system_ready; then
                printf '%s\n' 'Системный образ готов, без изменений'
              else
                test -f system/.checksums || { printf '%s\n' 'Системный образ больше недоступен. Повторите подготовку сборки.' >&2; return 45; }
                test "$(sha256sum system/.checksums | cut -d' ' -f1)" = {{Quote(checksum)}}
                (cd system; sha256sum -c .checksums)
                if ! offline_astra_ready; then
                  stage=import; state running
                  test -s system/01_AstraLinux/base-image.tar
                  docker_cmd load --input system/01_AstraLinux/base-image.tar
                  actual=$(docker_cmd image inspect --format {{Quote(BaseIdentity)}} {{Quote(BaseReference)}})
                  astra_image=${actual%% *}
                  [[ $astra_image =~ ^sha256:[0-9a-f]{64}$ && $actual == "$astra_image amd64 linux {{layers}}" ]]
                  receipt=$(mktemp "$offline_images/.base.XXXXXXXXXX")
                  printf '%s\n' "$astra_image" > "$receipt"
                  mv -fT -- "$receipt" "$offline_images/base-{{manifest[7..]}}.image"
                fi
                stage=system; state running
                docker_cmd tag "$astra_image" {{Quote(BaseReference)}}
                docker_cmd build --platform linux/amd64 --pull=false --network=none --file system/Dockerfile --tag {{Quote(SystemReference)}} system
                actual=$(docker_cmd image inspect --format {{Quote(SystemIdentity)}} {{Quote(SystemReference)}})
                system_image=${actual%% *}
                [[ $system_image =~ ^sha256:[0-9a-f]{64}$ && $actual == "$system_image amd64 linux {{Revision}}" ]]
                receipt=$(mktemp "$offline_images/.system.XXXXXXXXXX")
                printf '%s\n' "$system_image" > "$receipt"
                mv -fT -- "$receipt" "$offline_images/system-{{Revision}}.image"
              fi
              system_image_id=$system_image
              system_image={{Quote(SystemReference+"-use-")}}"$id"
              docker_cmd tag "$system_image_id" "$system_image"
              flock -u 6
              exec 6>&-
            }
            prepare_offline_system
            """+"\n";
    }
}
