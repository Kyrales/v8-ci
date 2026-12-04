using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    private static string DistributionMountCheck(IEnumerable<string> paths)=>"python3 - "+string.Join(" ",paths.Select(Quote))+" <<'V8CI_INPUT_MOUNTS'\n"+"""
        import re,sys
        def decode(value):return re.sub(r'\\([0-7]{3})',lambda m:chr(int(m[1],8)),value)
        mounts=[decode(row.split()[4]) for row in open('/proc/self/mountinfo')]
        for target in sys.argv[1:]:
            if any((mount=='/srv/v8-ci/inputs' or mount.startswith('/srv/v8-ci/inputs/')) and (target==mount or target.startswith(mount+'/')) for mount in mounts):sys.exit(75)
        """+"\nV8CI_INPUT_MOUNTS\n";
    internal async Task<HashSet<string>> RemoveSharedSoftwareAsync(string reference,string imageId,CancellationToken ct)
    {
        ComponentImageRecipe.ValidateReference(reference);
        if(!Hash.IsMatch(imageId))throw new IOException("Не подтверждён ID итогового образа.");
        var idle=DockerRecipeTemplate.Render("remote-distribution-idle.py",new Dictionary<string,string>(),false);
        var script=ManifestPython+"\n"+"""
            removed=[]
            mounts=[re.sub(r'\\([0-7]{3})',lambda m:chr(int(m[1],8)),row.split()[4]) for row in open('/proc/self/mountinfo')]
            def mounted(p):
                return any((m=='/srv/v8-ci/inputs' or m.startswith('/srv/v8-ci/inputs/')) and (str(p)==m or str(p).startswith(m+'/')) for m in mounts)
            if managed() and not os.path.ismount(root):
                value=load_manifest();files=value['Files'];candidates={};protected=pending_paths(value)
                for rel,meta in files.items():
                    if not isinstance(meta,dict):continue
                    p=root/rel
                    if relative(meta.get('Component'),p)==rel:candidates[p]=meta.get('Sha256')
                for _,entry in legacy_records():
                    for component,p,sha,_ in sources(entry):
                        if legacy_source(component,p,sha):candidates.setdefault(p,sha)
                for component,name in [('platform','platform.run'),('edt','edt.tar.gz'),('v8-runner','v8-runner')]:
                    for p in (root/component).glob('*/*/'+name):
                        if re.fullmatch('[0-9a-f]{64}',p.parent.name):candidates.setdefault(p,p.parent.name)
                for p,sha in candidates.items():
                    if str(p) in protected or mounted(p) or not verified(p,sha):continue
                    p.unlink();removed.append(str(p))
                    files.pop(str(p.relative_to(root)),None)
                    parent=p.parent
                    while parent!=root:
                        if not owned(parent,stat.S_ISDIR) or mounted(parent):break
                        try:parent.rmdir()
                        except OSError:break
                        parent=parent.parent
                write_manifest(value)
                for record,entry in legacy_records():
                    paths=[str(p) for _,p,_,_ in sources(entry)]
                    if paths and all(p in removed for p in paths):record.unlink()
                catalog=root/'.catalog'
                if owned(catalog,stat.S_ISDIR):
                    try:catalog.rmdir()
                    except OSError:pass
            print(json.dumps(removed))
            """;
        var result=await ssh.RunAsync(LinuxText($$"""
            # v8-ci-shared-distribution-sweep
            set -eu
            test ! -L /srv/v8-ci/locks/inputs.lock
            exec 7>>/srv/v8-ci/locks/inputs.lock; flock -x 7
            test ! -L /srv/v8-ci/locks/software-manifest.lock
            exec 8>>/srv/v8-ci/locks/software-manifest.lock; flock -x 8
            python3 - /srv/v8-ci/ci-image-builds <<'V8CI_IDLE'
            {{idle}}
            V8CI_IDLE
            test "$({{docker}} image inspect --format '{{"{{.Id}}"}}' -- {{Quote(reference)}})" = {{Quote(imageId)}}
            python3 - <<'V8CI_SHARED_SWEEP'
            {{script}}
            V8CI_SHARED_SWEEP
            """),ct,timeout:TimeSpan.FromMinutes(30));
        if(result.ExitCode==75)return [];
        if(result.ExitCode!=0)throw new IOException("Не удалось очистить общие дистрибутивы сервера.");
        return JsonSerializer.Deserialize<HashSet<string>>(result.Output)??[];
    }
}
