"""Publication is a controller operation, never a producer-owned rename."""
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import stat
import sys
import tempfile
import signal
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import artifacts as a
import controller as c

IDENTITY = dict(repository='Kyrales/v8-ci', workflow='release', run_id=101,
                run_attempt=1, producer_job_id=201, target='musl', sha='a'*40)
UPLOAD = 'b'*32


@unittest.skipUnless(os.name == 'posix', 'real descriptor-relative Linux filesystem')
class PublicationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.stage = self.root / 'staging/Kyrales_v8-ci' / UPLOAD
        self.stage.mkdir(parents=True)
        self.source = self.stage / 'binary'
        self.source.write_bytes(b'original')
        self.mount = patch.object(a, 'require_volume')
        self.mount.start()

    def tearDown(self):
        self.mount.stop()
        self.temp.cleanup()

    def commit(self, **kwargs):
        return a.commit_staged(self.root, IDENTITY, UPLOAD, ['binary'], checkout_sha='a'*40, **kwargs)

    def test_final_is_new_inode_and_held_staging_fd_cannot_change_it(self):
        with self.source.open('r+b') as retained:
            manifest = self.commit()
            output = self.root / manifest['path'] / 'binary'
            self.assertNotEqual(self.source.stat().st_ino, output.stat().st_ino)
            retained.write(b'TAMPERED')
            retained.flush()
            self.assertEqual(output.read_bytes(), b'original')
        self.assertEqual(manifest['files']['binary']['sha256'], hashlib.sha256(b'original').hexdigest())
        for item in [output, output.parent / 'manifest.json', output.parent, output.parent.parent]:
            self.assertEqual(stat.S_IMODE(item.stat().st_mode) & 0o022, 0)

    def test_cannot_replace_existing_final_even_with_new_manifest(self):
        first = self.commit()
        self.source.write_bytes(b'replacement')
        other = self.stage.with_name('c'*32)
        self.stage.rename(other)
        with self.assertRaises(a.ArtifactError):
            a.commit_staged(self.root, IDENTITY, 'c'*32, ['binary'], checkout_sha='a'*40)
        self.assertEqual((self.root / first['path'] / 'binary').read_bytes(), b'original')

    def test_retry_after_lost_response_returns_original_committed_bytes(self):
        first = self.commit()
        self.source.write_bytes(b'replacement')
        self.assertEqual(self.commit(), first)

    def test_legacy_manifest_without_receipt_is_rejected_even_with_valid_hash(self):
        manifest = self.commit()
        (self.root / a.receipt_path(IDENTITY)).unlink()
        with self.assertRaisesRegex(a.ArtifactError, 'full-rerun-required'):
            a.verify(self.root, manifest, IDENTITY['sha'])

    def test_linked_parent_and_hardlinked_file_are_rejected(self):
        linked = self.stage / 'parent'
        linked.symlink_to(self.stage, target_is_directory=True)
        with self.assertRaises(a.ArtifactError):
            a.commit_staged(self.root, IDENTITY, UPLOAD, ['parent/binary'], checkout_sha='a'*40)
        os.link(self.source, self.stage / 'hardlink')
        with self.assertRaises(a.ArtifactError):
            self.commit()

    def test_special_file_and_client_manifest_and_duplicate_names_are_rejected(self):
        os.mkfifo(self.stage / 'fifo')
        for names in [['fifo'], ['manifest.json'], ['request.json'], ['request.partial'], ['binary', 'binary'], ['../binary']]:
            with self.subTest(names=names), self.assertRaises(a.ArtifactError):
                a.commit_staged(self.root, IDENTITY, UPLOAD, names, checkout_sha='a'*40)

    def test_fifo_request_is_rejected_without_waiting_for_a_writer(self):
        os.mkfifo(self.stage/'request.json')
        def timed_out(*_): raise TimeoutError('controller blocked on producer FIFO')
        previous=signal.signal(signal.SIGALRM,timed_out)
        signal.alarm(1)
        try:
            with a.directory(self.root,['staging','Kyrales_v8-ci',UPLOAD]) as fd:
                with self.assertRaises(a.ArtifactError): a.read_json(fd,'request.json')
        finally:
            signal.alarm(0);signal.signal(signal.SIGALRM,previous)

    def test_repository_has_no_fallback_to_another_staging(self):
        with self.assertRaises(a.ArtifactError):
            a.commit_staged(self.root, dict(IDENTITY, repository='Kyrales/Merilo_1C'),
                            UPLOAD, ['binary'], checkout_sha='a'*40)

    @unittest.skipUnless(os.geteuid()==0, 'real migration ownership requires root')
    def test_migration_preserves_paths_copies_inode_and_marks_legacy_unverified(self):
        spec=importlib.util.spec_from_file_location('migrate_artifacts',Path(a.__file__).with_name('migrate-artifacts.py'))
        migration=importlib.util.module_from_spec(spec); spec.loader.exec_module(migration)
        manifest=self.commit()
        old=self.root/manifest['path']/'binary'
        old_inode=old.stat().st_ino
        with old.open('r+b') as retained:
            result=migration.migrate(self.root,uid=999,gid=987)
            protected=self.root/manifest['path']/'binary'
            retained.write(b'tampered'); retained.flush()
            self.assertEqual(protected.read_bytes(),b'original')
            self.assertNotEqual(protected.stat().st_ino,old_inode)
            self.assertEqual(protected.stat().st_uid,999)
            with a.directory(self.root,a.safe_parts(manifest['path'])) as parent:
                copied=a.read_json(parent,'manifest.json')
            self.assertTrue(copied['legacy_unverified'])
            self.assertEqual(copied['created'],manifest['created'])
            self.assertEqual((self.root/result['legacy_backup']).stat().st_mode & 0o777,0o700)
            self.assertTrue(migration.migrate(self.root,uid=999,gid=987)['already_applied'])

    @unittest.skipUnless(os.geteuid()==0, 'real migration ownership requires root')
    def test_migration_preserves_embedded_application_manifest_as_bytes(self):
        spec=importlib.util.spec_from_file_location('migration',Path(a.__file__).with_name('migrate-artifacts.py'))
        migration=importlib.util.module_from_spec(spec); spec.loader.exec_module(migration)
        nested=self.stage/'nested'; nested.mkdir()
        payload=b'{"application":"GUI smoke manifest"}'
        (nested/'manifest.json').write_bytes(payload)
        manifest=a.commit_staged(self.root,IDENTITY,UPLOAD,['nested/manifest.json'],checkout_sha='a'*40)
        migration.migrate(self.root,uid=999,gid=987)
        self.assertEqual((self.root/manifest['path']/'nested/manifest.json').read_bytes(),payload)

    def test_staging_cleanup_keeps_active_project_and_recent_responses(self):
        responses=self.root/'responses/Kyrales_v8-ci'; responses.mkdir(parents=True)
        old=10
        os.utime(self.stage,(old,old))
        self.assertEqual(a.cleanup_staging(self.root,700000,{IDENTITY['repository']},dry_run=False),[])
        reply=responses/(UPLOAD+'.json'); reply.write_text('{}'); os.utime(reply,(699999,699999))
        self.assertEqual(a.cleanup_staging(self.root,700000,set(),dry_run=False),[])
        os.utime(reply,(old,old))
        removed=a.cleanup_staging(self.root,700000,set(),dry_run=True)
        self.assertEqual(len(removed),1); self.assertTrue(self.stage.exists())
        self.assertEqual(a.cleanup_staging(self.root,700000,set(),dry_run=False),removed)
        self.assertFalse(self.stage.exists()); self.assertFalse(reply.exists())


class AuthorizationTests(unittest.TestCase):
    def test_windows_inbox_binds_repository_and_job_before_publication(self):
        with tempfile.TemporaryDirectory() as root, patch.object(a,'require_volume'):
            root=Path(root)
            config=dict(mode='power',controller_uid=999,worker_uid=123,linux_runner_name='linux',artifact_root=str(root))
            runtime=c.Runtime(config,c.StateStore(str(root/'state.sqlite')),Mock(),Mock(),Mock())
            runtime.state['session']=dict(repository=IDENTITY['repository'],job_id=201,runner_name='v8-ci-win-test')
            runtime.snapshot_time=c.time.monotonic()
            runtime.snapshot=dict(complete=True,runs=[dict(id=101,run_attempt=1,trusted=True)],
                                  jobs=[dict(id=201,run_id=101,run_attempt=1,status='in_progress',
                                             platform='windows',runner_name='v8-ci-win-test',
                                             workflow='release',target='musl',sha='a'*40)])
            request=a.publication_request(IDENTITY,UPLOAD,['binary'],'a'*40)
            for slug in a.REPOSITORIES.values():
                (root/'staging'/slug).mkdir(parents=True)
                (root/'responses'/slug).mkdir(parents=True)
            inbox=root/'staging/Kyrales_v8-ci'/UPLOAD; inbox.mkdir()
            (inbox/'request.json').write_text(json.dumps(dict(request,repository='Kyrales/Merilo_1C')))
            with patch.object(a,'commit_staged') as commit:
                runtime.process_publications()
                commit.assert_not_called()
            self.assertIn('error',json.loads((root/'responses/Kyrales_v8-ci'/(UPLOAD+'.json')).read_text()))
            other='c'*32
            inbox=root/'staging/Kyrales_v8-ci'/other; inbox.mkdir()
            (inbox/'request.json').write_text(json.dumps(dict(request,upload=other)))
            with patch.object(a,'commit_staged',return_value={'path':'committed'}) as commit:
                runtime.snapshot['complete']=False; runtime.process_publications(); commit.assert_not_called()
                runtime.snapshot['complete']=True; runtime.process_publications(); commit.assert_called_once()
            self.assertEqual(json.loads((root/'responses/Kyrales_v8-ci'/(other+'.json')).read_text()),{'path':'committed'})

    @unittest.skipUnless(os.name=='posix' and hasattr(os,'geteuid') and os.geteuid()==0, 'real Linux UID checks')
    def test_real_build_uids_cannot_change_final_file_manifest_or_parent(self):
        with tempfile.TemporaryDirectory() as root, patch.object(a,'require_volume'):
            root=Path(root); root.chmod(0o755)
            data=root/'data'; data.mkdir(); os.chown(data,999,2003); data.chmod(0o2750)
            meta=root/'meta'; meta.mkdir(); os.chown(meta,999,2003); meta.chmod(0o2750)
            (root/'staging').mkdir(mode=0o755)
            for slug,gid in [('Kyrales_v8-ci',2001),('Kyrales_Merilo_1C',2002)]:
                project=root/'staging'/slug; project.mkdir(); os.chown(project,999,gid); project.chmod(0o2770)
            stage=root/'staging/Kyrales_v8-ci'/UPLOAD; stage.mkdir(); os.chown(stage,1001,2001); stage.chmod(0o2770)
            source=stage/'binary'; source.write_bytes(b'original'); os.chown(source,1001,2001); source.chmod(0o640)
            def run_as(uid,gid,action):
                pid=os.fork()
                if pid==0:
                    try:
                        os.setgroups([gid,2003]); os.setgid(gid); os.setuid(uid)
                        action(); os._exit(0)
                    except BaseException:
                        os._exit(1)
                _,status=os.waitpid(pid,0)
                self.assertEqual(os.waitstatus_to_exitcode(status),0)
            # A controller's supplementary project groups grant staging reads.
            pid=os.fork()
            if pid==0:
                try:
                    os.setgroups([2001,2002,2003]); os.setgid(2003); os.setuid(999)
                    a.commit_staged(root,IDENTITY,UPLOAD,['binary'],checkout_sha=IDENTITY['sha']); os._exit(0)
                except BaseException:
                    import traceback
                    traceback.print_exc()
                    os._exit(1)
            self.assertEqual(os.waitstatus_to_exitcode(os.waitpid(pid,0)[1]),0)
            final=root/a.namespace(IDENTITY)
            for uid,gid,own,other in [(1001,2001,'Kyrales_v8-ci','Kyrales_Merilo_1C'),(1002,2002,'Kyrales_Merilo_1C','Kyrales_v8-ci')]:
                def attack():
                    for action in [lambda:(final/'binary').write_bytes(b'attack'),
                                   lambda:(final/'manifest.json').write_text('{}'),
                                   lambda:final.rename(final.with_name('replaced')),
                                   lambda:(final.parent/'sibling').mkdir(),
                                   lambda:(root/'staging'/other/'intrusion').write_bytes(b'x')]:
                        try: action()
                        except PermissionError: pass
                        else: raise AssertionError('write unexpectedly allowed')
                    (root/'staging'/own/'own-upload').write_bytes(b'allowed')
                run_as(uid,gid,attack)
            self.assertEqual((final/'binary').read_bytes(),b'original')

    def test_local_helper_never_publishes_final_directly(self):
        with tempfile.TemporaryDirectory() as root, patch.object(a,'require_volume'), patch('controller.rpc') as rpc:
            stage = Path(root)/'staging/Kyrales_v8-ci'
            stage.mkdir(parents=True)
            source = Path(root)/'binary'
            source.write_bytes(b'build')
            rpc.return_value={'path':'committed'}
            result=a.publish_local(dict(artifact_root=root,socket='test'),IDENTITY,{'binary':source},'a'*40)
            self.assertEqual(result,{'path':'committed'})
            self.assertFalse((Path(root)/'data').exists())
            self.assertEqual(rpc.call_args.args[1]['operation'],'commit-artifacts')

    def test_cargo_hardlinked_output_is_copied_to_a_single_link_staging_inode(self):
        with tempfile.TemporaryDirectory() as root, patch.object(a,'require_volume'), patch('controller.rpc') as rpc:
            stage=Path(root)/'staging/Kyrales_v8-ci';stage.mkdir(parents=True)
            source=Path(root)/'binary';source.write_bytes(b'cargo output')
            os.link(source,Path(root)/'deps-binary')
            a.publish_local(dict(artifact_root=root,socket='test'),IDENTITY,{'binary':source},'a'*40)
            staged=next(stage.glob('*/binary'))
            self.assertEqual(staged.read_bytes(),b'cargo output')
            self.assertEqual(staged.stat().st_nlink,1)
            self.assertNotEqual(staged.stat().st_ino,source.stat().st_ino)

    def test_windows_fetch_rejects_legacy_even_with_old_valid_map(self):
        manifest=dict(identity=IDENTITY,path=a.namespace(IDENTITY),checkout_sha='a'*40,
                      files={'binary':dict(size=1,sha256='b'*64)})
        client=a.Sftp(dict(host='192.168.1.145',user='v8-ci-sftp'))
        client.get_json=Mock(side_effect=[manifest,{'path':manifest['path'],'manifest_sha256':'0'*64}])
        with tempfile.TemporaryDirectory() as target,self.assertRaises(a.ArtifactError):
            client.fetch(dict(IDENTITY,path=a.namespace(IDENTITY)),IDENTITY['sha'],target)

    def test_commit_requires_matching_peer_live_job_and_full_snapshot(self):
        with tempfile.TemporaryDirectory() as root:
            config = dict(mode='observe', worker_uid=123, controller_uid=456,
                          linux_runner_name='linux-runner', artifact_root=root)
            runtime = c.Runtime(config, c.StateStore(str(Path(root)/'state.sqlite')), Mock(), Mock(), Mock())
            run = dict(id=101,run_attempt=1,status='in_progress',trusted=True,sha='a'*40)
            job = dict(id=201,run_id=101,run_attempt=1,status='in_progress',platform='linux',
                       runner_name='linux-runner',workflow='release',target='musl',sha='a'*40)
            runtime.snapshot = dict(complete=True,runs=[run],jobs=[job])
            runtime.snapshot_time = c.time.monotonic()
            request = dict(operation='commit-artifacts',repository=IDENTITY['repository'],run_id=101,
                           attempt=1,producer_job_id=201,target='musl',upload=UPLOAD,
                           files=['binary'],checkout_sha='a'*40)
            with patch.object(a,'commit_staged',return_value={'path':'ok'}) as commit:
                self.assertEqual(runtime.handle(request,123),{'path':'ok'})
                commit.assert_called_once()
                for uid,changes in [(124,{}),(123,{'repository':'Kyrales/Merilo_1C'}),
                                    (123,{'producer_job_id':202}),(123,{'target':'windows-msvc'}),
                                    (123,{'checkout_sha':'not-a-sha'})]:
                    with self.subTest(uid=uid,changes=changes), self.assertRaises((c.ControllerError,a.ArtifactError)):
                        runtime.handle(dict(request,**changes),uid)
                runtime.snapshot['complete'] = False
                with self.assertRaises(c.ControllerError):
                    runtime.handle(request,123)


if __name__ == '__main__':
    unittest.main()
