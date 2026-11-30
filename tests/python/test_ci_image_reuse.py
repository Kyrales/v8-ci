import contextlib
import hashlib
import io
import json
import pathlib
import subprocess
import tempfile
import types
import unittest
from unittest.mock import patch

ROOT = pathlib.Path(__file__).resolve().parents[2]
PROBE = (ROOT / 'gui/V8Ci.Gui/Assets/Docker/remote-image-reuse-probe.py.template').read_text(encoding='utf-8')


class CiReuseTests(unittest.TestCase):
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
