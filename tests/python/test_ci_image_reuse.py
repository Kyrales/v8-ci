import contextlib
import hashlib
import io
import json
import pathlib
import subprocess
import os
import shlex
import shutil
import sys
import tempfile
import types
import unittest
from unittest.mock import patch

ROOT = pathlib.Path(__file__).resolve().parents[2]
PROBE = (ROOT / 'gui/V8Ci.Gui/Assets/Docker/remote-image-reuse-probe.py.template').read_text(encoding='utf-8')


class CiReuseTests(unittest.TestCase):
    def test_worker_preserves_ci_image_and_publishes_failure_if_tag_changes(self):
        bash = shutil.which('bash')
        if os.name == 'nt':
            bash = 'C:/Program Files/Git/bin/bash.exe'
        if not bash or not pathlib.Path(bash).is_file():
            self.skipTest('Bash is not installed')
        template = (ROOT / 'gui/V8Ci.Gui/Assets/Docker/remote-image-reuse.template').read_text(encoding='utf-8')
        for changed in (False, True):
            with self.subTest(changed=changed), tempfile.TemporaryDirectory() as temporary:
                root = pathlib.Path(temporary).resolve()
                scanner = root / 'scanner.py'
                scanner.write_text("from pathlib import Path\nPath('scanner-ran').write_text('yes')\n", encoding='utf-8')
                docker = root / 'docker.sh'
                image_id = 'sha256:' + 'a' * 64
                original = '1' * 32
                docker.write_text('#!/bin/bash\nset -eu\n[[ $1 == image && $2 == inspect ]] || exit 99\n' +
                                  ("if test -f scanner-ran; then printf 'changed\\n'; exit 0; fi\n" if changed else '') +
                                  "printf '%s\\n' '" + image_id + ' ' + original + "'\n", encoding='utf-8')
                values = {'DOCKER': shlex.quote(bash) + ' ' + shlex.quote(docker.as_posix()),
                          'REFERENCE': 'local/project:ready', 'IMAGE_ID': image_id, 'ORIGINAL_OPERATION': original,
                          'RUNNER_COMMIT': '-', 'RUNNER_VERSION': '0.11.3', 'RUNNER_SHA': 'd' * 64, 'DIGEST': '-'}
                script = template
                for key, value in values.items():
                    script = script.replace('{{' + key + '}}', value)
                script = script.replace('python3 scanner.py', shlex.quote(pathlib.Path(sys.executable).as_posix()) + ' scanner.py')
                worker = root / 'build.sh'
                worker.write_text(script, encoding='utf-8', newline='\n')
                result = subprocess.run([bash, worker.as_posix()], cwd=root, capture_output=True, text=True)
                self.assertEqual(not changed, result.returncode == 0, result.stderr)
                self.assertTrue((root / 'scanner-ran').exists())
                state = (root / 'status').read_text().split('\t')
                self.assertEqual('failed' if changed else 'succeeded', state[0])
                self.assertEqual(image_id, state[2])

    def probe(self, change=None):
        with tempfile.TemporaryDirectory() as temporary:
            root = pathlib.Path(temporary).resolve()
            operation = '1' * 32
            folder = root / operation
            folder.mkdir()
            base = root / '1Cv8.1CD'
            platform = root / 'platform.run'
            runner = root / 'v8-runner'
            for path in (base, platform, runner):
                path.write_bytes(path.name.encode())
            hashes = {path.name: hashlib.sha256(path.read_bytes()).hexdigest() for path in (base, platform, runner)}
            (folder / 'inputs.sha256').write_text(''.join(f'{value}  context/inputs/{name}\n' for name, value in hashes.items()))
            image_id = 'sha256:' + 'a' * 64
            (folder / 'status').write_text('succeeded\tcomplete\t' + image_id + '\t-\t' + 'c' * 40 + '\t0.11.3\t' + hashes['v8-runner'] + '\n')
            labels = {'v8-ci.build-operation': operation, 'onec.version': '8.5.1.1522', 'edt.version': '', 'v8-ci.runtime': 'embedded-musl', 'v8-ci.runner-sha256': hashes['v8-runner']}
            image = {'Id': image_id, 'Os': 'linux', 'Architecture': 'amd64', 'Config': {'Labels': labels}}
            params = {'Docker': 'docker', 'Reference': 'local/ci:old', 'Operations': str(root),
                      'ServerFiles': {p.name: str(p) for p in (base, platform, runner)}, 'LocalHashes': {},
                      'PlatformVersion': '8.5.1.1522', 'EdtVersion': None}
            if change == 'server-base':
                base.write_bytes(b'changed base with same filename')
            if change == 'local-base':
                del params['ServerFiles'][base.name]
                params['LocalHashes'][base.name] = hashlib.sha256(b'changed local base').hexdigest()
            if change == 'local-identical':
                del params['ServerFiles'][base.name]
                params['LocalHashes'][base.name] = hashes[base.name]
            if change == 'local-identical-stored-changed':
                params['LocalHashes'][base.name] = hashes[base.name]
                base.write_bytes(b'changed server distribution')
            if change == 'no-labels':
                image['Config']['Labels'] = None
            if change == 'platform':
                labels['onec.version'] = '8.5.0.1'
            if change == 'missing-checksums':
                (folder / 'inputs.sha256').unlink()
            if change == 'foreign-id':
                image['Id'] = 'sha256:' + 'b' * 64
            if change == 'runner':
                runner.write_bytes(b'new runner')
            output = io.StringIO()
            with patch.object(subprocess, 'run', return_value=types.SimpleNamespace(returncode=0, stdout=json.dumps(image))), contextlib.redirect_stdout(output):
                try:
                    exec(compile(PROBE, 'reuse-probe', 'exec'), {'p': params})
                except SystemExit as error:
                    return error.code, None
            return 0, json.loads(output.getvalue())

    def test_matching_original_operation_reuses_exact_input_hashes(self):
        code, receipt = self.probe()
        self.assertEqual(0, code)
        self.assertEqual(3, len(receipt['Checksums']))

    def test_changed_or_unverifiable_inputs_require_rebuild(self):
        for change in ('server-base', 'local-base', 'platform', 'missing-checksums', 'foreign-id', 'runner', 'local-identical-stored-changed', 'no-labels'):
            with self.subTest(change=change):
                self.assertEqual(44, self.probe(change)[0])

    def test_identical_local_file_does_not_force_rebuild(self):
        self.assertEqual(0, self.probe('local-identical')[0])


if __name__ == '__main__':
    unittest.main()
