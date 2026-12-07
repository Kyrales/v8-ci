"""Run server-template hash checks on Python 3.10 and newer.

python3 tests/shell/test_hash_compatibility.py
All filesystem changes stay inside TemporaryDirectory.
"""
import ast
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import textwrap
import unittest


ASSETS = Path(__file__).resolve().parents[2] / 'gui/V8Ci.Gui/Assets/Docker'


def functions(name):
    # Load the real functions without executing the SSH command-line entry point.
    tree = ast.parse((ASSETS / (name + '.py.template')).read_text())
    tree.body = [node for node in tree.body
                 if isinstance(node, (ast.Import, ast.ImportFrom, ast.FunctionDef))]
    namespace = dict(uid=os.geteuid(), digests={})
    exec(compile(tree, name, 'exec'), namespace)
    return namespace


class HashCompatibilityTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix='v8ci-hash-compatibility-')
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.path = self.root / 'payload'
        # Cross multiple read boundaries, with a final partial block.
        self.data = b'abcd' * (1024 * 1024) + b'last block'
        self.expected = hashlib.sha256(self.data).hexdigest()
        self.path.write_bytes(self.data)

    def test_selected_distribution_accepts_only_matching_content(self):
        matches = functions('distribution-cache-prune')['hash_matches']
        self.assertTrue(matches(self.path, self.expected))
        self.assertFalse(matches(self.path, '0' * 64))
        self.assertTrue(matches(self.path, None))
        self.path.write_bytes(b'')
        self.assertTrue(matches(self.path, hashlib.sha256(b'').hexdigest()))

    def test_system_storage_rejects_same_size_corruption(self):
        checked = functions('remote-system-storage')['checked']
        item = dict(bytes=len(self.data), sha256=self.expected)
        checked(self.path, item)
        self.path.write_bytes(b'x' * len(self.data))
        with self.assertRaises(AssertionError):
            checked(self.path, item)
        self.path.write_bytes(b'')
        checked(self.path, dict(bytes=0, sha256=hashlib.sha256(b'').hexdigest()))

    def test_migration_hash_cache_tracks_replaced_file(self):
        digest = functions('software-input-migration')['digest']
        self.assertEqual(self.expected, digest(self.path))
        self.assertEqual(self.expected, digest(self.path))
        replacement = self.root / 'replacement'
        replacement.write_bytes(b'')
        os.replace(replacement, self.path)
        self.assertEqual(hashlib.sha256(b'').hexdigest(), digest(self.path))

    def test_cleanup_keeps_corrupt_file_and_deletes_verified_file(self):
        finish = functions('remote-upload-cleanup')['finish_system_cleanup']
        system = self.root / 'inputs/software/system'
        payload = system / '02_SystemPackages/package.deb'
        payload.parent.mkdir(parents=True)
        description = dict(entries=[dict(path='02_SystemPackages/package.deb',
                                        bytes=len(self.data), sha256=self.expected)])
        receipt = system / '.cleanup.json'
        receipt.write_text(json.dumps(description))
        manifest = system.parent / '.manifest.json'
        manifest.write_text(json.dumps(dict(Version=1, Files={}, System=description)))
        payload.write_bytes(b'x' * len(self.data))
        finish(system)
        self.assertTrue(payload.exists())
        self.assertTrue(receipt.exists())
        self.assertIn('System', json.loads(manifest.read_text()))
        payload.write_bytes(self.data)
        finish(system)
        self.assertFalse(payload.exists())
        self.assertFalse(receipt.exists())
        self.assertNotIn('System', json.loads(manifest.read_text()))

    def test_runner_prune_deletes_only_verified_historical_copy(self):
        source = (ASSETS.parents[1] / 'Servers/ServerRunnerStorage.cs').read_text()
        script = textwrap.dedent(re.search(r'"""\n(.*?)\n        """', source, re.S)[1])
        runner_root = self.root / 'runners'
        valid = runner_root / 'develop' / self.expected / 'v8-runner'
        invalid = runner_root / 'develop' / ('0' * 64) / 'v8-runner'
        for path in (valid, invalid):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(self.data)
        script = script.replace('/srv/v8-ci/inputs/software/v8-runner', str(runner_root))
        result = subprocess.run([sys.executable, '-c', script], capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(valid.exists())
        self.assertEqual(self.data, invalid.read_bytes())

    def test_promotion_guard_accepts_registered_content_and_rejects_corruption(self):
        template = (ASSETS / 'remote-image-build.template').read_text()
        script = template.split("<<'V8CI_PROMOTION_GUARD'\n", 1)[1].split('\nV8CI_PROMOTION_GUARD', 1)[0]
        inputs = self.root / 'inputs'
        target = inputs / 'software/platform/8.5/platform.run'
        target.parent.mkdir(parents=True)
        target.write_bytes(self.data)
        self.path.write_bytes(b'replacement installer')
        manifest = inputs / 'software/.manifest.json'
        manifest.write_text(json.dumps(dict(Version=1, Files={'platform/8.5/platform.run':
            dict(Component='platform', Bytes=len(self.data), Sha256=self.expected)})))
        command = [sys.executable, '-c', script, str(inputs), str(self.path), str(target)]
        result = subprocess.run(command, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        target.write_bytes(b'x' * len(self.data))
        result = subprocess.run(command, capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn('Software input changed outside v8-ci', result.stderr)
        self.assertEqual(b'x' * len(self.data), target.read_bytes())


if __name__ == '__main__':
    unittest.main()
