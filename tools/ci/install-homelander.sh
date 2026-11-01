#!/bin/bash
# Run only as root on homelander. Does not register a runner or enable services.
set -euo pipefail
test "$(id -u)" = 0
test "$(hostname)" = homelander
artifact_root=/srv/v8-ci-artifacts
if test -e "$artifact_root/.publication-isolation-v2.json"; then
    echo 'Project publication isolation is installed; use isolate-homelander.py instead of legacy bootstrap' >&2
    exit 1
fi
expected_uuid=3e0700a3-49c3-4271-991b-d58472283838
expected_fsid=27d51ca7497aeb3b
mountpoint -q "$artifact_root"
test "$(findmnt -rn -o SOURCE,FSTYPE -T "$artifact_root")" = '/dev/mapper/pve-vm--200--disk--1 ext4'
test "$(stat -f -c %i "$artifact_root")" = "$expected_fsid"
source_dir=$(cd -- "$(dirname -- "$0")" && pwd)
test -f "$source_dir/controller.py"
test -f "$source_dir/controller.example.json"

for group in v8-ci-workers v8-ci-artifacts; do
    getent group "$group" >/dev/null || groupadd --system "$group"
done
id v8-ci-controller >/dev/null 2>&1 || useradd --system --create-home --home-dir /var/lib/v8-ci-controller --shell /usr/sbin/nologin v8-ci-controller
id v8-ci-worker >/dev/null 2>&1 || useradd --system --create-home --home-dir /var/lib/v8-ci-worker --shell /bin/bash v8-ci-worker
id v8-ci-artifacts >/dev/null 2>&1 || useradd --system --gid v8-ci-artifacts --home-dir /data --shell /usr/sbin/nologin v8-ci-artifacts
usermod -aG v8-ci-workers,v8-ci-artifacts v8-ci-controller
usermod -aG v8-ci-workers,v8-ci-artifacts v8-ci-worker
if id -nG v8-ci-worker | tr ' ' '\n' | grep -Eq '^(docker|sudo)$'; then
    echo 'worker has forbidden privileged group' >&2
    exit 1
fi
install -d -o root -g root -m 0755 /opt/v8-ci-infra
install -m 0644 "$source_dir/controller.py" "$source_dir/artifacts.py" /opt/v8-ci-infra/
install -d -o v8-ci-controller -g v8-ci-controller -m 0700 /etc/v8-ci-controller /var/lib/v8-ci-controller
chown root:root "$artifact_root"
chmod 0755 "$artifact_root"
install -d -o v8-ci-controller -g v8-ci-artifacts -m 2750 "$artifact_root/meta" "$artifact_root/meta/maps" "$artifact_root/meta/sessions"
install -d -o v8-ci-controller -g v8-ci-artifacts -m 2750 "$artifact_root/data"
# Project staging/SFTP identities are provisioned by isolate-homelander.py.
# Never restore producer group-write permissions on committed data.
printf '{"uuid":"%s","fsid":"%s","source":"/dev/mapper/pve-vm--200--disk--1"}\n' "$expected_uuid" "$expected_fsid" > "$artifact_root/.v8ci-volume.json"
chown root:v8-ci-artifacts "$artifact_root/.v8ci-volume.json"
chmod 0640 "$artifact_root/.v8ci-volume.json"

if ! test -e /etc/v8-ci-controller/config.json; then
    python3 - "$source_dir/controller.example.json" <<'PY'
import json,pwd
from pathlib import Path
import os
config=json.loads(Path(__import__('sys').argv[1]).read_text())
config['worker_uid']=pwd.getpwnam('v8-ci-worker').pw_uid
config['controller_uid']=pwd.getpwnam('v8-ci-controller').pw_uid
config['mode']='observe'
path=Path('/etc/v8-ci-controller/config.json')
path.write_text(json.dumps(config,indent=2)+'\n')
os.chown(path,config['controller_uid'],pwd.getpwnam('v8-ci-controller').pw_gid)
path.chmod(0o600)
PY
fi
for identity in windows-control; do
    if ! test -e "/etc/v8-ci-controller/$identity"; then
        runuser -u v8-ci-controller -- ssh-keygen -q -t ed25519 -N '' -C "v8-ci-$identity" -f "/etc/v8-ci-controller/$identity"
    fi
done
install -d -o v8-ci-worker -g v8-ci-worker -m 0700 /var/lib/v8-ci-worker/.ssh
if ! test -e /var/lib/v8-ci-worker/.ssh/artifacts; then
    runuser -u v8-ci-worker -- ssh-keygen -q -t ed25519 -N '' -C v8-ci-linux-artifacts -f /var/lib/v8-ci-worker/.ssh/artifacts
fi
install -d -o root -g root -m 0755 /usr/local/libexec
cat > /usr/local/libexec/v8-ci-artifacts-keys <<'SH'
#!/bin/sh
set -eu
test "$#" = 1 && test "$1" = v8-ci-artifacts
mountpoint -q /srv/v8-ci-artifacts
test "$(findmnt -rn -o SOURCE,FSTYPE -T /srv/v8-ci-artifacts)" = '/dev/mapper/pve-vm--200--disk--1 ext4'
test "$(stat -f -c %i /srv/v8-ci-artifacts)" = 27d51ca7497aeb3b
cat /etc/v8-ci-controller/artifacts_authorized_keys
SH
chmod 0755 /usr/local/libexec/v8-ci-artifacts-keys
if ! test -e /etc/v8-ci-controller/artifacts_authorized_keys; then
    printf 'from="192.168.1.145",restrict %s\n' "$(cat /var/lib/v8-ci-worker/.ssh/artifacts.pub)" > /etc/v8-ci-controller/artifacts_authorized_keys
    chmod 0600 /etc/v8-ci-controller/artifacts_authorized_keys
fi
ssh_config=/etc/ssh/sshd_config.d/70-v8ci-artifacts.conf
if ! test -e "$ssh_config"; then
    ssh_candidate=$(mktemp)
    cat > "$ssh_candidate" <<'SSH'
Match User v8-ci-artifacts
    ChrootDirectory /srv/v8-ci-artifacts
    ForceCommand internal-sftp -d /data -u 0007
    AuthorizedKeysFile none
    AuthorizedKeysCommand /usr/local/libexec/v8-ci-artifacts-keys %u
    AuthorizedKeysCommandUser root
    AuthenticationMethods publickey
    PasswordAuthentication no
    AllowTcpForwarding no
    AllowAgentForwarding no
    PermitTTY no
    X11Forwarding no
    PermitTunnel no
Match all
SSH
    bash "$source_dir/apply-ssh-config.sh" "$ssh_candidate" "$ssh_config"
    rm -f -- "$ssh_candidate"
fi
/usr/sbin/sshd -t
install -m 0644 "$source_dir"/units/* /etc/systemd/system/
systemctl daemon-reload

# Installation may take time. Existing services are never stopped or restarted.
export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=l
apt-get update -qq
apt-get install -y --no-install-recommends build-essential pkg-config libssl-dev musl-tools curl ca-certificates git gh unzip libicu76 libkrb5-3 zlib1g
install -d -o root -g root -m 0700 /var/cache/v8-ci-install
python3 - <<'PY'
import hashlib,json,subprocess,tarfile,urllib.request,os,pwd
from pathlib import Path
c=json.loads(Path('/etc/v8-ci-controller/config.json').read_text())['linux_tools']
cache=Path('/var/cache/v8-ci-install')
for name in ('runner','rustup'):
    path=cache/name
    if not path.exists():
        with urllib.request.urlopen(c[name+'_url'],timeout=60) as response,path.open('wb') as output:
            __import__('shutil').copyfileobj(response,output)
    with path.open('rb') as stream:
        if hashlib.file_digest(stream,'sha256').hexdigest()!=c[name+'_sha256']:
            raise SystemExit('Linux installer hash mismatch')
runner=Path('/var/lib/v8-ci-worker/runner')
if not runner.exists():
    runner.mkdir()
    with tarfile.open(cache/'runner') as archive:
        archive.extractall(runner,filter='data')
    subprocess.run(['chown','-R','v8-ci-worker:v8-ci-worker',str(runner)],check=True)
(cache/'rustup').chmod(0o755)
user=pwd.getpwnam('v8-ci-worker')
bootstrap=Path('/var/lib/v8-ci-worker/rustup-init')
__import__('shutil').copyfile(cache/'rustup',bootstrap)
os.chown(bootstrap,user.pw_uid,user.pw_gid);bootstrap.chmod(0o700)
subprocess.run(['runuser','-u','v8-ci-worker','--',str(bootstrap),'-y','--no-modify-path','--profile','minimal','--default-toolchain',c['toolchain']],check=True)
subprocess.run(['runuser','-u','v8-ci-worker','--','/var/lib/v8-ci-worker/.cargo/bin/rustup','target','add','--toolchain',c['toolchain'],'x86_64-unknown-linux-gnu','x86_64-unknown-linux-musl'],check=True)
PY
echo 'homelander prepared; controller and runner remain disabled until credentials and integration checks pass'
