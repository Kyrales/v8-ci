"""Catch unsafe power decisions and wrong REST job attribution."""
import importlib.util
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
import ssl
import urllib.error
import subprocess
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
if importlib.util.find_spec('controller') is None:
    raise AssertionError('Controller implementation is missing')
import controller as c

SHA = 'a' * 40


def snapshot(**changes):
    result = dict(complete=True, runs=[], jobs=[], runners=[], vm='running', power_task_done=True,
                  guest=dict(ready=True, toolchain_ok=True, listener_alive=False, session_id=None, boot_id='boot1'))
    result.update(changes)
    return result


def run(run_id=100, attempt=1, status='in_progress', trusted=True):
    return dict(id=run_id, run_attempt=attempt, status=status, trusted=trusted, sha=SHA, workflow='windows-gui')


def job(job_id=201, run_id=100, attempt=1, **changes):
    result = dict(id=job_id, run_id=run_id, run_attempt=attempt, status='queued', platform='windows',
                  labels=['self-hosted','Windows','X64','v8-ci-windows'], runner_name=None,
                  target='gui-win-x64', yaml_job='verify', workflow='windows-gui', sha=SHA)
    result.update(changes)
    return result


class PowerTests(unittest.TestCase):
    def test_artifact_terminal_proof_survives_finished_run_and_restart(self):
        with tempfile.TemporaryDirectory() as temporary:
            store=c.StateStore(str(Path(temporary)/'state.sqlite'))
            config=dict(mode='observe',worker_uid=123,controller_uid=456,
                        linux_runner_name='linux-runner',artifact_root=temporary)
            tracked_calls=[]
            observations=[snapshot(runs=[run(status='completed')],
                                   jobs=[job(platform='linux',status='completed')]),snapshot()]
            def observe(tracked):
                tracked_calls.append(set(tracked))
                return observations.pop(0)
            github=SimpleNamespace(snapshot=observe)
            runtime=c.Runtime(config,store,github,SimpleNamespace(status=lambda:'stopped'),None)
            runtime.snapshot=snapshot(runs=[run()],jobs=[job(platform='linux',status='in_progress',
                runner_name='linux-runner',yaml_job='image-runtime',target='musl')])
            identity=runtime.handle(dict(operation='current-job',run_id=100,attempt=1,
                runner_name='linux-runner',yaml_job='image-runtime',target='musl'),123)
            self.assertEqual(identity['producer_job_id'],201)
            runtime.tick()
            self.assertIn(100,tracked_calls[0])
            runtime.tick()
            restored=store.load()
            self.assertIn(201,restored['completed_jobs'])
            self.assertNotIn(100,restored['artifact_runs'])
            self.assertEqual(restored['leases'],{})
            restarted=c.Runtime(config,store,github,None,None)
            restarted.snapshot=snapshot()
            with patch.object(c.artifacts,'cleanup',return_value=dict(removed=[],dry_run=True)) as cleanup:
                restarted.handle(dict(operation='cleanup',dry_run=True),0)
                self.assertEqual(cleanup.call_args.args[3],{201})

    def test_app_token_requests_read_only_contents_and_single_repo(self):
        github=c.Github(dict(client_id='app',private_key='unused',installation_id=1,jobs={}))
        permissions=dict(actions='read',administration='write',metadata='read',contents='read')
        with patch.object(github.app_api,'request',return_value=dict(token='test',permissions=permissions)) as request:
            self.assertEqual(github.token(),'test')
            self.assertEqual(request.call_args.args[2],dict(repositories=['v8-ci'],permissions=permissions))

    def test_idle_900_seconds_required_and_rechecked(self):
        state = c.new_state()
        self.assertEqual(c.reconcile(snapshot(), state, 0), [])
        self.assertEqual(c.reconcile(snapshot(), state, 899), [])
        self.assertEqual(c.reconcile(snapshot(), state, 900), ['shutdown'])

    def test_api_unknown_guest_unknown_or_live_listener_never_shutdown(self):
        for observation in [dict(complete=False), dict(guest=None),
                            dict(guest=dict(ready=True, listener_alive=None)),
                            dict(guest=dict(ready=True, listener_alive=True))]:
            state=c.new_state(); state['idle_since']=0
            self.assertNotIn('shutdown', c.reconcile(snapshot(**observation), state, 1000))

    def test_failed_only_rerun_reconstitutes_lease_and_starts_off_vm(self):
        state=c.new_state()
        actions=c.reconcile(snapshot(vm='stopped', runs=[run(attempt=2)], jobs=[job(attempt=2)]), state, 0)
        self.assertEqual(actions, ['start'])
        self.assertIn('100:2', state['leases'])

    def test_two_runs_keep_vm_until_both_terminal(self):
        state=c.new_state()
        state['leases']={'100:1':dict(run_id=100,attempt=1), '101:1':dict(run_id=101,attempt=1)}
        c.reconcile(snapshot(runs=[run(status='completed'),run(101)]),state,1000)
        self.assertNotIn('100:1',state['leases'])
        self.assertIn('101:1',state['leases'])
        self.assertIsNone(state['idle_since'])

    def test_new_demand_during_shutdown_waits_then_restarts(self):
        state=c.new_state(); state['power_task']='shutdown'; state['phase']='SHUTTING_DOWN'
        observations=dict(runs=[run()],jobs=[job()],power_task_done=False)
        self.assertEqual(c.reconcile(snapshot(**observations),state,10),[])
        self.assertEqual(c.reconcile(snapshot(**dict(observations,vm='stopped',power_task_done=True)),state,20),['start'])

    def test_session_binds_actual_job_b_then_requires_exit_and_terminal(self):
        state=c.new_state(); state['session']=dict(id='s',runner_name='v8-ci-win-s',started_at=0,job_id=None)
        actual=job(222,status='in_progress',runner_name='v8-ci-win-s')
        guest=dict(ready=True,listener_alive=True,session_id='s')
        self.assertEqual(c.reconcile(snapshot(runs=[run()],jobs=[actual],guest=guest),state,5),[])
        self.assertEqual(state['session']['job_id'],222)
        self.assertEqual(state['session'].get('run_id'),100)
        actual['status']='completed'
        self.assertEqual(c.reconcile(snapshot(runs=[run(status='completed')],jobs=[actual],guest=guest),state,1000),[])
        self.assertIsNotNone(state['session'])
        guest['listener_alive']=False
        c.reconcile(snapshot(runs=[run(status='completed')],jobs=[actual],guest=guest),state,1001)
        self.assertIsNone(state['session'])
        self.assertNotIn('shutdown', c.reconcile(snapshot(),state,1900))
        self.assertEqual(c.reconcile(snapshot(),state,1901),['shutdown'])

    def test_cancelled_unassigned_listener_is_left_on(self):
        state=c.new_state();state['session']=dict(id='s',runner_name='v8-ci-win-s',started_at=0,job_id=None)
        self.assertEqual(c.reconcile(snapshot(),state,1000),[])
        self.assertIn('session',state['diagnostic'])
        self.assertIsNotNone(state['session'])

    def test_online_timeout_keeps_demand_and_does_not_duplicate_session(self):
        state=c.new_state(); state['session']=dict(id='s',runner_name='v8-ci-win-s',started_at=0,job_id=None)
        state['leases']={'100:1':dict(run_id=100,attempt=1)}
        guest=dict(ready=True,listener_alive=True,session_id='s')
        self.assertEqual(c.reconcile(snapshot(runs=[run()],jobs=[job()],guest=guest),state,301),[])
        self.assertEqual(state['diagnostic'],'runner-online-timeout')
        self.assertIn('100:1',state['leases'])

    def test_startup_timeout_never_hard_stops(self):
        state=c.new_state();state['boot_since']=0
        state['leases']={'100:1':dict(run_id=100,attempt=1)}
        self.assertEqual(c.reconcile(snapshot(runs=[run()],guest=None),state,901),[])
        self.assertEqual(state['diagnostic'],'guest-startup-timeout')

    def test_ready_queued_job_starts_one_session_but_untrusted_never_does(self):
        for trusted in [True,False]:
            state=c.new_state()
            actions=c.reconcile(snapshot(runs=[run(trusted=trusted)],jobs=[job()]),state,0)
            self.assertEqual(actions,['start-session'] if trusted else [])

    def test_restart_sqlite_resets_idle_and_keeps_session_lease_and_pins(self):
        with tempfile.TemporaryDirectory() as temp:
            store=c.StateStore(Path(temp)/'state.db')
            state=c.new_state();state['idle_since']=1;state['maintenance']=True
            state['leases']={'100:1':dict(run_id=100,attempt=1)}
            state['pins']={'data/input':['100:1']}
            state['session']=dict(id='s',runner_name='v8-ci-win-s',started_at=1,job_id=222)
            store.save(state)
            loaded=store.load(now=2000)
            self.assertIsNone(loaded['idle_since'])
            self.assertEqual(loaded['session']['job_id'],222)
            self.assertEqual(loaded['leases'],state['leases'])
            self.assertEqual(loaded['pins'],state['pins'])
            self.assertTrue(loaded['maintenance'])

    def test_maintenance_and_clock_reversal_reset_idle(self):
        state=c.new_state();state['maintenance']=True
        self.assertEqual(c.reconcile(snapshot(),state,9999),[])
        state['maintenance']=False
        c.reconcile(snapshot(),state,10000)
        c.reconcile(snapshot(),state,1)
        self.assertEqual(c.reconcile(snapshot(),state,900),[])


class PowerRecoveryTests(unittest.TestCase):
    def test_lost_power_response_recovers_after_restart_and_rechecks_demand(self):
        for action in ('start', 'shutdown'):
            for accepted in (False, True):
                with self.subTest(action=action, accepted=accepted), tempfile.TemporaryDirectory() as temp:
                    store=c.StateStore(Path(temp)/'state.db')
                    github=Mock()
                    github.snapshot.return_value=snapshot(runs=[run()] if action=='start' else [])
                    proxmox=Mock()
                    proxmox.status.return_value='stopped' if action=='start' else 'running'
                    getattr(proxmox,action).side_effect=[c.ControllerError('lost-response'),'retry-upid']
                    proxmox.power_idle.return_value=not accepted
                    guest=Mock()
                    guest.status.return_value=snapshot()['guest']
                    runtime=c.Runtime(dict(mode='power'),store,github,proxmox,guest)
                    if action=='start':
                        runtime.state['leases']={'100:1':dict(run_id=100,attempt=1)}
                    else:
                        runtime.state['idle_since']=0
                    with patch.object(c.time,'monotonic',return_value=1000):
                        runtime.tick()
                    self.assertEqual(getattr(proxmox,action).call_count,1)
                    self.assertEqual(store.load()['power_task'],action)
                    # Restart with the exact durable state left by the failed request.
                    runtime=c.Runtime(dict(mode='power'),store,github,proxmox,guest)
                    if accepted:
                        # A submitted operation must not be duplicated, even if the
                        # target VM state is already visible before its task exits.
                        proxmox.status.return_value='running' if action=='start' else 'stopped'
                        with patch.object(c.time,'monotonic',return_value=1060):
                            runtime.tick()
                        self.assertEqual(getattr(proxmox,action).call_count,1)
                        self.assertEqual(runtime.state['power_task'],action)
                    proxmox.power_idle.return_value=True
                    with patch.object(c.time,'monotonic',return_value=1120):
                        runtime.tick()
                    if action=='start' and not accepted:
                        self.assertEqual(proxmox.start.call_count,2)
                        self.assertEqual(runtime.state['power_upid'],'retry-upid')
                    else:
                        self.assertIsNone(runtime.state['power_task'])
                        self.assertEqual(getattr(proxmox,action).call_count,1)
                    if action=='shutdown' and not accepted:
                        self.assertEqual(runtime.state['idle_since'],1120)
                        with patch.object(c.time,'monotonic',return_value=2019):
                            runtime.tick()
                        self.assertEqual(proxmox.shutdown.call_count,1)
                        with patch.object(c.time,'monotonic',return_value=2020):
                            runtime.tick()
                        self.assertEqual(proxmox.shutdown.call_count,2)

    def test_unknown_tasks_keep_pending_operation_and_prohibit_actions(self):
        with tempfile.TemporaryDirectory() as temp:
            proxmox=Mock()
            proxmox.status.return_value='running'
            proxmox.power_idle.side_effect=c.ControllerError('api-unavailable')
            github=Mock()
            github.snapshot.return_value=snapshot()
            guest=Mock()
            runtime=c.Runtime(dict(mode='power'),c.StateStore(Path(temp)/'state.db'),github,proxmox,guest)
            runtime.state.update(power_task='shutdown',idle_since=0)
            runtime.tick()
            self.assertEqual(runtime.state['phase'],'UNKNOWN')
            self.assertEqual(runtime.state['power_task'],'shutdown')
            proxmox.start.assert_not_called()
            proxmox.shutdown.assert_not_called()
            guest.start_session.assert_not_called()

    def test_terminal_shutdown_rechecks_new_demand_instead_of_waiting_forever(self):
        state=c.new_state()
        state.update(power_task='shutdown',power_upid='finished-upid')
        self.assertEqual(c.reconcile(snapshot(runs=[run()],jobs=[job()]),state,1000),['start-session'])
        self.assertIsNone(state['power_task'])

    def test_completed_shutdown_does_not_leave_its_upid_on_a_failed_start(self):
        with tempfile.TemporaryDirectory() as temp:
            proxmox=Mock()
            proxmox.status.return_value='stopped'
            proxmox.task_done.return_value=True
            proxmox.power_idle.return_value=False
            proxmox.start.side_effect=c.ControllerError('lost-response')
            github=Mock()
            github.snapshot.return_value=snapshot(runs=[run()])
            runtime=c.Runtime(dict(mode='power'),c.StateStore(Path(temp)/'state.db'),github,proxmox,Mock())
            runtime.state.update(power_task='shutdown',power_upid='old-shutdown-upid')
            runtime.state['leases']={'100:1':dict(run_id=100,attempt=1)}
            runtime.tick()
            self.assertNotIn('power_upid',runtime.state)
            runtime.tick()
            self.assertEqual(proxmox.start.call_count,1)
            proxmox.power_idle.assert_called_once()

    def test_vm_is_observed_after_pending_task_finishes(self):
        with tempfile.TemporaryDirectory() as temp:
            proxmox=Mock()
            # Shutdown finishes between the first status read and task polling.
            proxmox.status.side_effect=['running','stopped']
            proxmox.task_done.return_value=True
            github=Mock()
            github.snapshot.return_value=snapshot()
            guest=Mock()
            guest.status.return_value=snapshot()['guest']
            runtime=c.Runtime(dict(mode='power'),c.StateStore(Path(temp)/'state.db'),github,proxmox,guest)
            runtime.state.update(power_task='shutdown',power_upid='old-shutdown-upid')
            runtime.tick()
            self.assertEqual(runtime.state['phase'],'OFF')
            guest.status.assert_not_called()

    def test_task_completion_includes_failed_terminal_tasks(self):
        proxmox=c.Proxmox.__new__(c.Proxmox)
        proxmox.api=Mock()
        for status,exitstatus,expected in [('running',None,False),('stopped','OK',True),('stopped','timeout',True)]:
            with self.subTest(status=status,exitstatus=exitstatus):
                proxmox.api.request.return_value=dict(data=dict(status=status,exitstatus=exitstatus))
                self.assertEqual(proxmox.task_done('upid'),expected)
        proxmox.api.request.return_value=dict(data=dict(status='unknown'))
        with self.assertRaises(c.ControllerError):
            proxmox.task_done('upid')

    def test_missing_upid_checks_all_visible_active_vm_tasks_and_fails_closed(self):
        proxmox=c.Proxmox.__new__(c.Proxmox)
        proxmox.api=Mock()
        for tasks,expected in [([],True),([dict(status='RUNNING')],False),
                               ([dict(status='OK'),dict(status='RUNNING')],False),
                               ([dict(status='timeout')],True)]:
            with self.subTest(tasks=tasks):
                proxmox.api.request.return_value=dict(data=tasks)
                self.assertEqual(proxmox.power_idle(),expected)
        proxmox.api.request.assert_called_with('GET','/nodes/pve-node/tasks?vmid=207&source=active&limit=100')
        for data in ([dict(status='OK')]*100, [{}], None):
            proxmox.api.request.return_value=dict(data=data)
            with self.assertRaises(c.ControllerError):
                proxmox.power_idle()


class JobIdentityTests(unittest.TestCase):
    def test_rpc_worker_cannot_toggle_maintenance_or_spoof_runner(self):
        with tempfile.TemporaryDirectory() as temp:
            runtime=c.Runtime(dict(worker_uid=1001,controller_uid=1002,linux_runner_name='linux145',mode='observe'),
                              c.StateStore(Path(temp)/'state.db'),None,None,None)
            runtime.snapshot=snapshot(runs=[run()],jobs=[job(platform='linux',runner_name='linux145',status='in_progress',yaml_job='image-runtime',target='musl')])
            with self.assertRaises(c.ControllerError):
                runtime.handle(dict(operation='maintenance',enabled=True),1001)
            with self.assertRaises(c.ControllerError):
                runtime.handle(dict(operation='current-job',run_id=100,attempt=1,runner_name='other',yaml_job='image-runtime',target='musl'),1001)
            result=runtime.handle(dict(operation='current-job',run_id=100,attempt=1,runner_name='linux145',yaml_job='image-runtime',target='musl'),1001)
            self.assertEqual(result['producer_job_id'],201)
            runtime.handle(dict(operation='maintenance',enabled=True),0)
            self.assertTrue(runtime.state['maintenance'])

    def test_linux_lookup_uses_numeric_id_and_explicit_matrix_target(self):
        jobs=[job(211,platform='linux',yaml_job='linux',target='gnu',runner_name='linux145',status='in_progress'),
              job(212,platform='linux',yaml_job='linux',target='musl',runner_name='linux145',status='in_progress')]
        result=c.current_job(jobs,'linux145',100,1,'linux','musl')
        self.assertEqual(result['producer_job_id'],212)
        for altered in [jobs+jobs, [dict(jobs[1],run_attempt=2)], [jobs[0]]]:
            with self.assertRaises(c.ControllerError):
                c.current_job(altered,'linux145',100,1,'linux','musl')


class ApiTests(unittest.TestCase):
    def test_inherited_success_keeps_original_rest_id_but_real_rerun_remains(self):
        original=dict(id=11,run_attempt=1,name='image-runtime',status='completed',conclusion='success',
                      runner_id=21,runner_name='linux145',started_at='2026-10-31T08:55:09Z',completed_at='2026-10-31T08:57:39Z')
        copied=dict(original,id=22,run_attempt=2)
        rerun=dict(original,id=33,run_attempt=3,started_at='2026-10-31T09:00:00Z',
                   completed_at='2026-10-31T09:02:00Z',conclusion='failure')
        self.assertEqual([j['id'] for j in c.execution_jobs([copied,rerun,original])],[11,33])
        # Missing execution evidence must never silently erase a newer producer.
        uncertain=dict(copied,completed_at=None)
        self.assertEqual([j['id'] for j in c.execution_jobs([uncertain,original])],[11,22])

    def test_fix_push_is_trusted_only_for_same_repository_v8_ci(self):
        github=c.Github(dict(repository='Kyrales/v8-ci',client_id='app',private_key='unused',installation_id=1,jobs={}))
        own=dict(id=1,full_name='Kyrales/v8-ci')
        raw=dict(repository=own,head_repository=own,event='push',head_branch='fix/15_adaptiv_Conf_XML',head_sha=SHA)
        self.assertTrue(github.trusted(raw))
        self.assertFalse(github.trusted(dict(raw,event='workflow_dispatch')))
        self.assertFalse(github.trusted(dict(raw,head_repository=dict(id=2,full_name='someone/v8-ci'))))
        other=dict(id=3,full_name='Kyrales/other')
        github.repository='Kyrales/other'
        self.assertFalse(github.trusted(dict(raw,repository=other,head_repository=other)))

    def test_manual_dispatch_requires_explicit_branch_and_matching_branch_head(self):
        github=c.Github(dict(client_id='app',private_key='unused',installation_id=1,jobs={}))
        own=dict(id=1,full_name='Kyrales/v8-ci')
        raw=dict(repository=own,head_repository=own,event='workflow_dispatch',
                 head_branch='fix/14_gitlab_prod',head_sha=SHA)
        self.assertFalse(github.trusted(raw))
        github.config['trusted_dispatch_branches']=['fix/14_gitlab_prod']
        with patch.object(github.api,'request',return_value=dict(object=dict(type='commit',sha=SHA))) as request:
            self.assertTrue(github.trusted(raw))
            request.assert_called_once_with('GET',github.repo+'/git/ref/heads/fix%2F14_gitlab_prod')
        with patch.object(github.api,'request',return_value=dict(object=dict(type='commit',sha='b'*40))):
            self.assertFalse(github.trusted(raw))
        with patch.object(github.api,'request',side_effect=[dict(object=dict(type='commit',sha='b'*40)),dict(status='ahead')]):
            self.assertTrue(github.trusted(raw))  # Rerun after the approved branch advances.
        for changes in [dict(event='schedule'),dict(head_branch='fix/other'),
                        dict(head_repository=dict(id=2,full_name='fork/v8-ci'))]:
            with patch.object(github.api,'request',side_effect=AssertionError('Unexpected trust lookup')):
                self.assertFalse(github.trusted(dict(raw,**changes)))

    def test_cli_rejects_unknown_operation(self):
        result=subprocess.run([sys.executable,str(Path(c.__file__)),'definitely-invalid'],capture_output=True,text=True)
        self.assertNotEqual(result.returncode,0)

    def test_same_repository_pr_trust_needs_no_extra_pull_request_permission(self):
        github=c.Github(dict(client_id='app',private_key='unused',installation_id=1,jobs={}))
        own=dict(id=1,full_name='Kyrales/v8-ci')
        raw=dict(repository=own,head_repository=own,event='pull_request',head_branch='fix/something',
                 pull_requests=[dict(number=3,head=dict(repo=dict(id=1)))])
        with patch.object(github.api,'request',side_effect=AssertionError('Unexpected extra API permission')):
            self.assertTrue(github.trusted(raw))
            raw['head_repository']=dict(id=2,full_name='fork/v8-ci')
            self.assertFalse(github.trusted(raw))

    def test_pagination_collects_over_100_and_detects_partial_or_repeat_pages(self):
        def read(path):
            page=int(path.rsplit('page=',1)[1])
            return dict(total_count=103,jobs=[dict(id=n) for n in (range(1,101) if page==1 else range(101,104))])
        self.assertEqual(len(c.paginated(read,'/jobs','jobs')),103)
        def partial(path):
            return dict(total_count=103,jobs=[dict(id=1)])
        with self.assertRaises(c.ControllerError):
            c.paginated(partial,'/jobs','jobs')
        def duplicate(path):
            return dict(total_count=103,jobs=[dict(id=n) for n in range(100)])
        with self.assertRaises(c.ControllerError):
            c.paginated(duplicate,'/jobs','jobs')

    def test_http_failures_and_tls_mismatch_are_redacted(self):
        api=c.JsonApi('https://api.github.com',lambda:'SECRET-TOKEN')
        errors=[urllib.error.HTTPError('https://example',code,'SECRET-TOKEN',{},None) for code in (401,403,429,500,503)]
        errors += [ssl.SSLCertVerificationError('SECRET-TOKEN'),TimeoutError('SECRET-TOKEN')]
        for error in errors:
            with self.subTest(error=type(error).__name__), patch.object(api.opener,'open',side_effect=error):
                with self.assertRaises(c.ControllerError) as caught:
                    api.request('GET','/user')
                self.assertNotIn('SECRET-TOKEN',str(caught.exception))
        self.assertTrue(api.context.check_hostname)
        self.assertEqual(api.context.verify_mode,ssl.CERT_REQUIRED)
        with self.assertRaises(c.ControllerError):
            c.JsonApi('http://192.0.2.97',lambda:'secret')

    def test_incomplete_api_response_never_releases_persisted_leases(self):
        state=c.new_state();state['leases']={'100:1':dict(run_id=100,attempt=1)}
        for code in (401,403,429,500):
            self.assertEqual(c.reconcile(snapshot(complete=False,runs=[]),state,code),[])
            self.assertIn('100:1',state['leases'])


if __name__=='__main__':
    unittest.main()
