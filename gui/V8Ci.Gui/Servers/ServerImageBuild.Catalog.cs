using System.IO;
using System.Text.Json;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    // Shared by catalog publication, migration and cleanup; callers hold the input lock first.
    private const string ManifestPython="""
        import hashlib,json,os,pathlib,re,stat,tempfile
        root=pathlib.Path('/srv/v8-ci/inputs/software')
        scope='v8-ci-software-v1'
        manifest_path=root/'.manifest.json'
        def owned(p,kind=stat.S_ISREG):
            try:
                s=p.lstat()
                return p.resolve()==p and s.st_uid==os.geteuid() and kind(s.st_mode)
            except FileNotFoundError:return False
        def managed():
            marker=root/'.v8-ci-owner'
            return owned(root,stat.S_ISDIR) and owned(marker) and marker.read_text().strip()==scope
        digests={}
        def digest(p):
            info=p.stat();key=(info.st_dev,info.st_ino,info.st_size,info.st_mtime_ns,info.st_ctime_ns)
            if key not in digests:
                with p.open('rb') as f:
                    checksum=hashlib.sha256()
                    for block in iter(lambda:f.read(1024*1024),b''):
                        checksum.update(block)
                    digests[key]=checksum.hexdigest()
            return digests[key]
        def verified(p,sha):
            return isinstance(sha,str) and re.fullmatch('[0-9a-f]{64}',sha) and owned(p) and digest(p)==sha
        def relative(component,p):
            try:parts=p.relative_to(root).parts
            except ValueError:return None
            name={'platform':'platform.run','edt':'edt.tar.gz','v8-runner':'v8-runner'}.get(component)
            if component=='v8-runner':return 'v8-runner/v8-runner' if parts==('v8-runner','v8-runner') else None
            if len(parts)==3 and parts[0]==component and parts[2]==name and re.fullmatch(r'[\w.-]+',parts[1]) and parts[1] not in ('.','..'):return '/'.join(parts)
            return None
        def load_manifest():
            if not manifest_path.exists() and not manifest_path.is_symlink():return {'Version':1,'Files':{}}
            if not owned(manifest_path) or manifest_path.stat().st_size>16*1024*1024:raise ValueError('Unsafe software manifest')
            value=json.loads(manifest_path.read_bytes())
            if not isinstance(value,dict) or value.get('Version')!=1 or not isinstance(value.get('Files'),dict):raise ValueError('Invalid software manifest')
            return value
        def atomic_json(path,value):
            if path.exists() or path.is_symlink():
                if not owned(path):raise ValueError('Unsafe software metadata')
            if not owned(path.parent,stat.S_ISDIR):raise ValueError('Unsafe metadata directory')
            fd,tmp=tempfile.mkstemp(prefix='.manifest-',dir=path.parent)
            try:
                with os.fdopen(fd,'w') as f:
                    json.dump(value,f,ensure_ascii=False,sort_keys=True);f.flush();os.fsync(f.fileno())
                os.replace(tmp,path)
                fd=os.open(path.parent,os.O_RDONLY)
                try:os.fsync(fd)
                finally:os.close(fd)
            finally:
                if os.path.exists(tmp):os.unlink(tmp)
        def write_manifest(value):
            if not managed():raise ValueError('Unowned software storage')
            atomic_json(manifest_path,value)
        def sources(entry):
            for component,key,version in [('platform','Platform','PlatformVersion'),('edt','Edt','EdtVersion')]:
                value=entry.get(key)
                if isinstance(value,dict) and value.get('StorageScope')==scope and value.get('ExistingServerPath'):
                    yield component,pathlib.Path(value['ExistingServerPath']),value.get('ContentSha256'),entry.get(version,'')
            if entry.get('RunnerStorageScope')==scope and entry.get('RunnerServerPath'):
                yield 'v8-runner',pathlib.Path(entry['RunnerServerPath']),entry.get('RunnerSha256'),entry.get('RunnerVersion','')
        def metadata(component,p,sha,version,entry):
            value={'Component':component,'Version':version,'Sha256':sha,'Bytes':p.stat().st_size}
            if component=='v8-runner':
                value.update(Repository=entry.get('RunnerRepository',''),Revision=entry.get('RunnerRevision',''),Commit=entry.get('RunnerCommit'))
            return value
        def publish(entry,rollback=False):
            if not managed():raise ValueError('Unowned software storage')
            value=load_manifest();changes={}
            for component,p,sha,version in sources(entry):
                rel=relative(component,p)
                if not rel or not verified(p,sha):raise ValueError('Unverified software publication: '+str(p))
                changes[rel]=metadata(component,p,sha,version,entry)
            if rollback:
                atomic_json(pathlib.Path.cwd()/'context/inputs/.manifest-before.json',
                    {'Before':{rel:value['Files'].get(rel) for rel in changes},'Published':changes})
            value['Files'].update(changes)
            write_manifest(value)
        def rollback_publication():
            snapshot=pathlib.Path.cwd()/'context/inputs/.manifest-before.json'
            if not snapshot.exists() and not snapshot.is_symlink():return
            if not owned(snapshot) or snapshot.stat().st_size>16*1024*1024:raise ValueError('Unsafe manifest rollback snapshot')
            saved=json.loads(snapshot.read_bytes());value=load_manifest()
            for rel,published in saved['Published'].items():
                if value['Files'].get(rel)!=published:continue
                previous=saved['Before'][rel]
                if previous is None:value['Files'].pop(rel,None)
                else:value['Files'][rel]=previous
            write_manifest(value)
            snapshot.unlink()
        def legacy_records():
            catalog=root/'.catalog'
            if not owned(catalog,stat.S_ISDIR):return
            for p in sorted(catalog.glob('*.json')):
                if not owned(p) or p.stat().st_size>65536:continue
                try:
                    data=p.read_bytes()
                    if p.name!='v8-runner.json' and p.stem!=hashlib.sha256(data).hexdigest():continue
                    entry=json.loads(data)
                    if isinstance(entry,dict):yield p,entry
                except (ValueError,TypeError,OSError):continue
        def pending_paths(value):
            protected=set()
            def collect(saved):
                entries=saved if isinstance(saved,list) else saved['Migrations']
                confirmed=[] if isinstance(saved,list) else saved['Confirmed']
                if not isinstance(entries,list) or not isinstance(confirmed,list):raise ValueError('Invalid migration receipt')
                for item in entries:
                    source,target=item['Source'],item['Destination']
                    if not isinstance(source,str) or not isinstance(target,str):raise ValueError('Invalid migration paths')
                    if source not in confirmed:protected.update((source,target))
            transactions=value.get('Migrations',{})
            if not isinstance(transactions,dict):raise ValueError('Invalid migration transactions')
            for saved in transactions.values():collect(saved)
            for receipt in root.glob('.migration*.json'):
                if receipt.name!='.migration.json' and not re.fullmatch(r'\.migration-[0-9a-f]{64}\.json',receipt.name):continue
                if not owned(receipt) or receipt.stat().st_size>16*1024*1024:raise ValueError('Unsafe migration receipt')
                collect(json.loads(receipt.read_bytes()))
            return protected
        def legacy_source(component,p,sha):
            try:parts=p.relative_to(root).parts
            except ValueError:return False
            return (relative(component,p) is not None or len(parts)==4 and parts[0]==component and parts[2]==sha and parts[3]=={'platform':'platform.run','edt':'edt.tar.gz','v8-runner':'v8-runner'}[component]) and verified(p,sha)
        def entry_from(component,p,sha,version,meta):
            value={'Platform':{'LocalPath':''}}
            if component in ('platform','edt'):
                key='Platform' if component=='platform' else 'Edt'
                value[key]={'LocalPath':'','ExistingServerPath':str(p),'StorageScope':scope,'ContentSha256':sha};value[key+'Version']=version
            else:
                value.update(RunnerServerPath=str(p),RunnerStorageScope=scope,RunnerSha256=sha,RunnerVersion=version,
                    RunnerRepository=meta.get('Repository',''),RunnerRevision=meta.get('Revision',''),RunnerCommit=meta.get('Commit'))
            return value
        def read_entries():
            if not managed():return []
            value=load_manifest();result=[];seen=set()
            for rel,meta in value['Files'].items():
                if not isinstance(meta,dict):continue
                component=meta.get('Component');p=root/rel;sha=meta.get('Sha256')
                if relative(component,p)!=rel or not verified(p,sha) or p.stat().st_size!=meta.get('Bytes'):continue
                result.append(entry_from(component,p,sha,meta.get('Version',''),meta));seen.add((str(p),sha))
            for _,entry in legacy_records():
                for component,p,sha,version in sources(entry):
                    if (str(p),sha) in seen or not legacy_source(component,p,sha):continue
                    if component=='v8-runner' and p!=root/'v8-runner/v8-runner' and owned(root/'v8-runner/v8-runner'):continue
                    meta=metadata(component,p,sha,version,entry)
                    result.append(entry_from(component,p,sha,version,meta));seen.add((str(p),sha))
            return result
        def consolidate():
            if not managed():return
            value=load_manifest();removable=[];protected=pending_paths(value)
            for record,entry in legacy_records():
                complete=True;found=False
                for component,p,sha,version in sources(entry):
                    found=True
                    if relative(component,p):target=p
                    else:
                        try:parts=p.relative_to(root).parts
                        except ValueError:complete=False;continue
                        if len(parts)!=4 or parts[0]!=component or parts[2]!=sha:complete=False;continue
                        target=root/component/parts[1]/parts[3] if component!='v8-runner' else root/'v8-runner/v8-runner'
                    rel=relative(component,target)
                    if not rel:complete=False;continue
                    if not verified(target,sha):
                        current=value['Files'].get(rel)
                        # Discard stale metadata only when its old payload no longer exists and the replacement is verified.
                        if not legacy_source(component,p,sha) and isinstance(current,dict) and verified(target,current.get('Sha256')):continue
                        complete=False;continue
                    # The verified current manifest wins over historical runner/source metadata.
                    current=value['Files'].get(rel)
                    if not isinstance(current,dict) or not verified(target,current.get('Sha256')):
                        value['Files'][rel]=metadata(component,target,sha,version,entry)
                if found and complete and not any(str(p) in protected for _,p,_,_ in sources(entry)):removable.append(record)
            write_manifest(value)
            for record in removable:record.unlink()
            catalog=root/'.catalog'
            if owned(catalog,stat.S_ISDIR):
                try:catalog.rmdir()
                except OSError:pass
        """;

    private static string ManifestCommand(string action)=>
        "test ! -L /srv/v8-ci/locks/software-manifest.lock\n( flock -x 8\npython3 - <<'V8CI_MANIFEST'\n"+
        ManifestPython+"\n"+action+"\nV8CI_MANIFEST\n) 8>>/srv/v8-ci/locks/software-manifest.lock\n";

    private static string CatalogPublication(RemoteImageInputs inputs,bool rollback=false)=>ManifestCommand(
        "import base64\npublish(json.loads(base64.b64decode("+Quote(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            inputs with { RunnerFilePath = null, RunnerLocalPath = null })))+")), "+(rollback?"True":"False")+")");

    internal async Task PublishSoftwareCatalogAsync(RemoteImageInputs inputs,CancellationToken ct)
    {
        await EnsureStorageLocksAsync(ct);
        bool Current(RemoteImageInput? input,string component,string version)=>input is
            {StorageScope:SoftwareStorageScope,ExistingServerPath:{} path,ContentSha256:{} sha}&&
            System.Text.RegularExpressions.Regex.IsMatch(sha,@"\A[0-9a-f]{64}\z")&&path==SharedSoftwarePath(component,version,sha);
        inputs=inputs with
        {
            Platform=Current(inputs.Platform,"platform",inputs.PlatformVersion)?inputs.Platform:new(""),
            Edt=Current(inputs.Edt,"edt",inputs.EdtVersion)?inputs.Edt:null,
            RunnerServerPath=inputs.RunnerStorageScope==SoftwareStorageScope&&inputs.RunnerServerPath==SharedRunnerPath&&
                inputs.RunnerSha256 is {} runnerSha&&System.Text.RegularExpressions.Regex.IsMatch(runnerSha,@"\A[0-9a-f]{64}\z")?inputs.RunnerServerPath:null
        };
        if(inputs.Platform.ExistingServerPath is null&&inputs.Edt is null&&inputs.RunnerServerPath is null)return;
        var result=await ssh.RunAsync("set -eu\ntest ! -L /srv/v8-ci/locks/inputs.lock\nexec 7>>/srv/v8-ci/locks/inputs.lock; flock -x 7\n"+
            CatalogPublication(inputs),ct,timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode!=0)throw new IOException("Не удалось сохранить манифест серверных компонентов.");
    }

    internal async Task ConsolidateLegacyCatalogAsync(CancellationToken ct)
    {
        await EnsureStorageLocksAsync(ct);
        var result=await ssh.RunAsync("set -eu\ntest ! -L /srv/v8-ci/locks/inputs.lock\nexec 7>>/srv/v8-ci/locks/inputs.lock; flock -x 7\n"+
            ManifestCommand("consolidate()"),ct,timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode!=0)throw new IOException("Не удалось обновить манифест серверных компонентов.");
    }

    internal async Task<IReadOnlyList<RemoteImageInputs>> ReadSoftwareCatalogAsync(CancellationToken ct)
    {
        await EnsureStorageLocksAsync(ct);
        var result=await ssh.RunAsync("set -eu\nmkdir -p /srv/v8-ci; test ! -L /srv/v8-ci/locks/inputs.lock\nexec 7>>/srv/v8-ci/locks/inputs.lock; flock -s 7\n"+
            ManifestCommand("print(json.dumps(read_entries()))"),ct,timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode!=0)throw new IOException("Не удалось прочитать манифест серверных компонентов.");
        return JsonSerializer.Deserialize<RemoteImageInputs[]>(result.Output)??[];
    }
}
