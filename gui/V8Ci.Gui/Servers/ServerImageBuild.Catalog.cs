using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    private static RemoteImageInputs CatalogEntry(RemoteImageInputs inputs)=>inputs with
    {
        Base=new(""),BaseLogin="",BaseName=null,ProjectName=null,TargetRepository=null,
        Platform=inputs.Platform with{LocalPath=""},Edt=inputs.Edt is {} edt?edt with{LocalPath=""}:null,
        RunnerLocalPath=null,ImageFilesDirectory="",ServerWithoutInternet=false
    };

    private static string CatalogPublication(RemoteImageInputs inputs)
    {
        var data=JsonSerializer.SerializeToUtf8Bytes(CatalogEntry(inputs));
        var directory="/srv/v8-ci/inputs/software/.catalog";
        var path=directory+"/"+Convert.ToHexStringLower(SHA256.HashData(data))+".json";
        return $$"""
            test "$(realpath -m -- {{Quote(directory)}})" = {{Quote(directory)}} &&
            mkdir -p -- {{Quote(directory)}} && test ! -L {{Quote(directory)}} &&
            test ! -L {{Quote(path)}} &&
            catalog_tmp=$(mktemp -- {{Quote(directory+"/.publish-XXXXXXXX")}}) &&
            printf '%s' {{Quote(Convert.ToBase64String(data))}} | base64 -d > "$catalog_tmp" &&
            chmod 600 "$catalog_tmp" && mv -fT -- "$catalog_tmp" {{Quote(path)}}
            """;
    }

    internal async Task PublishSoftwareCatalogAsync(RemoteImageInputs inputs,CancellationToken ct)
    {
        var components=new[]{inputs.Platform,inputs.Edt,
            inputs.RunnerServerPath is {} runner?new RemoteImageInput("",runner){StorageScope=inputs.RunnerStorageScope,ContentSha256=inputs.RunnerSha256}:null}
            .OfType<RemoteImageInput>().Where(input=>input.StorageScope==SoftwareStorageScope&&input.ContentSha256 is not null&&input.ExistingServerPath is not null).ToArray();
        if(components.Length==0)return;
        var checks=components.Select(input=>StoredInputCheck(input,input.ExistingServerPath!));
        inputs=inputs with{Platform=components.Contains(inputs.Platform)?inputs.Platform:new(""),
            Edt=inputs.Edt is {} edt&&components.Contains(edt)?edt:null,
            RunnerServerPath=components.Any(input=>input.ExistingServerPath==inputs.RunnerServerPath)?inputs.RunnerServerPath:null};
        var result=await ssh.RunAsync("set -eu\nexec 7>>/srv/v8-ci/.input-store.lock; flock -x 7\n"+
            string.Join("\n",checks)+"\n"+CatalogPublication(inputs),ct,timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode!=0)throw new IOException("Не удалось сохранить каталог серверных компонентов.");
    }

    internal async Task<IReadOnlyList<RemoteImageInputs>> ReadSoftwareCatalogAsync(CancellationToken ct)
    {
        var script="""
            import hashlib,json,os,pathlib,re,stat
            root=pathlib.Path('/srv/v8-ci/inputs/software')
            def safe(p):
                try:
                    s=p.lstat()
                    return p.resolve()==p and s.st_uid==os.geteuid() and stat.S_ISREG(s.st_mode)
                except FileNotFoundError:return False
            def source(value):
                if not value or not value.get('ExistingServerPath'):return False
                p=pathlib.Path(value['ExistingServerPath'])
                sha=value.get('ContentSha256')
                if value.get('StorageScope')!='v8-ci-software-v1' or not sha or not re.fullmatch('[0-9a-f]{64}',sha):return False
                if not str(p).startswith(str(root)+'/') or p.parent.name!=sha or not safe(p):return False
                # Publication validates payload hashes; staging checks them again before use.
                return True
            result=[]
            marker=root/'.v8-ci-owner'
            if safe(marker) and marker.read_text().strip()=='v8-ci-software-v1':
                for p in sorted((root/'.catalog').glob('*.json')):
                    if not safe(p) or p.stat().st_size>65536:continue
                    try:
                        data=p.read_bytes()
                        if p.stem!=hashlib.sha256(data).hexdigest():continue
                        entry=json.loads(data)
                        runner=entry.get('RunnerServerPath')
                        platform=source(entry.get('Platform'))
                        edt=source(entry.get('Edt'))
                        valid_runner=runner and entry.get('RunnerRepository') and entry.get('RunnerCommit') and entry.get('RunnerVersion') and source({'ExistingServerPath':runner,'StorageScope':entry.get('RunnerStorageScope'),'ContentSha256':entry.get('RunnerSha256')})
                        if not platform:entry['Platform']={'LocalPath':''}
                        if not edt:entry['Edt']=None
                        if not valid_runner:entry['RunnerServerPath']=None
                        if platform or edt or valid_runner:result.append(entry)
                    except (ValueError,KeyError,TypeError,OSError):continue
            print(json.dumps(result))
            """;
        var result=await ssh.RunAsync("set -eu\nmkdir -p /srv/v8-ci; test ! -L /srv/v8-ci/.input-store.lock\nexec 7>>/srv/v8-ci/.input-store.lock; flock -s 7\npython3 - <<'V8CI_CATALOG'\n"+script+"\nV8CI_CATALOG",ct,timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode!=0)throw new IOException("Не удалось прочитать каталог серверных компонентов.");
        return JsonSerializer.Deserialize<RemoteImageInputs[]>(result.Output)??[];
    }
}
