"""Catch wrong rerun inputs, unsafe publication and cleanup outside the volume."""
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
if importlib.util.find_spec('artifacts') is None:
    raise AssertionError('Artifact implementation is missing')
import artifacts as a

SHA = 'a' * 40
IDENTITY = dict(repository='Kyrales/v8-ci', workflow='windows-gui', run_id=100,
                run_attempt=1, producer_job_id=201, target='musl', sha=SHA)


def producer(attempt=1, **changes):
    result = dict(IDENTITY, status='completed', conclusion='success')
    result['run_attempt'] = attempt
    result.update(changes)
    return result


class LineageTests(unittest.TestCase):
    def test_linux_reader_can_download_metadata(self):
        client = a.Sftp(dict(host='192.168.1.145', user='v8-ci-artifacts'))
        with patch.object(client, 'batch') as transfer:
            def download(commands, **kwargs):
                output = commands[0].rsplit('"', 2)[1]
                Path(output).write_text('{"inputs": {}}', encoding='utf-8')
            transfer.side_effect = download
            self.assertEqual(client.get_json('meta/maps/100-1-201.json'), {'inputs': {}})

    def test_linux_reader_cannot_publish_to_either_project(self):
        client = a.Sftp(dict(host='192.168.1.145', user='v8-ci-artifacts'))
        for repository in a.REPOSITORIES:
            with self.subTest(repository=repository), patch.object(client, 'batch') as transfer:
                with self.assertRaisesRegex(a.ArtifactError, 'project-sftp-principal-mismatch'):
                    client.publish(dict(IDENTITY, repository=repository), {'binary': Path('unused')})
                transfer.assert_not_called()

    def test_sftp_rejects_unknown_principals_and_other_hosts(self):
        for host, user in [('192.168.1.145', 'root'), ('192.168.1.146', 'v8-ci-artifacts')]:
            with self.subTest(host=host, user=user), self.assertRaisesRegex(a.ArtifactError, 'storage-endpoint-denied'):
                a.Sftp(dict(host=host, user=user))

    def test_sftp_batch_preserves_utf8_filenames_under_legacy_windows_locale(self):
        with tempfile.TemporaryDirectory() as temp:
            transcript = Path(temp) / 'batch.bin'
            client = a.Sftp(dict(host='192.168.1.145', user='v8-ci-sftp'))
            # A real subprocess receives the batch bytes, like OpenSSH. Force
            # the cp1251 default observed on VM207 without requiring that OS.
            client.command = lambda: [sys.executable, '-c',
                'import pathlib,sys; pathlib.Path(sys.argv[1]).write_bytes(sys.stdin.buffer.read())',
                str(transcript)]
            command = 'put "C:/build/1024x640-Анализ.png" "/data/1024x640-Анализ.png"'
            with patch('subprocess._text_encoding', return_value='cp1251'):
                client.batch([command])
            self.assertEqual(transcript.read_bytes().replace(b'\r\n', b'\n'), (command + '\n').encode('utf-8'))

    def test_publish_summary_identifies_verified_files_and_source_checkout(self):
        with tempfile.TemporaryDirectory() as temp:
            summary = Path(temp) / 'summary.md'
            config = Path(temp) / 'config.json'
            config.write_text(json.dumps(dict(sftp={}, artifact_root=temp)))
            manifest = dict(identity=IDENTITY, path=a.namespace(IDENTITY),
                            files={'bin/v8-ci.exe': {}, 'reports/gui.trx': {}})
            with patch.dict(os.environ, GITHUB_STEP_SUMMARY=str(summary)), \
                 patch.object(sys, 'argv', ['artifacts.py', '--config', str(config), 'publish', '--target', 'musl', '--file', 'binary=unused']), \
                 patch.object(a, 'job_context', return_value=(IDENTITY, None, 'b' * 40)), \
                 patch.object(a.subprocess, 'run') as git, \
                 patch.object(a, 'publish_local', return_value=manifest), \
                 patch.object(a, 'Sftp') as sftp:
                git.return_value.stdout = 'b' * 40
                sftp.return_value.publish.return_value = manifest
                a.main()
            text = summary.read_text(encoding='utf-8')
            for value in ['bin/v8-ci.exe', 'reports/gui.trx', SHA, 'b' * 40, 'Kyrales/v8-ci', 'windows-gui', '201']:
                self.assertIn(value, text)

    def test_pr_event_utf8_with_legacy_windows_locale_preserves_source_and_merge_sha(self):
        with tempfile.TemporaryDirectory() as temp:
            event=Path(temp)/'event.json'
            event.write_text(json.dumps(dict(pull_request=dict(head=dict(sha=SHA)),body='Проверка 😀'),ensure_ascii=False),encoding='utf-8')
            # Model Windows' real cp1251 default while reading an actual UTF-8 file.
            class LegacyLocaleFile:
                def read_text(self, encoding=None):
                    return event.read_text(encoding=encoding or 'cp1251')
            env=dict(GITHUB_RUN_ID='100',GITHUB_RUN_ATTEMPT='1',GITHUB_SHA='b'*40,
                     GITHUB_EVENT_NAME='pull_request',GITHUB_EVENT_PATH=str(event),
                     RUNNER_NAME='linux145',GITHUB_JOB='image-runtime')
            with patch.dict(os.environ,env), patch('artifacts.Path',return_value=LegacyLocaleFile()), \
                 patch('controller.rpc',return_value=IDENTITY), patch('artifacts.os.name','posix'):
                identity,map_path,checkout=a.job_context(dict(socket='unused'),'musl')
            self.assertEqual(identity['sha'],SHA)
            self.assertEqual(checkout,'b'*40)

    def test_pr_source_and_merge_checkout_sha_are_distinct_and_both_checked(self):
        manifest=dict(identity=IDENTITY,path='data/Kyrales_v8-ci/windows-gui/100/1/201/musl',
                      checkout_sha='b'*40,files={'v8-ci':dict(size=1,sha256='c'*64)})
        a.validate_manifest(manifest,IDENTITY,'b'*40)
        with self.assertRaises(a.ArtifactError):
            a.validate_manifest(manifest,IDENTITY,'a'*40)
        with self.assertRaises(a.ArtifactError):
            a.validate_manifest(manifest,dict(IDENTITY,sha='d'*40),'b'*40)

    def test_session_pointer_uses_actual_job_not_queued_candidate(self):
        pointer = dict(runner_name='v8-ci-win-unique', identity=dict(IDENTITY, producer_job_id=222),
                       map_path='meta/maps/100-1-222.json')
        actual = a.validate_session_pointer(pointer, 'v8-ci-win-unique', 100, 1, SHA)
        self.assertEqual(actual['identity']['producer_job_id'], 222)
        for changed in [dict(runner_name='candidate-A'), dict(map_path='../candidate-A.json')]:
            with self.assertRaises(a.ArtifactError):
                a.validate_session_pointer(dict(pointer, **changed), 'v8-ci-win-unique', 100, 1, SHA)

    def test_missing_pointer_times_out_after_180_seconds(self):
        now = [0]
        def read():
            raise a.ArtifactError('not-yet-published')
        def sleep(seconds):
            now[0] += seconds
        with self.assertRaisesRegex(a.ArtifactError, 'session-map-timeout'):
            a.wait_session_pointer(read, clock=lambda: now[0], sleep=sleep)
        self.assertEqual(now[0], 180)

    def test_sftp_uses_only_pinned_key_auth_and_rejects_batch_injection(self):
        client = a.Sftp(dict(host='192.168.1.145', user='v8-ci-sftp',
                             identity_file='key', known_hosts='hosts'))
        command = client.command()
        self.assertIn('StrictHostKeyChecking=yes', command)
        self.assertIn('IdentityAgent=none', command)
        self.assertIn('BatchMode=yes', command)
        self.assertIn('IdentitiesOnly=yes', command)
        for path in ['data/a" b', 'data/a\nb', 'data/a\rb']:
            with self.assertRaises(a.ArtifactError):
                a.safe_parts(path)

    def test_failed_only_rerun_uses_same_run_previous_success(self):
        ref = a.resolve_input(100, SHA, 'musl', 2, [producer()])
        self.assertEqual(ref['producer_job_id'], 201)
        self.assertEqual(ref['run_attempt'], 1)

    def test_current_producer_blocks_old_success_until_complete(self):
        for status, conclusion in [('queued', None), ('in_progress', None), ('completed', 'failure')]:
            with self.subTest(status=status), self.assertRaises(a.ArtifactError):
                a.resolve_input(100, SHA, 'musl', 2, [producer(), producer(2, status=status, conclusion=conclusion)])

    def test_current_success_and_latest_prior_success_take_precedence(self):
        ref = a.resolve_input(100, SHA, 'musl', 3, [producer(), producer(2, producer_job_id=202)])
        self.assertEqual(ref['producer_job_id'], 202)

    def test_other_run_sha_target_or_repo_never_substitutes_input(self):
        for change in [dict(run_id=101), dict(sha='b'*40), dict(target='gnu'), dict(repository='other/repo')]:
            with self.subTest(change=change), self.assertRaises(a.ArtifactError):
                a.resolve_input(100, SHA, 'musl', 2, [producer(**change)])

    def test_duplicate_producer_is_ambiguous(self):
        with self.assertRaises(a.ArtifactError):
            a.resolve_input(100, SHA, 'musl', 1, [producer(), producer(producer_job_id=202)])

    def test_paths_reject_windows_and_posix_escapes(self):
        for path in ['../secret', '/etc/passwd', 'C:/secret', 'a\\b', 'a/../b', 'a//b', './a', 'a\x00b']:
            with self.subTest(path=path), self.assertRaises(a.ArtifactError):
                a.safe_parts(path)


@unittest.skipUnless(os.name == 'posix', 'fd-relative filesystem checks require Linux')
class VolumeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name) / 'volume'
        self.root.mkdir()
        (self.root / 'data').mkdir()
        self.source = Path(self.temp.name) / 'v8-ci'
        self.source.write_bytes(b'binary')
        # Only the mountpoint detection is external; all file operations are real.
        self.mount = patch('artifacts.require_volume', return_value=None)
        self.mount.start()

    def tearDown(self):
        self.mount.stop()
        self.temp.cleanup()

    def publish(self):
        return a.publish(self.root, IDENTITY, {'bin/v8-ci': self.source}, now=10)

    def test_shared_cleanup_terminal_ids_do_not_cross_namespaces(self):
        v8=self.publish()
        identity=dict(IDENTITY,repository='Kyrales/Merilo_1C')
        merilo=a.publish(self.root,identity,{'bin/merilo':self.source},now=10)
        self.assertEqual(a.cleanup(self.root,700000,set(),{201},dry_run=True)['removed'],[v8['path']])
        self.assertEqual(a.cleanup(self.root,700000,set(),{'Kyrales/Merilo_1C:201'},dry_run=True)['removed'],[merilo['path']])
        self.assertEqual(a.cleanup(self.root,700000,{merilo['path']},{'Kyrales/Merilo_1C:201'},dry_run=True)['removed'],[])

    def test_publish_verify_and_corruption_detection(self):
        manifest = self.publish()
        a.verify(self.root, manifest, SHA)
        (self.root / manifest['path'] / 'bin/v8-ci').write_bytes(b'wrong')
        with self.assertRaises(a.ArtifactError):
            a.verify(self.root, manifest, SHA)

    def test_deleted_manifest_requires_full_rerun(self):
        manifest = self.publish()
        (self.root / manifest['path'] / 'manifest.json').unlink()
        with self.assertRaisesRegex(a.ArtifactError, 'full-rerun-required'):
            a.verify(self.root, manifest, SHA)

    def test_symlink_in_storage_cannot_escape_volume(self):
        outside = Path(self.temp.name) / 'outside'
        outside.mkdir()
        (self.root / 'data' / 'Kyrales_v8-ci').symlink_to(outside, target_is_directory=True)
        with self.assertRaises(a.ArtifactError):
            self.publish()
        self.assertEqual(list(outside.iterdir()), [])

    def test_publication_preserves_group_access_with_restrictive_umask(self):
        previous = os.umask(0o077)
        try:
            manifest = self.publish()
        finally:
            os.umask(previous)
        base = self.root / manifest['path']
        for path in [base, base.parent, base / 'bin']:
            self.assertEqual(path.stat().st_mode & 0o777, 0o750)
        for path in [base / 'manifest.json', base / 'bin/v8-ci']:
            self.assertEqual(path.stat().st_mode & 0o777, 0o640)

    def test_symlink_source_is_not_uploaded(self):
        link = Path(self.temp.name) / 'link'
        link.symlink_to(self.source)
        with self.assertRaises(a.ArtifactError):
            a.publish(self.root, IDENTITY, {'binary': link})

    def test_enospc_or_crash_never_publishes_ready_manifest(self):
        for exception in [OSError(28, 'no space'), OSError(5, 'interrupted')]:
            with patch('artifacts.copy_file', side_effect=exception), self.assertRaises(a.ArtifactError):
                self.publish()
            self.assertFalse((self.root / a.namespace(IDENTITY) / 'manifest.json').exists())

    def test_cleanup_preserves_active_pins_and_recent_artifacts(self):
        manifest = self.publish()
        path = manifest['path']
        self.assertEqual(a.cleanup(self.root, 700000, {path}, {201}, dry_run=False)['removed'], [])
        self.assertEqual(a.cleanup(self.root, 700000, set(), set(), dry_run=False)['removed'], [])
        self.assertEqual(a.cleanup(self.root, 100, set(), {201}, dry_run=False)['removed'], [])
        self.assertEqual(a.cleanup(self.root, 700000, set(), {201}, dry_run=True)['removed'], [path])
        self.assertTrue((self.root / path).exists())
        self.assertEqual(a.cleanup(self.root, 700000, set(), {201}, dry_run=False)['removed'], [path])

    def test_cleanup_does_not_follow_replaced_directory_symlink(self):
        manifest = self.publish()
        directory = self.root / manifest['path']
        outside = Path(self.temp.name) / 'outside'
        directory.rename(outside)
        directory.symlink_to(outside, target_is_directory=True)
        a.cleanup(self.root, 700000, set(), {201}, dry_run=False)
        self.assertTrue((outside / 'bin/v8-ci').is_file())

    def test_missing_volume_fails_before_creating_files(self):
        with patch('artifacts.require_volume', side_effect=a.ArtifactError('mount-missing')):
            with self.assertRaises(a.ArtifactError):
                self.publish()
        self.assertEqual(list((self.root / 'data').iterdir()), [])


if __name__ == '__main__':
    unittest.main()
