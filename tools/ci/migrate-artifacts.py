"""Copy legacy publication into protected NEW inodes; defaults to read-only inventory."""
import argparse
import json
import os
from pathlib import Path
import pwd
import socket
import stat
import uuid

import artifacts as a


def copy_legacy(source, destination, uid, gid, relative=()):
    """Both descriptors are anchored; never preserve producer inode/ownership/mode."""
    for name in sorted(os.listdir(source)):
        a.safe_parts(name)
        info = os.stat(name, dir_fd=source, follow_symlinks=False)
        if stat.S_ISDIR(info.st_mode):
            os.mkdir(name, mode=0o750, dir_fd=destination)
            src = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=source)
            dst = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=destination)
            try:
                if os.fstat(src).st_dev != os.fstat(source).st_dev:
                    raise a.ArtifactError('legacy-cross-device')
                copy_legacy(src, dst, uid, gid, relative+(name,))
                os.fchown(dst, uid, gid)
                os.fchmod(dst, 0o2750)
                os.fsync(dst)
            finally:
                os.close(src); os.close(dst)
        elif stat.S_ISREG(info.st_mode) and info.st_nlink == 1:
            src = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=source)
            try:
                # Only the publication root has a protocol manifest. Diagnostics
                # may contain unrelated manifest.json files at deeper paths.
                if name == 'manifest.json' and len(relative)==6:
                    with os.fdopen(os.dup(src), 'r', encoding='utf-8') as stream:
                        manifest = json.load(stream)
                    a.validate_identity(manifest['identity'])
                    if a.namespace(manifest['identity'])!='data/'+'/'.join(relative):
                        raise a.ArtifactError('legacy-manifest-namespace-mismatch')
                    manifest['legacy_unverified'] = True
                    a.write_json(destination, name, manifest)
                else:
                    a.copy_file(src, destination, name)
                dst = os.open(name, os.O_RDONLY | os.O_NOFOLLOW, dir_fd=destination)
                try:
                    os.fchown(dst, uid, gid)
                    os.fchmod(dst, 0o640)
                finally:
                    os.close(dst)
            finally:
                os.close(src)
        else:
            raise a.ArtifactError('unsafe-legacy-entry')


def migrate(root, *, uid, gid):
    a.require_volume(root)
    identifier = uuid.uuid4().hex
    prepared = '.protected-data-' + identifier
    backup = '.legacy-data-' + identifier
    with a.directory(root) as parent:
        if '.publication-isolation-v2.json' in os.listdir(parent):
            record=a.read_json(parent,'.publication-isolation-v2.json')
            info=os.stat('data',dir_fd=parent,follow_symlinks=False)
            if info.st_uid!=uid or info.st_mode&0o022:
                raise a.ArtifactError('protected-data-permissions-changed')
            return dict(record,already_applied=True)
        if '.publication-migration-journal.json' in os.listdir(parent):
            raise a.ArtifactError('unfinished-migration-inspect-journal-before-recovery')
        os.mkdir(prepared, mode=0o700, dir_fd=parent)
        source = os.open('data', os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=parent)
        destination = os.open(prepared, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=parent)
        try:
            copy_legacy(source, destination, uid, gid)
            os.fchown(destination, uid, gid)
            os.fchmod(destination, 0o2750)
            os.fsync(destination)
            a.write_json(parent,'.publication-migration-journal.json',
                         dict(prepared=prepared,backup=backup,uid=uid,gid=gid),mode=0o600)
            # Drain and stopped controller are preconditions enforced by the CLI.
            a.rename_noreplace('data', backup, parent)
            os.fchown(source, 0, 0)
            os.fchmod(source, 0o700)
            a.rename_noreplace(prepared, 'data', parent)
            os.fsync(parent)
            a.write_json(parent,'.publication-isolation-v2.json',
                         dict(legacy_backup=backup,current='data',legacy_fetch='denied-until-independent-verification'),mode=0o600)
            os.unlink('.publication-migration-journal.json',dir_fd=parent)
            os.fsync(parent)
        finally:
            os.close(source); os.close(destination)
    return dict(legacy_backup=backup, current='data', legacy_fetch='denied-until-independent-verification')


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root',default='/srv/v8-ci-artifacts')
    parser.add_argument('--apply',action='store_true')
    args=parser.parse_args()
    if socket.gethostname()!='homelander' or os.geteuid()!=0:
        raise SystemExit('root on homelander required')
    a.require_volume(args.root)
    if args.apply:
        import subprocess
        for service in ('v8-ci-controller','v8-ci-retention.timer'):
            if subprocess.run(['systemctl','is-active','--quiet',service]).returncode==0:
                raise SystemExit('stop controller and retention before migration')
        for user in ('v8-ci-worker','merilo-worker'):
            uid=pwd.getpwnam(user).pw_uid
            if subprocess.run(['pgrep','-u',str(uid)],capture_output=True).returncode==0:
                raise SystemExit('build processes still exist; drain both runners')
        import sqlite3
        with sqlite3.connect('/var/lib/v8-ci-controller/state.sqlite') as db:
            state=json.loads(db.execute('select value from state where id=1').fetchone()[0])
        if state.get('session') or state.get('leases') or state.get('pins'):
            raise SystemExit('session, lease or pins remain; drain before migration')
        user=pwd.getpwnam('v8-ci-controller')
        print(json.dumps(migrate(args.root,uid=user.pw_uid,gid=pwd.getpwnam('v8-ci-artifacts').pw_gid)))
    else:
        total=sum(1 for p in (Path(args.root)/'data').rglob('manifest.json'))
        print(json.dumps(dict(dry_run=True,root=args.root,legacy_manifests=total)))


if __name__=='__main__':
    main()
