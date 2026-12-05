"""Linux regression for the real shared-software migration template.

Run: python3 tests/shell/software-migration.py
All writes stay in TemporaryDirectory; no server or Docker access is used.
"""

import ast
import base64
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile


ASSETS = Path(__file__).resolve().parents[2] / 'gui/V8Ci.Gui/Assets/Docker'
TEMPLATE = (ASSETS / 'software-input-migration.py.template').read_text().replace(
    '# {{STORAGE_PERMISSIONS}}', (ASSETS / 'storage-permissions.py.template').read_text())
SCOPE = 'v8-ci-software-v1'


def checksum(data):
    return hashlib.sha256(data).hexdigest()


class Store:
    def __init__(self, root):
        self.root = Path(root)
        self.software = self.root / 'inputs/software'
        self.software.mkdir(parents=True)
        self.marker = self.software / '.v8-ci-owner'
        self.marker.write_text(SCOPE + '\n')
        self.manifest = self.software / '.manifest.json'
        self.script = TEMPLATE.replace('/srv/v8-ci', str(self.root))

    def write(self, relative, data):
        target = self.root / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        return target

    def run(self, mode, payload):
        envelope = dict(ClientIdentity='a' * 64, Payload=payload)
        encoded = base64.b64encode(json.dumps(envelope).encode()).decode()
        result = subprocess.run([sys.executable, '-c', self.script, mode, encoded],
                                capture_output=True, text=True, timeout=30)
        assert result.returncode == 0, (mode, result.returncode, result.stdout, result.stderr)
        return json.loads(result.stdout) if result.stdout.strip() else None

    def candidate(self, source, target, preferred=False):
        return dict(Source=str(source), Template=str(target),
                    ExpectedHash=checksum(source.read_bytes()), Marker=str(self.marker),
                    Scope=SCOPE, Preferred=preferred)

    def register(self, component, relative, data):
        document = (json.loads(self.manifest.read_text()) if self.manifest.exists()
                    else dict(Version=1, Files={}, System=dict(entries=[], metadata=dict(keep=True))))
        document['Files'][relative] = dict(Component=component, Version='selected',
                                           Sha256=checksum(data), Bytes=len(data))
        document['Unknown'] = dict(retain='unknown manifest field')
        self.manifest.write_text(json.dumps(document))

    def complete(self, candidates=()):
        records = self.run('publish', dict(Candidates=list(candidates)))
        self.run('cleanup', dict(Migrations=records))
        assert 'Migrations' not in json.loads(self.manifest.read_text())
        assert not list(self.software.glob('.migration*'))
        return records


def collisions_and_replay():
    with tempfile.TemporaryDirectory(prefix='v8ci-migration-collision-') as temporary:
        store = Store(temporary)
        old, selected = b'old platform installer', b'new selected platform installer'
        sources = [store.write('inputs/software/platform/8_3/' + checksum(data) + '/platform.run', data)
                   for data in (old, selected)]
        target = store.software / 'platform/8_3/platform.run'
        candidates = [store.candidate(source, target, index == 1)
                      for index, source in enumerate(sources)]
        records = store.run('publish', dict(Candidates=candidates))
        assert target.read_bytes() == selected and len(records) == 2
        for record, source, original in zip(records, sources, (old, selected)):
            assert record['Source'] == str(source) and record['Destination'] == str(target)
            assert record['Sha256'] == checksum(selected) and record['Size'] == len(selected)
            assert record['SourceSha256'] == checksum(original) and record['SourceSize'] == len(original)
            assert source.read_bytes() == original
        # Publication receipts must survive both a lost client and a missing destination.
        target.unlink()
        replayed = store.run('publish', dict(Candidates=[]))
        assert replayed == records and target.read_bytes() == selected
        store.run('cleanup', dict(Migrations=replayed))
        assert all(not source.exists() and not source.parent.exists() for source in sources)
        assert target.read_bytes() == selected
        store.register('platform', 'platform/8_3/platform.run', selected)
        snapshot = json.loads(store.manifest.read_text())
        inode = target.stat().st_ino
        # Historical candidate metadata cannot override an already verified canonical file.
        orphan = store.write('inputs/software/platform/8_3/' + checksum(old) + '/platform.run', old)
        records = store.complete([store.candidate(orphan, target, preferred=True)])
        assert len(records) == 1 and records[0]['Sha256'] == checksum(selected)
        assert records[0]['SourceSha256'] == checksum(old) and not orphan.exists()
        assert target.read_bytes() == selected and target.stat().st_ino == inode
        assert json.loads(store.manifest.read_text()) == snapshot
        assert store.complete() == []
        assert target.stat().st_ino == inode
        assert list(target.parent.rglob('platform.run')) == [target]
    print('PASS same-version collision, receipt replay, canonical selection, repeat')


def recognized_orphans_and_foreign_files():
    with tempfile.TemporaryDirectory(prefix='v8ci-migration-orphan-') as temporary:
        store = Store(temporary)
        contents = dict(platform=b'current platform', edt=b'current EDT', **{'v8-runner': b'current runner'})
        relatives = dict(platform='platform/8_3/platform.run', edt='edt/2026_2/edt.tar.gz',
                         **{'v8-runner': 'v8-runner/v8-runner'})
        for component, relative in relatives.items():
            store.write('inputs/software/' + relative, contents[component])
            store.register(component, relative, contents[component])
        snapshot = json.loads(store.manifest.read_text())
        short = 'inputs/project-abcdef123456/123456abcdef/'
        platform = store.write(short + 'platform.run', contents['platform'])
        edt = store.write(short + 'edt.tar.gz', contents['edt'])
        base = store.write(short + 'base.dt', b'private project database')
        runner = store.write('inputs/owned-project/v8-runner/develop/v8-runner', contents['v8-runner'])
        store.write('inputs/owned-project/.v8-ci-owner', ('b' * 64 + '\n').encode())
        linked=store.root/'inputs/owned-project/platform/8_3/platform.run'
        linked.parent.mkdir(parents=True)
        linked.symlink_to(store.software/'platform/8_3/platform.run')
        foreign = store.write('inputs/foreign-project/platform/8_3/platform.run', contents['platform'])
        corrupt = store.write('inputs/corrupt-abcdef123456/123456abcdef/platform.run', b'corrupt')
        readable_corrupt = store.write('inputs/owned-project/edt/2026_2/edt.tar.gz', b'changed EDT')
        unrelated = store.write('inputs/unknown/platform/8_3/platform.run', contents['platform'])
        store.write('inputs/unknown/.v8-ci-owner', b'foreign owner\n')
        preserved = {path: path.read_bytes() for path in (base, foreign, corrupt, readable_corrupt, unrelated)}
        records = store.run('publish', dict(Candidates=[]))
        assert {record['Source'] for record in records} == {str(platform), str(edt), str(runner)}
        for record in records:
            target = Path(record['Destination'])
            assert target.read_bytes() == Path(record['Source']).read_bytes()
            assert record['Sha256'] == record['SourceSha256'] == checksum(target.read_bytes())
        # Publishing alone leaves old names until client references have been saved.
        assert all(path.exists() for path in (platform, edt, runner))
        store.run('cleanup', dict(Migrations=records))
        assert all(not path.exists() for path in (platform, edt, runner))
        assert all(path.read_bytes() == expected for path, expected in preserved.items())
        assert linked.is_symlink()
        assert json.loads(store.manifest.read_text()) == snapshot
        assert store.complete() == []
        assert all(path.read_bytes() == expected for path, expected in preserved.items())
    print('PASS recognized short/readable duplicates, base and foreign preservation, repeat')


def cross_filesystem_publish():
    # Exercise the actual publisher on two devices without mounting over inputs.
    module = ast.parse(TEMPLATE)
    functions = [node for node in module.body if isinstance(node, ast.FunctionDef)
                 and node.name in ('physical_directory', 'owned', 'digest', 'directory', 'link_or_copy', 'publish_file')]
    with tempfile.TemporaryDirectory() as work, tempfile.TemporaryDirectory(dir='/dev/shm') as other:
        store = Store(work)
        source = Path(other) / 'platform.run'
        source.write_bytes(b'new')
        source.chmod(0o700)
        assert source.stat().st_dev != store.software.stat().st_dev
        target = store.software / 'platform.run'
        namespace = dict(root=store.root, software=store.software, uid=os.geteuid(), digests={})
        exec('import errno, hashlib, os, re, shutil, stat, tempfile\nfrom pathlib import Path', namespace)
        exec(compile(ast.Module(body=functions, type_ignores=[]), '<migration>', 'exec'), namespace)
        publish = namespace['publish_file']
        publish(source, target, checksum(b'new'), 3)
        assert target.read_bytes() == b'new' and target.stat().st_mode & 0o777 == 0o700
        source.write_bytes(b'updated')
        namespace['manifest'] = {'Files': {target.name: {'Sha256': checksum(b'new')}}}
        try:
            publish(source, target, checksum(b'wrong'), 7)
        except ValueError:
            pass
        else:
            raise AssertionError('bad checksum was accepted')
        assert target.read_bytes() == b'new'
        publish(source, target, checksum(b'updated'), 7)
        assert target.read_bytes() == b'updated' and target.stat().st_mode & 0o777 == 0o700
        assert not list(store.software.glob('.migration-*'))
    print('PASS EXDEV create and replace with mode preservation and checksum rollback')


if __name__ == '__main__':
    collisions_and_replay()
    recognized_orphans_and_foreign_files()
    cross_filesystem_publish()
    print('Software migration Linux regressions passed')
