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
        var script="""
            import hashlib,json,os,pathlib,re,stat
            root=pathlib.Path('/srv/v8-ci/inputs/software')
            def owned(p,kind):
                try:
                    s=p.lstat()
                    return p.resolve()==p and s.st_uid==os.geteuid() and kind(s.st_mode)
                except FileNotFoundError:return False
            removed=[]
            mounts=[re.sub(r'\\([0-7]{3})',lambda m:chr(int(m[1],8)),row.split()[4]) for row in open('/proc/self/mountinfo')]
            def mounted(p):
                return any((m=='/srv/v8-ci/inputs' or m.startswith('/srv/v8-ci/inputs/')) and (str(p)==m or str(p).startswith(m+'/')) for m in mounts)
            marker=root/'.v8-ci-owner'
            if owned(root,stat.S_ISDIR) and not os.path.ismount(root) and owned(marker,stat.S_ISREG) and marker.read_text().strip()=='v8-ci-software-v1':
                for component,name in [('platform','platform.run'),('edt','edt.tar.gz'),('v8-runner','v8-runner')]:
                    candidates=list((root/component).glob('*/*/'+name))
                    if component=='v8-runner':candidates.append(root/component/name)
                    for p in candidates:
                        flat=p==root/'v8-runner/v8-runner'
                        if (not flat and not re.fullmatch('[0-9a-f]{64}',p.parent.name)) or not owned(p,stat.S_ISREG):continue
                        if mounted(p):continue
                        with p.open('rb') as f:sha=hashlib.file_digest(f,'sha256').hexdigest()
                        if not flat and sha!=p.parent.name:continue
                        p.unlink();removed.append(str(p))
            print(json.dumps(removed))
            """;
        var result=await ssh.RunAsync(LinuxText($$"""
            # v8-ci-shared-distribution-sweep
            set -eu
            test ! -L /srv/v8-ci/.input-store.lock
            exec 7>>/srv/v8-ci/.input-store.lock; flock -x 7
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
