"""Run on Linux: python3 tests/shell/software-manifest.py (no servers or Docker)."""
import contextlib
import fcntl
import hashlib
import io
import json
import multiprocessing
import os
import pathlib
import re
import tempfile
import subprocess
import sys
import shlex

repo = pathlib.Path(__file__).resolve().parents[2]
source = (repo / 'gui/V8Ci.Gui/Servers/ServerImageBuild.Catalog.cs').read_text(encoding='utf-8-sig')
match = re.search(r'private const string ManifestPython="""\n(.*?)\n        """;', source, re.S)
assert match, 'manifest helper missing'
code = '\n'.join(line[8:] for line in match[1].splitlines())
cleanup_source = (repo / 'gui/V8Ci.Gui/Servers/ServerImageBuild.SharedCleanup.cs').read_text(encoding='utf-8-sig')
match = re.search(r'var script=ManifestPython\+"\\n"\+"""\n(.*?)\n            """;', cleanup_source, re.S)
assert match, 'cleanup helper missing'
cleanup = '\n'.join(line[12:] for line in match[1].splitlines())
assert source.index('locks/inputs.lock', source.index('internal async Task Publish')) < source.index('CatalogPublication(inputs),ct')
assert 'locks/software-manifest.lock' in source and 'flock -x 8' in source


def run():
    with tempfile.TemporaryDirectory() as tmp:
        namespace = {}
        exec(code.replace('/srv/v8-ci/inputs/software', str(pathlib.Path(tmp) / 'software')), namespace)
        root = namespace['root']
        root.mkdir()
        (root / '.v8-ci-owner').write_text('v8-ci-software-v1')

        def payload(rel, content):
            path = root / rel
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
            return path, hashlib.sha256(content).hexdigest()

        def entry(path, sha, component='Platform', version='8.5'):
            return {component: {'LocalPath': '', 'ExistingServerPath': str(path),
                                'StorageScope': 'v8-ci-software-v1', 'ContentSha256': sha}, component + 'Version': version}

        p, sha = payload('platform/8_5/platform.run', b'platform')
        value = entry(p, sha)
        system = {'entries': [{'path': '02_SystemPackages/a.deb'}], 'metadata': {'source': 'offline'}}
        namespace['write_manifest']({'Version': 1, 'Files': {}, 'System': system, 'Migrations': {'client': {'Migrations': [], 'Confirmed': [], 'pending': True}}})
        namespace['publish'](value)
        manifest = namespace['load_manifest']()
        assert manifest['System'] == system and manifest['Migrations']['client']['pending']
        assert manifest['Files']['platform/8_5/platform.run']['Sha256'] == sha
        assert manifest['Files']['platform/8_5/platform.run']['Bytes'] == 8
        assert len(namespace['read_entries']()) == 1
        p.write_bytes(b'changed')
        assert namespace['read_entries']() == [], 'stale hash exposed'
        try:
            namespace['publish'](value)
            raise AssertionError('corrupt publication accepted')
        except ValueError:
            pass
        p.write_bytes(b'platform')

        runner, runner_sha = payload('v8-runner/v8-runner', b'runner')
        runner_value = dict(RunnerServerPath=str(runner), RunnerStorageScope='v8-ci-software-v1', RunnerSha256=runner_sha,
                            RunnerVersion='1.2', RunnerRepository='https://example.test/runner.git', RunnerRevision='release', RunnerCommit='c' * 40)
        namespace['publish'](runner_value)
        saved = next(e for e in namespace['read_entries']() if e.get('RunnerServerPath'))
        for key in ('RunnerRepository', 'RunnerRevision', 'RunnerCommit', 'RunnerVersion', 'RunnerSha256'):
            assert saved[key] == runner_value[key]

        catalog = root / '.catalog'
        catalog.mkdir()
        old, _ = payload('platform/8_5/' + sha + '/platform.run', b'platform')
        legacy = entry(old, sha)
        data = json.dumps(legacy).encode()
        record = catalog / (hashlib.sha256(data).hexdigest() + '.json')
        record.write_bytes(data)
        assert any(e.get('Platform', {}).get('ExistingServerPath') == str(old) for e in namespace['read_entries']())
        namespace['consolidate']()
        assert not record.exists() and not catalog.exists()
        assert p.exists() and old.exists(), 'consolidation must not delete software before reference migration'
        unknown = root / 'platform/foreign.keep'
        unknown.write_text('leave me')

        # Every writer acquires the same manifest lock after its private storage lock.
        lock = pathlib.Path(tmp) / 'locks/software-manifest.lock'
        lock.parent.mkdir(exist_ok=True)
        def writer(which):
            for i in range(12):
                with lock.open('a') as gate:
                    fcntl.flock(gate, fcntl.LOCK_EX)
                    if which == 'Files':
                        namespace['publish'](value)
                    else:
                        current = namespace['load_manifest']()
                        current['System']['metadata']['pass'] = i
                        namespace['write_manifest'](current)
        ctx = multiprocessing.get_context('fork')
        workers = [ctx.Process(target=writer, args=(which,)) for which in ('Files', 'System')]
        for worker in workers:
            worker.start()
        for worker in workers:
            worker.join(20)
            assert worker.exitcode == 0
        current = namespace['load_manifest']()
        assert current['System']['metadata']['pass'] == 11 and len(current['Files']) == 2
        assert current['Migrations']['client']['pending']

        # Cleanup removes only verified managed direct/hash paths and preserves System and unknown files.
        corrupt, corrupt_sha = payload('edt/2026_2/edt.tar.gz', b'edt')
        namespace['publish'](entry(corrupt, corrupt_sha, 'Edt', '2026.2'))
        corrupt.write_bytes(b'corrupt')
        with contextlib.redirect_stdout(io.StringIO()) as output:
            exec(cleanup, namespace)
        removed = json.loads(output.getvalue())
        assert set(removed) == {str(p), str(old), str(runner)}
        assert unknown.read_text() == 'leave me' and corrupt.exists()
        current = namespace['load_manifest']()
        assert set(current['Files']) == {'edt/2026_2/edt.tar.gz'}
        assert current['System']['metadata']['pass'] == 11 and current['Migrations']['client']['pending']
        assert namespace['read_entries']() == []

        # Pending acknowledgements protect both names and their catalog metadata.
        catalog.mkdir()
        protected_pairs = []
        receipts = []
        for origin in ('manifest-peer', 'legacy-peer', 'global-peer'):
            direct, protected_sha = payload('platform/' + origin + '/platform.run', b'protected')
            previous, _ = payload('platform/' + origin + '/' + protected_sha + '/platform.run', b'protected')
            namespace['publish'](entry(direct, protected_sha, version=origin))
            legacy = entry(previous, protected_sha, version=origin)
            data = json.dumps(legacy).encode()
            record = catalog / (hashlib.sha256(data).hexdigest() + '.json')
            record.write_bytes(data)
            migration = dict(Source=str(previous), Destination=str(direct), Sha256=protected_sha, Size=9)
            saved = dict(Migrations=[migration], Confirmed=[])
            if origin == 'manifest-peer':
                manifest = namespace['load_manifest']()
                manifest['Migrations']['peer'] = saved
                namespace['write_manifest'](manifest)
            else:
                receipt = root / ('.migration-' + 'd' * 64 + '.json' if origin == 'legacy-peer' else '.migration.json')
                receipt.write_text(json.dumps(saved if origin == 'legacy-peer' else [migration]))
                receipts.append(receipt)
            protected_pairs.append((direct, previous, record))
        namespace['consolidate']()
        assert all(record.exists() for _, _, record in protected_pairs), 'pending migration catalog metadata removed'
        with contextlib.redirect_stdout(io.StringIO()) as output:
            exec(cleanup, namespace)
        assert json.loads(output.getvalue()) == []
        assert all(direct.exists() and previous.exists() and record.exists() for direct, previous, record in protected_pairs)
        # Once the peer has acknowledged the migration, normal cleanup is permitted.
        manifest = namespace['load_manifest']()
        manifest['Migrations']['peer']['Confirmed'] = [str(protected_pairs[0][1])]
        namespace['write_manifest'](manifest)
        saved = json.loads(receipts[0].read_text())
        saved['Confirmed'] = [str(protected_pairs[1][1])]
        receipts[0].write_text(json.dumps(saved))
        receipts[1].unlink()  # The old global journal has no acknowledgement protocol.
        namespace['consolidate']()
        assert all(not record.exists() for _, _, record in protected_pairs)
        with contextlib.redirect_stdout(io.StringIO()) as output:
            exec(cleanup, namespace)
        assert set(json.loads(output.getvalue())) == {str(path) for direct, previous, _ in protected_pairs for path in (direct, previous)}
        assert all(not direct.exists() and not previous.exists() for direct, previous, _ in protected_pairs)
        for receipt in receipts:
            receipt.unlink(missing_ok=True)
        manifest = namespace['load_manifest']()
        manifest['Migrations'].pop('peer')
        namespace['write_manifest'](manifest)

        # Execute the real worker finish trap: restore bytes, then touched Files metadata.
        p, sha = payload('platform/8_5/platform.run', b'platform')
        namespace['publish'](entry(p, sha))
        before = namespace['load_manifest']()['Files']['platform/8_5/platform.run']
        op = pathlib.Path(tmp) / 'operation'
        (op / 'context/inputs').mkdir(parents=True)
        staged = op / 'new.run'
        staged.write_bytes(b'new-platform')
        new_sha = hashlib.sha256(staged.read_bytes()).hexdigest()
        rewritten = code.replace('/srv/v8-ci/inputs/software', str(root))
        publish_script = pathlib.Path(tmp) / 'publish.py'
        publish_script.write_text(rewritten + '\npublish(' + repr(entry(p, new_sha)) + ',True)\n')
        rollback_script = pathlib.Path(tmp) / 'rollback.py'
        rollback_script.write_text(rewritten + '\nrollback_publication()\n')
        system_script = pathlib.Path(tmp) / 'system.py'
        system_script.write_text(rewritten + "\nvalue=load_manifest();value['System']['metadata']['after-publication']='kept';write_manifest(value)\n")
        template = (repo / 'gui/V8Ci.Gui/Assets/Docker/remote-image-build.template').read_text(encoding='utf-8-sig')
        finish = template[template.index('state() {'):template.index('trap finish EXIT')]
        finish = finish.replace('{{ROLLBACK_MANIFEST}}', 'flock -x ' + shlex.quote(str(lock)) + ' ' + shlex.quote(sys.executable) + ' ' + shlex.quote(str(rollback_script)))
        shell = 'set -euo pipefail\nsecret=-;id=test;stage=fixture;image=-;digest=-;commit=-;version=-;runner_sha=-\n'
        shell += 'promoted=();backups=();prepared=()\n' + finish + '\ntrap finish EXIT\n'
        shell += 'exec 7>' + shlex.quote(str(pathlib.Path(tmp) / 'locks/inputs.lock')) + ';flock -x 7\n'
        backup = op / 'context/inputs/.backup'
        shell += 'ln ' + shlex.quote(str(p)) + ' ' + shlex.quote(str(backup)) + '\n'
        shell += 'promoted+=(' + shlex.quote(str(p)) + ');backups+=(' + shlex.quote(str(backup)) + ')\n'
        shell += 'mv -fT new.run ' + shlex.quote(str(p)) + '\n'
        for program in (publish_script, system_script):
            shell += 'flock -x ' + shlex.quote(str(lock)) + ' ' + shlex.quote(sys.executable) + ' ' + shlex.quote(str(program)) + '\n'
        shell += 'exit 42\n'
        result = subprocess.run(['bash', '-c', shell], cwd=op, capture_output=True, text=True)
        assert result.returncode == 42, result.stderr
        assert p.read_bytes() == b'platform'
        current = namespace['load_manifest']()
        assert current['Files']['platform/8_5/platform.run'] == before
        assert current['System']['metadata']['after-publication'] == 'kept'
        assert current['Migrations']['client']['pending']
        assert not (op / 'context').exists()

        # A symlinked manifest cannot be followed or replaced.
        manifest_path = namespace['manifest_path']
        manifest_path.unlink()
        foreign = pathlib.Path(tmp) / 'foreign.json'
        foreign.write_text('{"foreign":true}')
        manifest_path.symlink_to(foreign)
        try:
            namespace['load_manifest']()
            raise AssertionError('symlinked manifest accepted')
        except ValueError:
            pass
        assert foreign.read_text() == '{"foreign":true}'
    print('PASS manifest: merge, runner metadata, corrupt inputs, legacy read/consolidation, concurrent Files/System, guarded cleanup, pending peer migration protection, actual Bash failure rollback, symlink refusal')


if __name__ == '__main__':
    run()
