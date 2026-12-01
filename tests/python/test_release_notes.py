import pathlib
import subprocess
import sys
import tempfile
import unittest

SCRIPT = pathlib.Path(__file__).resolve().parents[2] / 'tools' / 'release-notes.py'


class ReleaseNotesTests(unittest.TestCase):
    def extract(self, changelog, tag='v0.1.24'):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / 'Cargo.toml').write_text('[package]\nversion = "0.1.24"\n', encoding='utf-8')
            (root / 'CHANGELOG.md').write_text(changelog, encoding='utf-8')
            return subprocess.run([sys.executable, '-X', 'utf8', str(SCRIPT), tag],
                                  cwd=root, capture_output=True, text=True, encoding='utf-8')

    def test_extracts_only_the_requested_section_in_utf8(self):
        result = self.extract('## [0.1.24] - 2026-12-01\n\n- Исправление.\n\n## [0.1.23] - 2026-11-23\n- Older.\n')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.strip(), '- Исправление.')

    def test_missing_section_fails_with_version_and_file(self):
        result = self.extract('## [0.1.23] - 2026-11-23\n- Older.\n')
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('0.1.24', result.stderr)
        self.assertIn('CHANGELOG.md', result.stderr)
        self.assertEqual(result.stdout, '')

    def test_empty_section_fails(self):
        result = self.extract('## [0.1.24] - 2026-12-01\n\n## [0.1.23] - 2026-11-23\n- Older.\n')
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('empty', result.stderr)

    def test_tag_must_match_package_version(self):
        result = self.extract('## [0.1.25] - 2026-12-01\n- New.\n', tag='v0.1.25')
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Cargo.toml', result.stderr)


if __name__ == '__main__':
    unittest.main()
