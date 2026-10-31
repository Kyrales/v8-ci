import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


@unittest.skipUnless(os.name == 'posix' and shutil.which('bash'), 'Linux shell test')
class SshApplyTests(unittest.TestCase):
    def test_service_reload_and_invalid_configuration_rollback(self):
        helper = Path(__file__).resolve().parents[1] / 'apply-ssh-config.sh'
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            target, candidate = root / 'target', root / 'candidate'
            target.write_text('old')
            candidate.write_text('new')
            for name, body in {
                'systemctl': '[ "$*" != "is-active --quiet ssh.socket" ] || exit 1; [ "$*" != "reload ssh.service" ] || [ "$RELOAD" = yes ]',
                'sshd': '[ "$VALID" = yes ]',
            }.items():
                script = root / name
                script.write_text('#!/bin/sh\n' + body + '\n')
                script.chmod(0o755)
            env = {**os.environ, 'PATH': f'{root}:{os.environ["PATH"]}', 'VALID': 'no', 'RELOAD': 'no'}
            result = subprocess.run(['bash', str(helper), str(candidate), str(target)], env=env)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(target.read_text(), 'old')
            env['VALID'] = 'yes'
            result = subprocess.run(['bash', str(helper), str(candidate), str(target)], env=env)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(target.read_text(), 'old')
            env['RELOAD'] = 'yes'
            subprocess.run(['bash', str(helper), str(candidate), str(target)], env=env, check=True)
            self.assertEqual(target.read_text(), 'new')

    def test_socket_activation_refuses_change_and_unchanged_is_noop(self):
        helper = Path(__file__).resolve().parents[1] / 'apply-ssh-config.sh'
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            target, candidate = root / 'target', root / 'candidate'
            target.write_text('old')
            candidate.write_text('new')
            command_log = root / 'commands'
            for name, body in {
                'systemctl': 'echo "$*" >> "$COMMAND_LOG"; [ "$*" = "is-active --quiet ssh.socket" ]',
                'sshd': 'echo "validate" >> "$COMMAND_LOG"; exit 0',
            }.items():
                script = root / name
                script.write_text('#!/bin/sh\n' + body + '\n')
                script.chmod(0o755)
            env = {**os.environ, 'PATH': f'{root}:{os.environ["PATH"]}', 'COMMAND_LOG': str(command_log)}
            result = subprocess.run(['bash', str(helper), str(candidate), str(target)], env=env, capture_output=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(target.read_text(), 'old')
            self.assertNotIn('reload', command_log.read_text())
            candidate.write_text('old')
            command_log.unlink()
            subprocess.run(['bash', str(helper), str(candidate), str(target)], env=env, check=True)
            self.assertFalse(command_log.exists())


if __name__ == '__main__':
    unittest.main()
