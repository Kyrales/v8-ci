"""Config preparation must preserve installed secrets and legacy behavior."""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / 'prepare-shared-config.py'


class PreparationTests(unittest.TestCase):
    def test_script_exists(self):
        self.assertTrue(SCRIPT.exists())

    @unittest.skipUnless(SCRIPT.exists(), 'implementation not yet present')
    def test_preserves_existing_fields_and_restricts_output(self):
        spec = importlib.util.spec_from_file_location('prepare_shared', SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        installed = json.loads(SCRIPT.with_name('controller.example.json').read_text())
        installed['mode'] = 'power'
        installed['github']['private_key'] = '/secret/private.pem'
        installed['github']['jobs']['custom'] = {'old': [{'name': 'unchanged'}]}
        installed['github']['trusted_dispatch_branches'] = ['approved/legacy']
        installed['custom_settings'] = {'unknown': 'preserved'}
        example = json.loads(SCRIPT.with_name('shared-controller.example.json').read_text())
        result = module.prepare(installed, example)
        for key, value in installed.items():
            if key not in ('mode', 'github', 'workers', 'controller_uid'):
                self.assertEqual(result[key], value)
        for key, value in installed['github'].items():
            self.assertEqual(result['github'][key], value)
        self.assertEqual(result['github']['repositories']['Kyrales/v8-ci']['jobs'], installed['github']['jobs'])
        self.assertEqual(result['github']['repositories']['Kyrales/v8-ci']['trusted_dispatch_branches'], ['approved/legacy'])
        self.assertEqual(result['mode'], 'observe')
        self.assertEqual(result['workers']['Kyrales/Merilo_1C']['uid'], 1107)
        with tempfile.TemporaryDirectory() as root:
            output = Path(root) / 'candidate.json'
            module.write_candidate(output, result)
            if os.name == 'posix':
                self.assertEqual(output.stat().st_mode & 0o777, 0o600)
            before = output.read_bytes()
            with self.assertRaises(FileExistsError):
                module.write_candidate(output, {})
            self.assertEqual(output.read_bytes(), before)
        for changes in (dict(v8_uid=0), dict(merilo_uid=997), dict(controller_uid=1107)):
            with self.assertRaises(module.PreparationError):
                module.prepare(installed, example, **changes)
        with self.assertRaises(module.PreparationError):
            module.prepare(result, example)
        broken = dict(installed, github={})
        with self.assertRaises(module.PreparationError):
            module.prepare(broken, example)

    @unittest.skipUnless(SCRIPT.exists(), 'implementation not yet present')
    def test_cli_never_prints_input_and_does_not_overwrite(self):
        with tempfile.TemporaryDirectory() as root:
            existing, output = Path(root) / 'existing.json', Path(root) / 'output.json'
            installed = json.loads(SCRIPT.with_name('controller.example.json').read_text())
            installed['secret_sentinel'] = 'DO-NOT-PRINT-THIS-CREDENTIAL'
            existing.write_text(json.dumps(installed))
            command = [sys.executable, str(SCRIPT), '--existing', str(existing), '--output', str(output)]
            first = subprocess.run(command, capture_output=True, text=True)
            self.assertEqual(first.returncode, 0, first.stderr)
            self.assertNotIn(installed['secret_sentinel'], first.stdout + first.stderr)
            second = subprocess.run(command, capture_output=True, text=True)
            self.assertNotEqual(second.returncode, 0)
            self.assertNotIn(installed['secret_sentinel'], second.stdout + second.stderr)
            existing.write_text('{"secret": "DO-NOT-PRINT-THIS-CREDENTIAL", BROKEN')
            bad = subprocess.run(command, capture_output=True, text=True)
            self.assertNotEqual(bad.returncode, 0)
            self.assertNotIn(installed['secret_sentinel'], bad.stdout + bad.stderr)


if __name__ == '__main__':
    unittest.main()
