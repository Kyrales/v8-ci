import hashlib
import os
import pathlib
import re
import shlex
import shutil
import subprocess
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]


class BinaryInstallCleanupTests(unittest.TestCase):
    def install(self, scenario):
        bash = 'C:/Program Files/Git/bin/bash.exe' if os.name == 'nt' else shutil.which('bash')
        if not bash or not pathlib.Path(bash).is_file():
            self.skipTest('Bash not installed')
        source = (ROOT / 'gui/V8Ci.Gui/Servers/ServerMaintenance.cs').read_text(encoding='utf-8')
        body = re.search(r'private const string BinaryInstallation = """\n(.*?)\n        """;', source, re.S)[1]
        body = '\n'.join(line[8:] if line.startswith('        ') else line for line in body.splitlines())
        with tempfile.TemporaryDirectory() as temporary:
            root = pathlib.Path(temporary).resolve()
            binary = root / 'v8-ci'
            manifest = root / 'v8-ci.properties'
            old = b'#!/bin/sh\nprintf "v8-ci 0.1.23\\n"\n'
            if scenario not in ('first', 'unsafe-identical'):
                binary.write_bytes(old)
                binary.chmod(0o750 if scenario == 'owner' else 0o755)
                if scenario == 'owner':
                    os.chown(binary, 1234, 1234)
                manifest.write_text('version=v0.1.23\nsha256=old\n')
            new = b'#!/bin/sh\nprintf "v8-ci 0.1.24\\n"\n'
            if scenario in ('rollback', 'rollback-failed'):
                new = b'#!/bin/sh\ncase "$0" in */v8-ci) exit 1;; esac\nprintf "v8-ci 0.1.24\\n"\n'
            upload = root / 'upload'
            upload.write_bytes(new)
            header = 'bin=' + shlex.quote(binary.as_posix()) + '\nmanifest=' + shlex.quote(manifest.as_posix()) + '\nupload=' + shlex.quote(upload.as_posix()) + '\nexpected=' + hashlib.sha256(new).hexdigest() + '\n'
            # Git Bash lacks flock; these cases exercise the actual cleanup/rollback transaction.
            if os.name == 'nt':
                header += 'flock() { return 0; }\n'
            if scenario == 'rollback-failed':
                header += 'mv() { case "$*" in *"/previous "*) return 1;; *) command mv "$@";; esac; }\n'
            script = root / 'install.sh'
            script.write_text(header + body + '\n', encoding='utf-8', newline='\n')

            def run():
                return subprocess.run([bash, script.as_posix()], cwd=root, capture_output=True, text=True)

            result = run()
            if scenario == 'unsafe-identical':
                self.assertEqual(0, result.returncode, result.stderr)
                binary.chmod(0o775)
                result = run()
                self.assertEqual(65, result.returncode, result.stderr)
                self.assertEqual(0o775, binary.stat().st_mode & 0o777)
                self.assertEqual(new, binary.read_bytes())
                return
            if scenario == 'repeat':
                self.assertEqual(0, result.returncode, result.stderr)
                result = run()
            transactions = list(root.glob('.v8-ci-transaction.*'))
            if scenario == 'rollback-failed':
                self.assertEqual(99, result.returncode, result.stderr)
                self.assertEqual(1, len(transactions))
                self.assertEqual(old, (transactions[0] / 'previous').read_bytes())
            else:
                self.assertEqual(scenario != 'rollback', result.returncode == 0, result.stderr)
                self.assertEqual([], transactions, 'Completed transaction retained backup files or empty directory')
                self.assertEqual(old if scenario == 'rollback' else new, binary.read_bytes())
                self.assertTrue((root / '.v8-ci-install.lock').is_file())
                if scenario == 'owner':
                    metadata = binary.stat()
                    self.assertEqual((1234, 1234, 0o750), (metadata.st_uid, metadata.st_gid, metadata.st_mode & 0o777))

    def test_first_install_cleans_transaction(self):
        self.install('first')

    def test_upgrade_cleans_previous_binary_and_manifest(self):
        self.install('upgrade')

    def test_repeated_identical_install_does_not_accumulate_files(self):
        self.install('repeat')

    def test_failed_new_binary_restores_old_and_cleans_transaction(self):
        self.install('rollback')

    def test_failed_rollback_keeps_recovery_copy(self):
        self.install('rollback-failed')

    @unittest.skipUnless(os.name == 'posix' and os.geteuid() == 0, 'requires Linux root in a disposable container')
    def test_upgrade_preserves_owner_group_and_restrictive_mode(self):
        self.install('owner')

    @unittest.skipUnless(os.name == 'posix', 'requires Unix mode bits')
    def test_identical_binary_with_unsafe_permissions_is_rejected(self):
        self.install('unsafe-identical')


if __name__ == '__main__':
    unittest.main()
