using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YamlDotNet.RepresentationModel;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed record ServerAutoCleanStatus(string Unit, bool Enabled, bool Active, string Retention, string Calendar, string Next)
{
    public string RetentionDaysDisplay => Retention.EndsWith('h') &&
        int.TryParse(Retention[..^1],out var hours) && hours > 0 && hours % 24 == 0
        ? (hours / 24).ToString(System.Globalization.CultureInfo.InvariantCulture) : Retention;
    public string Description => Enabled && Active
        ? $"Автоочистка настроена. Срок хранения: {RetentionDaysDisplay} дн. Следующий запуск: {Next}."
        : "Автоочистка найдена, но её работу не удалось подтвердить. Проверьте расписание на сервере.";
}

public sealed class ServerAutoClean
{
    private readonly IServerSsh ssh;
    private readonly ServerProfile profile;
    private readonly string identity;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private const string RootPython = "if [ \"$(id -u)\" = 0 ]; then exec python3 -; elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n python3 -; else printf '%s\\n' 'Нужны root или sudo без пароля.' >&2; exit 77; fi";

    public ServerAutoClean(IServerSsh ssh, ServerProfile profile)
    {
        foreach (var path in new[] { profile.BinaryPath, profile.PolicyPath, profile.StateRoot })
            if (ValidateAbsolutePath(path) == "/" || path.Contains('%') || path.Any(char.IsControl))
                throw new ArgumentException("Укажите обычные абсолютные пути Linux для автоматической очистки.");
        this.ssh = ssh;
        this.profile = profile;
        identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.BinaryPath + "\0" + profile.PolicyPath)))[..16].ToLowerInvariant();
    }

    public async Task<ServerAutoCleanStatus?> InspectAsync(CancellationToken ct)
    {
        const string probePython = "if [ \"$(id -u)\" != 0 ] && command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n python3 -; else exec python3 -; fi";
        var result = await ssh.RunAsync(probePython, ct, Parameters() + Probe + """

            # inspect-auto-clean
            try:
                print(json.dumps(inspect()))
            except (RuntimeError,ValueError,OSError,subprocess.SubprocessError) as error:
                print(str(error),file=sys.stderr)
                sys.exit(1)
            """);
        Check(result, "Не удалось проверить автоматическую очистку");
        var found = JsonSerializer.Deserialize<ServerAutoCleanStatus[]>(result.Output, Json) ?? [];
        if (found.Length > 1) throw new InvalidOperationException("Найдено несколько таймеров очистки для этих бинарника и политики. Проверьте расписания на сервере.");
        return found.SingleOrDefault();
    }

    public async Task<ServerAutoCleanStatus> EnsureAsync(int days, CancellationToken ct)
    {
        if (days is < 1 or > 3650) throw new ArgumentOutOfRangeException(nameof(days), "Срок хранения: от 1 до 3650 дней.");
        if (await InspectAsync(ct) is { } existing)
        {
            if (!existing.Enabled || !existing.Active) throw new InvalidOperationException(existing.Description);
            if (!StandardInstallation || existing.Unit != "v8-ci-clean-" + identity + ".timer") return existing;
        }
        var read = await ssh.RunAsync(RootPython, ct, Parameters() + """
            # read-auto-clean-policy
            import os,sys
            if not os.path.lexists(policy): sys.exit(44)
            if os.path.islink(policy) or not os.path.isfile(policy): sys.exit(45)
            with open(policy,encoding='utf-8',newline='') as f: sys.stdout.write(f.read(1048577))
            """);
        if (read.ExitCode != 0 && read.ExitCode != 44) Check(read, "Не удалось прочитать политику очистки");
        if (read.Output.Length > 1048576) throw new IOException("Политика слишком велика.");
        var bootstrap = read.ExitCode == 44;
        var privateRoot = BootstrapRoot;
        var policyText = bootstrap ? BootstrapPolicy(privateRoot) : read.Output;
        var roots = ReadRoots(policyText);
        var args = roots.Select(id => new[] { profile.BinaryPath, "--policy", profile.PolicyPath, "clean", "--older-than", (days * 24) + "h", "--root-id", id }).ToArray();
        var unit = StandardInstallation ? "v8-ci-clean" : "v8-ci-clean-" + identity;
        var service = "[Unit]\nDescription=v8-ci managed state retention\n[Service]\nType=oneshot\n" +
            string.Join("", args.Select(a => "ExecStart=" + string.Join(" ", a.Select(SystemdQuote)) + "\n"));
        var timer = $"[Unit]\nDescription=v8-ci managed state retention\n[Timer]\nOnCalendar=*-*-* 06,18:00:00 Europe/Moscow\nPersistent=true\nUnit={unit}.service\n[Install]\nWantedBy=timers.target\n";
        var payload = JsonSerializer.Serialize(new { unit, service, timer, args, bootstrap, policyText,
            policyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(policyText))).ToLowerInvariant(), privateRoot });
        var script = Parameters() + Probe + "\npayload=json.loads(" + JsonSerializer.Serialize(payload) + ")\n" + Install;
        var installed = await RunSetupAsync(ssh, script, "v8-ci-clean-install-" + identity, ct);
        Check(installed, "v8-ci установлен, но автоматическая очистка не настроена");
        return JsonSerializer.Deserialize<ServerAutoCleanStatus>(installed.Output, Json) ?? throw new IOException("Не получено подтверждение расписания очистки.");
    }

    internal static Task<ServerCommandResult> RunSetupAsync(IServerSsh ssh, string script, string name, CancellationToken ct)
    {
        var worker = "transaction=" + JsonSerializer.Serialize(script) + "\n" + Worker;
        var launch = "worker=" + JsonSerializer.Serialize(worker) + "\njob=" + JsonSerializer.Serialize(name + "-" + Guid.NewGuid().ToString("N")) + "\n" + Launch;
        return ssh.RunAsync(RootPython, ct, launch, TimeSpan.FromMinutes(5));
    }

    private bool StandardInstallation => profile.BinaryPath == "/usr/local/bin/v8-ci" && profile.PolicyPath == "/srv/v8-ci/policy.yaml" && profile.StateRoot == "/srv/v8-ci";
    private string BootstrapRoot => profile.PolicyPath[..profile.PolicyPath.LastIndexOf('/')] +
        (StandardInstallation ? "/auto-clean" : "/.v8-ci-auto-clean/" + identity);
    internal string BootstrapPolicyHash =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(BootstrapPolicy(BootstrapRoot))));

    private string Parameters() => "binary=" + JsonSerializer.Serialize(profile.BinaryPath) + "\npolicy=" + JsonSerializer.Serialize(profile.PolicyPath) +
        "\nstate_root=" + JsonSerializer.Serialize(profile.StateRoot) + "\nlegacy_unit=" + JsonSerializer.Serialize("v8-ci-clean-" + identity) + "\n";
    private static string SystemdQuote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "$$") + "\"";
    private static void Check(ServerCommandResult result, string message)
    {
        if (result.ExitCode != 0) throw new IOException(message + ". " + result.Error.Trim());
    }
    private static string[] ReadRoots(string text)
    {
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(text));
            var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
            var continuation = (YamlMappingNode)root.Children[new YamlScalarNode("continuation")];
            var managed = (YamlMappingNode)continuation.Children[new YamlScalarNode("managed_state_roots")];
            var ids = managed.Children.Select(pair =>
            {
                var id = ((YamlScalarNode)pair.Key).Value ?? "";
                var path = ((YamlScalarNode)pair.Value).Value ?? "";
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl) || id.Contains('%') || ValidateAbsolutePath(path) == "/")
                    throw new ArgumentException("Некорректный управляемый корень в политике.");
                return id;
            }).ToArray();
            if (ids.Length == 0) throw new ArgumentException("Политика не разрешает очистку управляемых корней.");
            return ids;
        }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or InvalidCastException or KeyNotFoundException or InvalidOperationException)
        { throw new ArgumentException("В политике отсутствуют корректные continuation.managed_state_roots. Политика не изменена.", e); }
    }
    private string BootstrapPolicy(string privateRoot)
    {
        static string Y(string value) => "'" + value.Replace("'", "''") + "'";
        return $"continuation:\n  managed_state_roots: {{ primary: {Y(profile.StateRoot)} }}\n  ci_export_roots: [{Y(privateRoot + "/exports")}]\n" +
            $"  durable_lock_root: {Y(privateRoot + "/locks")}\n  runner_instance_id: auto-clean-{identity}\n  process_lease: 30s\n" +
            $"  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: [{Y(privateRoot + "/trusted-tools")}]\n";
    }

    // Read effective unit files conservatively: ambiguous ExecStart syntax fails closed.
    private const string Probe = """
        import os,sys,json,subprocess,shlex,re
        def run(*args):
            return subprocess.run(args, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=15 if args[0]=='systemctl' else 60)
        def checked(*args):
            p=run(*args)
            if p.returncode: raise RuntimeError(p.stderr.strip() or 'Command failed: '+args[0])
            return p.stdout.strip()
        def directives(text,key):
            result=[]
            for line in text.replace(chr(92)+chr(10),' ').splitlines():
                line=line.strip()
                if line.startswith(key+'='):
                    value=line[len(key)+1:]
                    if not value: result=[]
                    else: result.append(value)
            return result
        def managed_roots(policy_path,root_id=None,retention='24h'):
            if not os.path.isabs(policy_path): raise RuntimeError('Cleanup policy is not an absolute path')
            if os.geteuid()==0:
                current=os.path.abspath(binary)
                while True:
                    metadata=os.lstat(current)
                    if metadata.st_uid!=0 or metadata.st_mode & 0o022 or os.path.islink(current):
                        raise RuntimeError('Privileged cleanup probe requires a root-owned protected binary path')
                    parent=os.path.dirname(current)
                    if parent==current: break
                    current=parent
            args=[binary,'--policy',policy_path,'clean','--older-than',retention,'--dry-run','--json']
            if root_id is not None: args+=['--root-id',root_id]
            data=json.loads(checked(*args))
            roots=[os.path.realpath(row['path']) for row in data['roots'] if row['kind']=='managed']
            if not roots: raise RuntimeError('Managed roots could not be confirmed for '+policy_path)
            return roots
        def overlaps(left,right):
            return any(os.path.commonpath([a,b]) in (a,b) for a in left for b in right)
        def inspect():
            result=[]
            conflicts=[]
            scheduled_roots=[]
            listing=checked('systemctl','list-unit-files','--type=timer','--no-legend','--no-pager')
            for line in listing.splitlines():
                name=line.split()[0]
                if not re.fullmatch(r'[A-Za-z0-9_.@:-]+\.timer',name): continue
                triggered=checked('systemctl','show',name,'--property=Triggers','--value').split()
                for target in triggered:
                    if not target.endswith('.service'): continue
                    content=checked('systemctl','cat',target,'--no-pager')
                    commands=directives(content,'ExecStart')
                    matched=[]
                    preview=False
                    for command in commands:
                        try: args=shlex.split(command)
                        except ValueError:
                            if 'v8-ci' in command and 'clean' in command: raise RuntimeError('Ambiguous cleanup service: '+target)
                            continue
                        # systemd dollar escaping is only emitted in quoted arguments by this installer.
                        args=[a.replace('$$','$') for a in args]
                        args=[part for a in args for part in (a.split('=',1) if a.startswith('--') and '=' in a else [a])]
                        if not args or 'clean' not in args:
                            if re.search(r'\bv8-ci(?:\s|["\'])',command) and re.search(r'\s+clean(?:\s|["\']|$)',command):
                                raise RuntimeError('Ambiguous cleanup service: '+target)
                            continue
                        recognized=os.path.basename(args[0].lstrip('-+!:@')).startswith('v8-ci') or '--policy' in args
                        if not recognized: continue
                        if len(args)<6 or args[1]!='--policy' or args[3]!='clean' or '--older-than' not in args:
                            raise RuntimeError('Ambiguous cleanup service: '+target)
                        if '--local' in args or '--run-id' in args:
                            if args[:4]==[binary,'--policy',policy,'clean']:
                                raise RuntimeError('Cleanup service uses local scope: '+target)
                            continue
                        retention=args[args.index('--older-than')+1]
                        root_id=args[args.index('--root-id')+1] if '--root-id' in args else None
                        if args[:4]==[binary,'--policy',policy,'clean']:
                            scheduled_roots.extend(managed_roots(policy,root_id,retention))
                            matched.append(retention)
                            preview=preview or '--dry-run' in args
                        elif '--dry-run' not in args:
                            conflicts.append((name,args[2],root_id))
                    if not matched: continue
                    if len(matched)!=len(commands): raise RuntimeError('Ambiguous cleanup service: '+target)
                    calendar='; '.join(directives(checked('systemctl','cat',name,'--no-pager'),'OnCalendar'))
                    enabled=run('systemctl','is-enabled',name).stdout.strip()=='enabled'
                    active=run('systemctl','is-active',name).stdout.strip()=='active'
                    next_run=checked('systemctl','show',name,'--property=NextElapseUSecRealtime','--value')
                    from datetime import datetime
                    try:
                        stamp=re.search(r'\b\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\b',next_run)
                        datetime.strptime(stamp.group(),'%Y-%m-%d %H:%M:%S')
                        valid_next=True
                    except (AttributeError,ValueError): valid_next=False
                    active=active and not preview and valid_next
                    result.append(dict(Unit=name,Enabled=enabled,Active=active,Retention=', '.join(dict.fromkeys(matched)),Calendar=calendar,Next=next_run))
            if conflicts:
                have_policy=os.path.isfile(policy)
                roots=scheduled_roots or (managed_roots(policy) if have_policy else [os.path.realpath(state_root)])
                for name,other,root_id in conflicts:
                    legacy=name=='v8-ci-state-retention.timer' and policy=='/srv/v8-ci/policy.yaml' and other=='/srv/gitflic-runner/secrets/v8-ci-policy.yaml'
                    if (legacy and not have_policy) or overlaps(roots,managed_roots(other,root_id)):
                        raise RuntimeError('Conflicting cleanup schedule: '+name+' uses a different binary or policy.')
            if any(item['Unit']=='v8-ci-clean.timer' and item['Enabled'] and item['Active'] for item in result):
                result=[item for item in result if item['Unit']!=legacy_unit+'.timer' or item['Enabled'] or item['Active']]
            return result
        """;

    // The worker belongs to systemd, so an SSH disconnect cannot interrupt its rollback.
    private const string Launch = """
        import os,sys,json,subprocess
        os.umask(0o077)
        path='/run/'+job+'.py'
        receipt=path+'.result'
        fd=os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600)
        with os.fdopen(fd,'w',encoding='utf-8',newline='\n') as f: f.write(worker)
        completed=False
        try:
            result=subprocess.run(['systemd-run','--unit='+job,'--wait','--collect','--quiet',
                '--property=Type=exec','--property=RuntimeMaxSec=180','--property=TimeoutStopSec=60',
                sys.executable,path],text=True,stdout=subprocess.PIPE,stderr=subprocess.PIPE)
            if not os.path.isfile(receipt):
                raise RuntimeError('Cleanup setup result not confirmed; reopen update form to inspect server. '+result.stderr.strip())
            with open(receipt,encoding='utf-8') as f: response=json.load(f)
            completed=True
            if not response['Succeeded']: raise RuntimeError(response['Error'])
            sys.stdout.write(response['Output'])
        finally:
            if completed:
                for item in [path,receipt]:
                    try: os.unlink(item)
                    except FileNotFoundError: pass
            else:
                state=subprocess.run(['systemctl','is-active',job+'.service'],text=True,stdout=subprocess.PIPE,stderr=subprocess.PIPE).stdout.strip()
                if state not in ('active','activating','deactivating'):
                    try: os.unlink(path)
                    except FileNotFoundError: pass
        """;

    private const string Worker = """
        import os,sys,json,io,contextlib,signal,fcntl,stat
        output=io.StringIO()
        response=dict(Succeeded=False,Output='',Error='Cleanup setup interrupted')
        def interrupted(signum,frame): raise TimeoutError('Cleanup setup exceeded its time limit')
        signal.signal(signal.SIGTERM,interrupted)
        try:
            storage=os.open('/srv',os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW)
            fcntl.flock(storage,fcntl.LOCK_SH|fcntl.LOCK_NB)
            gate='/run/v8-ci-maintenance.lock'
            try: maintenance=os.open(gate,os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK)
            except FileNotFoundError: maintenance=None
            if maintenance is not None:
                info=os.fstat(maintenance)
                if not stat.S_ISREG(info.st_mode) or info.st_uid!=0 or info.st_nlink!=1 or stat.S_IMODE(info.st_mode)!=0o644:
                    raise ValueError('Unconfirmed maintenance gate')
                fcntl.flock(maintenance,fcntl.LOCK_SH|fcntl.LOCK_NB)
            with contextlib.redirect_stdout(output):
                try: exec(transaction,{'__name__':'__main__'})
                except SystemExit as e:
                    if e.code not in (None,0): raise
            response=dict(Succeeded=True,Output=output.getvalue(),Error='')
        except BaseException as e:
            response['Error']=str(e) or type(e).__name__
        finally:
            path=__file__+'.result'
            fd=os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600)
            with os.fdopen(fd,'w',encoding='utf-8') as f: json.dump(response,f)
            os.unlink(__file__)
        if not response['Succeeded']: sys.exit(1)
        """;

    private const string Install = """
        import fcntl,hashlib,tempfile
        os.makedirs('/run/lock',exist_ok=True)
        with open('/run/lock/v8-ci-auto-clean.lock','w') as lock:
            fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
            existing=inspect()
            migration=None
            if existing:
                if len(existing)!=1 or not existing[0]['Enabled'] or not existing[0]['Active']: raise RuntimeError('Existing cleanup timer needs manual inspection')
                if payload['unit']=='v8-ci-clean' and existing[0]['Unit']==legacy_unit+'.timer':
                    migration=existing[0]['Unit']
                    if run('systemctl','is-active',legacy_unit+'.service').stdout.strip() in ('active','activating','deactivating'): raise RuntimeError('Previous cleanup service is running')
                    # Copy its effective schedule and retention, keeping the existing policy and locks intact.
                    payload['service']='\n'.join(line for line in checked('systemctl','cat',legacy_unit+'.service','--no-pager').splitlines() if not line.startswith('#'))+'\n'
                    payload['timer']='\n'.join(line for line in checked('systemctl','cat',migration,'--no-pager').splitlines() if not line.startswith('#')).replace(legacy_unit,payload['unit'])+'\n'
                else:
                    print(json.dumps(existing[0])); sys.exit(0)
            created=[]
            new_policy=False
            disabling_legacy=False
            private_dirs=[]
            os.umask(0o077)
            unit=payload['unit']
            service='/etc/systemd/system/'+unit+'.service'
            timer='/etc/systemd/system/'+unit+'.timer'
            if os.path.lexists(service) or os.path.lexists(timer): raise RuntimeError('Unit path already exists; refusing overwrite')
            try:
                if payload['bootstrap']:
                    if os.path.lexists(policy): raise RuntimeError('Policy appeared during installation; reopen update form')
                    os.makedirs(os.path.dirname(policy),mode=0o700,exist_ok=True)
                    os.makedirs(os.path.dirname(payload['privateRoot']),mode=0o700,exist_ok=True)
                    os.mkdir(payload['privateRoot'],mode=0o700)
                    private_dirs.append(payload['privateRoot'])
                    for leaf in ['exports','locks','trusted-tools']:
                        path=payload['privateRoot']+'/'+leaf
                        if os.path.lexists(path): raise RuntimeError('Private cleanup directory already exists')
                        os.makedirs(path,mode=0o700)
                        os.chmod(path,0o700)
                        private_dirs.append(path)
                    fd=os.open(policy,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600)
                    new_policy=True
                    with os.fdopen(fd,'w',encoding='utf-8',newline='\n') as f: f.write(payload['policyText'])
                if os.path.islink(policy): raise RuntimeError('Policy symlink is not allowed')
                with open(policy,'rb') as f:
                    if hashlib.sha256(f.read()).hexdigest()!=payload['policyHash']: raise RuntimeError('Policy changed; reopen update form')
                for args in payload['args']: checked(*(args+['--dry-run']))
                with tempfile.TemporaryDirectory(prefix='v8-ci-clean-') as staging:
                    for suffix in ['service','timer']:
                        with open(staging+'/'+unit+'.'+suffix,'w') as f: f.write(payload[suffix])
                    checked('systemd-analyze','verify',staging+'/'+unit+'.service',staging+'/'+unit+'.timer')
                    for path,suffix in [(service,'service'),(timer,'timer')]:
                        fd=os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o644)
                        created.append(path)
                        os.chmod(path,0o644)
                        with os.fdopen(fd,'w',encoding='utf-8',newline='\n') as f: f.write(payload[suffix])
                checked('systemctl','daemon-reload')
                checked('systemctl','enable','--now',unit+'.timer')
                final=inspect()
                final=[item for item in final if item['Unit']==unit+'.timer']
                if len(final)!=1 or not final[0]['Enabled'] or not final[0]['Active'] or not final[0]['Next'] or final[0]['Next']=='n/a':
                    raise RuntimeError('Timer next activation was not confirmed')
                if migration:
                    disabling_legacy=True
                    checked('systemctl','disable','--now',migration)
                print(json.dumps(final[0]))
            except BaseException:
                if disabling_legacy: run('systemctl','enable','--now',migration)
                if timer in created: run('systemctl','disable','--now',unit+'.timer')
                for path in reversed(created): os.unlink(path)
                if created: run('systemctl','daemon-reload')
                if new_policy: os.unlink(policy)
                for path in reversed(private_dirs):
                    try: os.rmdir(path)
                    except OSError: pass
                raise
        """;
}
