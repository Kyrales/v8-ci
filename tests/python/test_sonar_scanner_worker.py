import hashlib
import importlib.machinery
import importlib.util
import json
import os
import pathlib
import tempfile
import types
import sys
import unittest
from unittest.mock import patch

if os.name == 'nt':
    sys.modules['fcntl'] = types.SimpleNamespace(LOCK_EX=2, flock=lambda *args: None)
    os.O_NOFOLLOW = 0

source = pathlib.Path(__file__).resolve().parents[2] / 'gui/V8Ci.Gui/Assets/Docker/sonar-scanner-worker.py.template'
loader = importlib.machinery.SourceFileLoader('scanner_worker', str(source))
spec = importlib.util.spec_from_loader(loader.name, loader)
worker = importlib.util.module_from_spec(spec)
loader.exec_module(worker)


class ScannerWorkerTests(unittest.TestCase):
    def run_worker(self, installed=True, load_failure=False, new_config=False, alternate=False):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            archive = root / 'image.tar'
            archive.write_bytes(b'archive')
            expected = {'RootFsDiffIds': ['sha256:layer'], 'ManifestDigest': 'sha256:manifest',
                        'ConfigDigest': 'sha256:config', 'RuntimeConfig': {'Env': ['VERSION=new']},
                        'ArchiveSha256': hashlib.sha256(b'archive').hexdigest(), 'ArchiveBytes': 7,
                        'ImportReference': 'local/v8-ci-scanner-import:test'}
            current = {'Id': 'sha256:daemon', 'Os': 'linux', 'Architecture': 'amd64',
                       'RootFS': {'Layers': expected['RootFsDiffIds']}, 'Config': expected['RuntimeConfig']}
            stale = dict(current, Config={'Env': ['VERSION=old']})
            if new_config == 'removed':
                stale = dict(current, Config=dict(expected['RuntimeConfig'], Healthcheck={'Test': ['CMD', 'old']}))
            args = root / 'args.json'
            args.write_text(json.dumps({'Docker': 'docker', 'Reference': 'sonarsource/sonar-scanner-cli:latest',
                                        'Archive': str(archive), 'Metadata': expected}))
            calls = []
            loaded = False

            def command(command, **kwargs):
                nonlocal loaded, installed, new_config
                calls.append(command)
                if command[1:3] == ['image', 'inspect']:
                    if command[-1] == expected['ImportReference'] or command[-1] == 'sha256:daemon' and alternate or installed:
                        return types.SimpleNamespace(returncode=0, stdout=json.dumps(stale if new_config else current))
                    return types.SimpleNamespace(returncode=1, stdout='')
                if command[1] == 'load':
                    if load_failure:
                        raise RuntimeError('load failed')
                    loaded = True
                    new_config = False
                if command[1] == 'tag':
                    self.assertTrue(loaded or alternate)
                    installed = True
                if command[1:3] == ['image', 'ls']:
                    return types.SimpleNamespace(returncode=0, stdout='sha256:daemon\n' if alternate else '')
                return types.SimpleNamespace(returncode=0, stdout='')

            real_open = os.open
            original = pathlib.Path.cwd()
            os.chdir(root)
            try:
                with patch.object(worker.sys, 'argv', ['scanner', str(args)]), patch.object(worker.os, 'open', side_effect=lambda *a: real_open(root / 'lock', os.O_CREAT | os.O_RDWR, 0o600)), patch.object(worker.subprocess, 'run', side_effect=command):
                    if load_failure:
                        with self.assertRaisesRegex(RuntimeError, 'load failed'):
                            worker.main()
                        self.assertFalse((root / 'scanner-installed.json').exists())
                    else:
                        worker.main()
                        self.assertEqual('sha256:daemon', json.loads((root / 'scanner-installed.json').read_text())['ImageId'])
                return calls
            finally:
                os.chdir(original)

    def test_installed_image_is_not_loaded_again(self):
        calls = self.run_worker()
        self.assertFalse(any(call[1] in ('pull', 'load', 'tag') for call in calls))

    def test_existing_image_under_another_tag_is_retagged_without_loading(self):
        calls = self.run_worker(installed=False, alternate=True)
        self.assertFalse(any(call[1] in ('pull', 'load') for call in calls))
        self.assertTrue(any(call[1] == 'tag' for call in calls))

    def test_missing_image_is_loaded_verified_then_tagged_without_network(self):
        calls = self.run_worker(installed=False)
        self.assertEqual(['load', 'tag'], [call[1] for call in calls if call[1] != 'image'])

    def test_config_only_change_is_not_mistaken_for_installed_latest(self):
        calls = self.run_worker(new_config=True)
        self.assertTrue(any(call[1] == 'load' for call in calls))

    def test_removed_config_field_requires_replacing_old_image(self):
        calls = self.run_worker(new_config='removed')
        self.assertTrue(any(call[1] == 'load' for call in calls))

    def test_load_failure_never_publishes_tag_or_success(self):
        calls = self.run_worker(installed=False, load_failure=True)
        self.assertFalse(any(call[1] == 'tag' for call in calls))

    def test_install_does_not_require_python_311_file_digest(self):
        with patch.object(worker.hashlib, 'file_digest', None, create=True):
            calls = self.run_worker(installed=False)
        self.assertTrue(any(call[1] == 'load' for call in calls))


if __name__ == '__main__':
    unittest.main()
