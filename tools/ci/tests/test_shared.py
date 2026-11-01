import sys,unittest,json,tempfile,sqlite3
from contextlib import closing
from unittest.mock import Mock,patch
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
import controller as c
import artifacts as a

class SharedTests(unittest.TestCase):
 def test_namespace_and_input_collision(self):
  jobs=[dict(repository=r,workflow='release',run_id=1,run_attempt=1,producer_job_id=2,target='musl',sha='a'*40,status='completed',conclusion='success') for r in ('Kyrales/v8-ci','Kyrales/Sample_1C')]
  ref=a.resolve_input(1,'a'*40,'musl',1,jobs,repository='Kyrales/Sample_1C')
  self.assertTrue(ref['path'].startswith('data/Kyrales_Sample_1C/'))
 def test_repository_qualified_reconcile(self):
  runs=[dict(repository=r,id=1,run_attempt=1,status=s,trusted=True) for r,s in [('Kyrales/v8-ci','completed'),('Kyrales/Sample_1C','in_progress')]]
  state=c.new_state();state['leases']={'Kyrales/Sample_1C:1:1':dict(repository='Kyrales/Sample_1C',run_id=1,attempt=1)}
  c.reconcile(dict(complete=True,runs=runs,jobs=[],runners=[],vm='stopped'),state,0)
  self.assertEqual(len(state['leases']),1)
 def test_current_job_repository(self):
  job=dict(repository='Kyrales/Sample_1C',id=2,workflow='release',platform='linux',runner_name='sample',run_id=1,run_attempt=1,yaml_job='linux',target='musl',status='in_progress',sha='a'*40)
  with self.assertRaises(c.ControllerError):c.current_job([job],'sample',1,1,'linux','musl')
  self.assertEqual(c.current_job([job],'sample',1,1,'linux','musl',repository='Kyrales/Sample_1C')['repository'],'Kyrales/Sample_1C')
 def test_sample_trust_ref(self):
  g=c.Github(dict(repository='Kyrales/Sample_1C',jobs={}))
  raw=dict(repository=dict(full_name='Kyrales/Sample_1C',id=2),head_repository=dict(full_name='Kyrales/Sample_1C',id=2),event='push',head_branch='feature/unapproved',head_sha='a'*40)
  self.assertFalse(g.trusted(raw))
class SharedRuntimeTests(unittest.TestCase):
 def runtime(self,root):
  config=dict(mode='power',controller_uid=456,artifact_root=root,github=dict(repositories={r:{} for r in a.REPOSITORIES}),workers={'Kyrales/v8-ci':dict(uid=123,runner_name='v8-linux'),'Kyrales/Sample_1C':dict(uid=124,runner_name='sample-linux')})
  return c.Runtime(config,c.StateStore(str(Path(root)/'state.sqlite')),Mock(),Mock(),Mock())
 def test_rpc_peer_cannot_cross_repository_or_omit_sample(self):
  with tempfile.TemporaryDirectory() as root:
   runtime=self.runtime(root)
   runtime.snapshot=dict(complete=True,runs=[dict(repository=r,id=1,run_attempt=1,trusted=True,status='in_progress') for r in a.REPOSITORIES],jobs=[dict(repository=r,id=2,run_id=1,run_attempt=1,workflow='release',sha='a'*40,status='in_progress',platform='linux',yaml_job='linux',target='musl',runner_name=name) for r,name in [('Kyrales/v8-ci','v8-linux'),('Kyrales/Sample_1C','sample-linux')]])
   request=dict(operation='current-job',repository='Kyrales/Sample_1C',run_id=1,attempt=1,runner_name='sample-linux',yaml_job='linux',target='musl')
   with self.assertRaises(c.ControllerError):runtime.handle(request,123)
   self.assertEqual(runtime.handle(request,124)['repository'],'Kyrales/Sample_1C')
   del request['repository']
   with self.assertRaises(c.ControllerError):runtime.handle(request,124)
   request['runner_name']='v8-linux'
   self.assertEqual(runtime.handle(request,123)['repository'],'Kyrales/v8-ci')
   self.assertEqual(set(runtime.state['artifact_runs']),{1,'Kyrales/Sample_1C:1'})
 def test_session_selects_sample_registration(self):
  with tempfile.TemporaryDirectory() as root:
   runtime=self.runtime(root)
   github=c.SharedGithub(dict(repositories={r:dict(jobs={}) for r in a.REPOSITORIES}))
   observations={r:dict(complete=True,runs=[],jobs=[],runners=[]) for r in a.REPOSITORIES}
   repo='Kyrales/Sample_1C'
   observations[repo]=dict(complete=True,runs=[dict(id=1,run_attempt=1,status='in_progress',trusted=True)],jobs=[dict(id=2,run_id=1,run_attempt=1,status='queued',platform='windows',labels=['self-hosted','windows','x64','v8-ci-windows'],workflow='windows-gui',target='gui-win-x64',sha='a'*40,inputs=[])],runners=[])
   for r in a.REPOSITORIES:github.clients[r]=Mock(snapshot=Mock(return_value=observations[r]),registration_token=Mock(return_value='secret'))
   runtime.github=github
   runtime.proxmox.status.return_value='running'
   runtime.guest.status.return_value=dict(ready=True,listener_alive=False)
   with patch.object(c,'write_meta'):
    runtime.tick()
   self.assertEqual(runtime.state['session']['repository'],repo)
   github.clients[repo].registration_token.assert_called_once()
   github.clients['Kyrales/v8-ci'].registration_token.assert_not_called()
   self.assertEqual(runtime.guest.start_session.call_args.args[0]['repository'],repo)
 def test_incomplete_peer_snapshot_blocks_power_and_retention_proof(self):
  with tempfile.TemporaryDirectory() as root:
   runtime=self.runtime(root)
   runtime.state['idle_since']=0
   runtime.state['completed_jobs']=[2]
   runtime.github.snapshot.return_value=dict(complete=False,runs=[],jobs=[],runners=[])
   runtime.tick()
   self.assertEqual(runtime.state['phase'],'UNKNOWN')
   self.assertEqual(runtime.state['completed_jobs'],[2])
   runtime.proxmox.status.assert_not_called()
   with self.assertRaises(c.ControllerError):runtime.handle(dict(operation='cleanup',dry_run=True),0)
 def test_legacy_migration_keeps_all_records_and_backup(self):
  with tempfile.TemporaryDirectory() as root:
   path=str(Path(root)/'state.sqlite');store=c.StateStore(path)
   state=c.new_state();del state['schema_version']
   state.update(leases={'1:1':dict(run_id=1,attempt=1)},pins={'data/old':['1:1']},artifact_runs=[1],completed_jobs=[2],session=dict(runner_name='v8-ci-win-old',started_at=0))
   store.save(state);loaded=store.load(now=10)
   self.assertEqual(loaded['leases']['1:1']['repository'],'Kyrales/v8-ci')
   self.assertEqual(loaded['pins'],state['pins'])
   self.assertEqual(loaded['completed_jobs'],[2])
   self.assertEqual(loaded['session']['repository'],'Kyrales/v8-ci')
   with closing(sqlite3.connect(path+'.pre-shared.sqlite')) as db:
    self.assertEqual(json.loads(db.execute('SELECT value FROM state').fetchone()[0]),state)
   self.assertEqual(store.load()['schema_version'],2)
 def test_ambiguous_legacy_state_refused_without_rewrite(self):
  with tempfile.TemporaryDirectory() as root:
   store=c.StateStore(str(Path(root)/'state.sqlite'))
   state=c.new_state();del state['schema_version'];state['completed_jobs']=['Kyrales/Sample_1C:2'];store.save(state)
   with self.assertRaises(c.ControllerError):store.load()
   self.assertFalse(Path(store.path+'.pre-shared.sqlite').exists())
 def test_sample_terminal_does_not_retire_v8_lease_or_pin(self):
  state=c.new_state();state['leases']={'1:1':dict(run_id=1,attempt=1),'Kyrales/Sample_1C:1:1':dict(repository='Kyrales/Sample_1C',run_id=1,attempt=1)}
  runs=[dict(repository=r,id=1,run_attempt=1,status=status,trusted=True) for r,status in [('Kyrales/v8-ci','in_progress'),('Kyrales/Sample_1C','completed')]]
  c.reconcile(dict(complete=True,runs=runs,jobs=[],runners=[],vm='stopped'),state,0)
  self.assertEqual(set(state['leases']),{'1:1'})

class SharedTrustTests(unittest.TestCase):
 def setUp(self):
  self.g=c.Github(dict(repository='Kyrales/Sample_1C',jobs={}))
  self.raw=dict(repository=dict(full_name='Kyrales/Sample_1C',id=2),head_repository=dict(full_name='Kyrales/Sample_1C',id=2),event='workflow_dispatch',head_branch='feature/rules_code',head_sha='a'*40)
 def test_dispatch_requires_branch_ancestry(self):
  with patch.object(self.g.api,'request',side_effect=[dict(object=dict(type='commit',sha='b'*40)),dict(status='diverged')]):self.assertFalse(self.g.trusted(self.raw))
  with patch.object(self.g.api,'request',side_effect=[dict(object=dict(type='commit',sha='b'*40)),dict(status='ahead')]):self.assertTrue(self.g.trusted(self.raw))
  self.raw['head_branch']='feature/other'
  with patch.object(self.g.api,'request') as api:
   self.assertFalse(self.g.trusted(self.raw));api.assert_not_called()
 def test_pr_requires_same_repo_and_main_base(self):
  self.raw.update(event='pull_request',pull_requests=[dict(head=dict(repo=dict(id=2)),base=dict(repo=dict(id=2),ref='main'))])
  self.assertTrue(self.g.trusted(self.raw))
  self.raw['pull_requests'][0]['base']['ref']='feature/rules_code'
  self.assertFalse(self.g.trusted(self.raw))
  self.raw['pull_requests'][0]['base']['ref']='main';self.raw['pull_requests'][0]['head']['repo']['id']=3
  self.assertFalse(self.g.trusted(self.raw))
 def test_tag_exact_sha_and_main_ancestry(self):
  self.raw.update(event='push',head_branch='v0.10.2')
  with patch.object(self.g.api,'request',side_effect=[dict(object=dict(type='commit',sha='a'*40)),dict(object=dict(type='commit',sha='a'*40))]):self.assertTrue(self.g.trusted(self.raw))
  with patch.object(self.g.api,'request',return_value=dict(object=dict(type='commit',sha='b'*40))):self.assertFalse(self.g.trusted(self.raw))
  with patch.object(self.g.api,'request',side_effect=[dict(object=dict(type='commit',sha='a'*40)),dict(object=dict(type='commit',sha='b'*40)),dict(status='diverged')]):self.assertFalse(self.g.trusted(self.raw))

class QueueOrderingTests(unittest.TestCase):
 def observation(self):
  runs=[dict(repository=r,id=1,run_attempt=1,status='in_progress',trusted=True) for r in a.REPOSITORIES]
  jobs=[dict(repository=r,id=2,run_id=1,run_attempt=1,status='queued',platform='windows',labels=['self-hosted','windows','x64','v8-ci-windows'],created_at=timestamp) for r,timestamp in [('Kyrales/v8-ci','2026-10-31T10:01:00Z'),('Kyrales/Sample_1C','2026-10-31T10:00:00Z')]]
  return dict(runs=runs,jobs=jobs)
 def test_oldest_job_wins_across_repository_and_array_order(self):
  snapshot=self.observation()
  for jobs in (snapshot['jobs'],list(reversed(snapshot['jobs']))):
   ordered=c.queued_windows(dict(snapshot,jobs=jobs))
   self.assertEqual(ordered[0]['repository'],'Kyrales/Sample_1C')
 def test_equal_instants_have_stable_repository_and_job_tie_break(self):
  snapshot=self.observation();snapshot['jobs'][1]['created_at']='2026-10-31T11:01:00+01:00'
  first=c.queued_windows(snapshot)
  second=c.queued_windows(dict(snapshot,jobs=list(reversed(snapshot['jobs']))))
  self.assertEqual(first,second)
  self.assertEqual(first[0]['repository'],'Kyrales/Sample_1C')
 def test_shared_snapshot_preserves_job_time_then_run_fallback_and_fails_without_both(self):
  config=dict(repository='Kyrales/Sample_1C',require_queue_timestamps=True,jobs={'windows-gui':{'verify':[dict(name='verify',platform='windows',target='gui-win-x64',inputs=[])]}})
  github=c.Github(config)
  raw=dict(id=1,path='.github/workflows/windows-gui.yml',run_attempt=1,status='in_progress',head_sha='a'*40,created_at='2026-10-31T10:00:00Z')
  raw_job=dict(id=2,name='verify',run_attempt=1,status='queued',conclusion=None,labels=['self-hosted','windows','x64','v8-ci-windows'])
  def observe():
   pages=[[raw],[],[],[],[],[raw_job],[]]
   with patch.object(c,'paginated',side_effect=pages),patch.object(github,'trusted',return_value=True):return github.snapshot()
  fallback=observe()
  self.assertTrue(fallback['complete'])
  self.assertEqual(fallback['jobs'][0]['created_at'],raw['created_at'])
  raw_job['created_at']='2026-10-31T10:02:00Z'
  self.assertEqual(observe()['jobs'][0]['created_at'],raw_job['created_at'])
  del raw['created_at'];del raw_job['created_at']
  self.assertFalse(observe()['complete'])
 def test_active_session_is_never_preempted_by_older_queued_job(self):
  snapshot=self.observation();snapshot.update(complete=True,vm='running',guest=dict(ready=True,listener_alive=True),runners=[])
  state=c.new_state();state['session']=dict(repository='Kyrales/v8-ci',runner_name='v8-ci-win-live',job_id=None,started_at=0)
  self.assertEqual(c.reconcile(snapshot,state,10),[])
  self.assertEqual(state['session']['repository'],'Kyrales/v8-ci')

if __name__=='__main__':unittest.main()
