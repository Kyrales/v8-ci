"""One-host publication migration. Apply leaves maintenance on and Linux runners stopped."""
import argparse
import importlib.util
import json
import os
from pathlib import Path
import pwd
import re
import shutil
import socket
import sqlite3
import subprocess
import time

import artifacts as a


ROOT=Path('/srv/v8-ci-artifacts')
PROJECTS={
    'Kyrales/v8-ci':dict(worker='v8-ci-worker',sftp='v8-ci-sftp',compose='/opt/v8-ci-runner-docker',container='github-runner'),
    'Kyrales/Merilo_1C':dict(worker='merilo-worker',sftp='merilo-sftp',compose='/opt/merilo-runner-docker',container='merilo-github-runner'),
}


def run(*command, capture=False):
    return subprocess.run(command,check=True,text=True,capture_output=capture)


def install_file(source,destination,mode=0o644):
    shutil.copyfile(source,destination)
    os.chmod(destination,mode)


def isolate_compose(text, staging):
    """Keep env interpolation/comments; only the two artifact mount entries change."""
    try:
        value=json.loads(text)
    except ValueError:
        lines=text.splitlines(keepends=True)
        matches=[i for i,line in enumerate(lines) if re.fullmatch(r'\s*source:\s*[\'"]?/srv/v8-ci-artifacts[\'"]?\s*',line)]
        if len(matches)!=1:
            raise ValueError('one explicit artifact bind source required')
        index=matches[0]
        indent=len(lines[index])-len(lines[index].lstrip())
        end=index+1
        while end<len(lines) and (not lines[end].strip() or len(lines[end])-len(lines[end].lstrip())>=indent):
            end+=1
        block=lines[index:end]
        if any(re.match(r'\s*read_only:',line) for line in block):
            block=[re.sub(r'(\s*read_only:)\s*.*',r'\1 true',line) if re.match(r'\s*read_only:',line) else line for line in block]
        else:
            block.insert(1,' '*indent+'read_only: true\n')
        if staging not in text:
            base=' '*(indent-2)
            block += [base+'- type: bind\n', ' '*indent+'source: '+staging+'\n',
                      ' '*indent+'target: '+staging+'\n',' '*indent+'read_only: false\n',
                      ' '*indent+'bind: {create_host_path: false}\n']
        lines[index:end]=block
        return ''.join(lines)
    volumes=value['services']['runner']['volumes']
    next(v for v in volumes if v['target']==str(ROOT))['read_only']=True
    if not any(v['target']==staging for v in volumes):
        volumes.append(dict(type='bind',source=staging,target=staging,read_only=False,bind=dict(create_host_path=False)))
    return json.dumps(value,indent=2)+'\n'


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--apply',action='store_true')
    parser.add_argument('--public-keys-json',type=Path)
    args=parser.parse_args()
    if socket.gethostname()!='homelander' or os.geteuid()!=0:
        raise SystemExit('root on homelander required')
    a.require_volume(ROOT)
    state_path='/var/lib/v8-ci-controller/state.sqlite'
    with sqlite3.connect('file:'+state_path+'?mode=ro',uri=True) as db:
        state=json.loads(db.execute('select value from state where id=1').fetchone()[0])
    if state.get('session') or state.get('leases') or state.get('pins'):
        raise SystemExit('drain sessions, leases and pins before migration')
    for profile in PROJECTS.values():
        uid=pwd.getpwnam(profile['worker']).pw_uid
        if subprocess.run(['pgrep','-u',str(uid),'-x','Runner.Worker'],capture_output=True).returncode==0:
            raise SystemExit('Linux Worker active')
    if not args.apply:
        print(json.dumps(dict(dry_run=True,phase=state['phase'],legacy_manifests=sum(1 for _ in (ROOT/'data').rglob('manifest.json')))))
        return
    keys=json.loads(args.public_keys_json.read_text(encoding='utf-8-sig'))
    if set(keys)!=set(PROJECTS):
        raise SystemExit('exact two Windows project public keys required')
    public=[keys[repo]['public_key'] for repo in PROJECTS]
    if len(set(public))!=2 or any(not re.fullmatch(r'ssh-ed25519 [A-Za-z0-9+/]{68}( [^\r\n]*)?',key) for key in public):
        raise SystemExit('distinct valid public keys required')
    backup=Path('/root')/('v8-ci-publication-before-'+time.strftime('%Y%m%dT%H%M%SZ',time.gmtime()))
    backup.mkdir(mode=0o700)
    source=Path(__file__).resolve().parent
    run('python3','/opt/v8-ci-infra/controller.py','maintenance','on')
    for profile in PROJECTS.values():
        uid=pwd.getpwnam(profile['worker']).pw_uid
        if subprocess.run(['pgrep','-u',str(uid),'-x','Runner.Worker'],capture_output=True).returncode==0:
            raise SystemExit('Worker started during drain; maintenance remains on')
        run('docker','compose','--project-directory',profile['compose'],'stop','runner')
    for profile in PROJECTS.values():
        uid=pwd.getpwnam(profile['worker']).pw_uid
        if subprocess.run(['pgrep','-u',str(uid)],capture_output=True).returncode==0:
            raise SystemExit('Build-owned processes remain; investigate before migration')
    run('systemctl','stop','v8-ci-retention.timer','v8-ci-controller')
    # Save matching state/code/config; the former data tree becomes a root-only volume backup.
    for path in ['/opt/v8-ci-infra','/etc/v8-ci-controller','/var/lib/v8-ci-controller',
                 '/opt/v8-ci-runner-docker','/opt/merilo-runner-docker']:
        destination=backup/Path(path).relative_to('/')
        destination.parent.mkdir(parents=True,exist_ok=True)
        shutil.copytree(path,destination,symlinks=True)
    ssh_config=Path('/etc/ssh/sshd_config.d/70-v8ci-artifacts.conf')
    shutil.copy2(ssh_config,backup/'70-v8ci-artifacts.conf')
    shutil.copy2('/usr/local/libexec/v8-ci-artifacts-keys',backup/'v8-ci-artifacts-keys')
    shutil.copy2('/etc/systemd/system/v8-ci-controller.service',backup/'v8-ci-controller.service')
    controller=pwd.getpwnam('v8-ci-controller')
    readers=pwd.getpwnam('v8-ci-artifacts').pw_gid
    for name in ['staging','responses']:
        (ROOT/name).mkdir(mode=0o755,exist_ok=True)
        os.chown(ROOT/name,0,0); os.chmod(ROOT/name,0o755)
    keys_dir=Path('/etc/v8-ci-controller/project-sftp-keys'); keys_dir.mkdir(mode=0o700,exist_ok=True)
    for repo,profile in PROJECTS.items():
        worker=pwd.getpwnam(profile['worker'])
        try: user=pwd.getpwnam(profile['sftp'])
        except KeyError:
            run('useradd','--system','--gid',str(worker.pw_gid),'--groups','v8-ci-artifacts',
                '--home-dir','/','--shell','/usr/sbin/nologin',profile['sftp'])
            user=pwd.getpwnam(profile['sftp'])
        if user.pw_gid!=worker.pw_gid or user.pw_uid in (worker.pw_uid,controller.pw_uid):
            raise SystemExit('SFTP identity collision')
        slug=a.REPOSITORIES[repo]
        for parent,mode in [('staging',0o2770),('responses',0o2750)]:
            path=ROOT/parent/slug; path.mkdir(exist_ok=True)
            os.chown(path,controller.pw_uid,worker.pw_gid); os.chmod(path,mode)
        key_path=keys_dir/profile['sftp']
        key_path.write_text('from="192.168.1.101",restrict '+keys[repo]['public_key']+'\n',encoding='ascii')
        os.chmod(key_path,0o600)
        compose=Path(profile['compose'])/'compose.yaml'
        config=json.loads(run('docker','compose','--project-directory',profile['compose'],'config','--format','json',capture=True).stdout)
        running=json.loads(run('docker','inspect',profile['container'],capture=True).stdout)[0]
        if config['services']['runner']['user']!=running['Config']['User']:
            raise SystemExit('configured runner UID differs from existing container')
        tag=json.loads(run('docker','image','inspect',config['services']['runner']['image'],capture=True).stdout)[0]
        if tag['Id']!=running['Image']:
            raise SystemExit('image tag drift: refuse an incidental runner image upgrade')
        volumes=config['services']['runner']['volumes']
        volume=next(v for v in volumes if v['target']==str(ROOT))
        volume['read_only']=True
        destination=str(ROOT/'staging'/slug)
        if not any(v['target']==destination for v in volumes):
            # `compose config` omits the default read_only:false field.
            volumes.append(dict(type='bind',source=destination,target=destination,bind=dict(create_host_path=False)))
        compose.write_text(isolate_compose(compose.read_text(),destination))
        after=json.loads(run('docker','compose','--project-directory',profile['compose'],'config','--format','json',capture=True).stdout)
        if after!=config:
            raise SystemExit('compose changed outside the intended artifact mounts')
    run('usermod','-aG','v8-ci-worker,merilo-worker','v8-ci-controller')
    command=Path('/usr/local/libexec/v8-ci-artifacts-keys')
    command.write_text('#!/bin/sh\nset -eu\ncase "$1" in\n'
                       'v8-ci-artifacts) key_file=/etc/v8-ci-controller/artifacts_authorized_keys ;;\n'
                       'v8-ci-sftp|merilo-sftp) key_file="/etc/v8-ci-controller/project-sftp-keys/$1" ;;\n'
                       '*) exit 1;;\nesac\n'
                       'mountpoint -q /srv/v8-ci-artifacts\n'
                       'test "$(findmnt -rn -o SOURCE,FSTYPE -T /srv/v8-ci-artifacts)" = "/dev/mapper/pve-vm--200--disk--1 ext4"\n'
                       'test "$(stat -f -c %i /srv/v8-ci-artifacts)" = "27d51ca7497aeb3b"\n'
                       'cat "$key_file"\n')
    command.chmod(0o755)
    # Retain the Linux reader; it has no write access to protected data or project staging.
    ssh_config.write_text('Match User v8-ci-artifacts,v8-ci-sftp,merilo-sftp\n'
        '    ChrootDirectory /srv/v8-ci-artifacts\n    ForceCommand internal-sftp -d / -u 0007\n'
        '    AuthorizedKeysFile none\n    AuthorizedKeysCommand /usr/local/libexec/v8-ci-artifacts-keys %u\n'
        '    AuthorizedKeysCommandUser root\n    AuthenticationMethods publickey\n'
        '    PasswordAuthentication no\n    AllowTcpForwarding no\n    AllowAgentForwarding no\n'
        '    PermitTTY no\n    X11Forwarding no\n    PermitTunnel no\nMatch all\n')
    run('/usr/sbin/sshd','-t')
    # Explicit socket-activation procedure: retain the current connection, restart
    # listener units together instead of HUP with a stale inherited listening fd.
    run('systemctl','stop','ssh.service','ssh.socket')
    run('systemctl','start','ssh.socket','ssh.service')
    old=pwd.getpwnam('v8-ci-artifacts')
    subprocess.run(['pkill','-u',str(old.pw_uid)],check=False)
    spec=importlib.util.spec_from_file_location('migration',source/'migrate-artifacts.py')
    migration=importlib.util.module_from_spec(spec); spec.loader.exec_module(migration)
    result=migration.migrate(ROOT,uid=controller.pw_uid,gid=readers)
    for name in ['controller.py','artifacts.py']:
        install_file(source/name,Path('/opt/v8-ci-infra')/name)
    install_file(source/'units/v8-ci-controller.service','/etc/systemd/system/v8-ci-controller.service')
    run('systemctl','daemon-reload')
    run('systemctl','start','v8-ci-controller')
    print(json.dumps(dict(backup=str(backup),migration=result,maintenance=True,linux_runners='stopped')))


if __name__=='__main__':
    main()
