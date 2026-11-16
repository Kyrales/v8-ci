"""Single-VM controller. Unknown observations prohibit shutdown and new sessions."""
from contextlib import closing
from datetime import datetime
import argparse
import base64
import json
import os
from pathlib import Path
import re
import sqlite3
import socket
import socketserver
import ssl
import struct
import subprocess
import threading
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

import artifacts
from artifacts import IDENTITY_FIELDS


DEFAULT_REPOSITORY = 'Kyrales/v8-ci'

def repository_of(record):
    return record.get('repository', DEFAULT_REPOSITORY)

def run_key(record):
    return artifacts.qualified(repository_of(record), record.get('run_id', record.get('id')))

def lease_key(record, attempt):
    return f'{run_key(record)}:{attempt}'

def same_repository(left, right):
    return repository_of(left) == repository_of(right)


class ControllerError(RuntimeError):
    pass


def new_state():
    return dict(schema_version=2, phase='UNKNOWN', leases={}, pins={}, session=None, maintenance=False,
                idle_since=None, boot_since=None, last_tick=None, power_task=None, diagnostic=None,
                artifact_runs=[], completed_jobs=[])


class StateStore:
    def __init__(self, path):
        self.path = path
        with closing(sqlite3.connect(path)) as db, db:
            db.execute('CREATE TABLE IF NOT EXISTS state (id INTEGER PRIMARY KEY CHECK(id=1), value TEXT NOT NULL)')

    def save(self, state):
        with closing(sqlite3.connect(self.path)) as db, db:
            db.execute('INSERT INTO state VALUES (1, ?) ON CONFLICT(id) DO UPDATE SET value=excluded.value',
                       (json.dumps(state),))

    def load(self, now=None):
        with closing(sqlite3.connect(self.path)) as db, db:
            row = db.execute('SELECT value FROM state WHERE id=1').fetchone()
        state = json.loads(row[0]) if row else new_state()
        version=state.get('schema_version',1)
        if version not in (1,2):
            raise ControllerError('unsupported-state-schema')
        if version==1 and row:
            # A pre-sharing database is v8-ci only. Never reinterpret ambiguous
            # records or remove state to make a migration succeed.
            records=list(state.get('leases',{}).values())+[state['session']] if state.get('session') else list(state.get('leases',{}).values())
            if (any(repository_of(item)!=DEFAULT_REPOSITORY for item in records)
                    or any(type(value) is not int for key in ('artifact_runs','completed_jobs') for value in state.get(key,[]))
                    or any(not key.replace(':','').isdigit() for key in state.get('leases',{}))
                    or any(not owner.replace(':','').isdigit() for owners in state.get('pins',{}).values() for owner in owners)):
                raise ControllerError('ambiguous-legacy-state')
            backup=self.path+'.pre-shared.sqlite'
            if Path(backup).exists():
                raise ControllerError('state-backup-already-exists')
            with closing(sqlite3.connect(self.path)) as source, closing(sqlite3.connect(backup)) as target:
                source.backup(target)
            os.chmod(backup,0o600)
            for item in records:
                item['repository']=DEFAULT_REPOSITORY
            state['schema_version']=2
            self.save(state)
        state['schema_version']=2
        state.setdefault('artifact_runs', [])
        state.setdefault('completed_jobs', [])
        state.update(idle_since=None, boot_since=None, last_tick=None)
        if state['session']:
            state['session']['started_at'] = time.monotonic() if now is None else now
        return state


def current_job(jobs, runner_name, run_id, attempt, yaml_job, target, *, repository=DEFAULT_REPOSITORY):
    matches = [j for j in jobs if repository_of(j) == repository and j.get('platform') == 'linux' and j.get('runner_name') == runner_name
               and j.get('run_id') == run_id and j.get('run_attempt') == attempt
               and j.get('yaml_job') == yaml_job and j.get('target') == target and j.get('status') == 'in_progress']
    if len(matches) != 1 or type(matches[0].get('id')) is not int:
        raise ControllerError('current-job-not-unique')
    job = matches[0]
    return dict(repository=repository, workflow=job['workflow'], run_id=run_id,
                run_attempt=attempt, producer_job_id=job['id'], target=target, sha=job['sha'])


def queue_timestamp(value):
    if not isinstance(value,str):
        return None
    try:
        parsed=datetime.fromisoformat(value.replace('Z','+00:00'))
        return parsed.timestamp() if parsed.utcoffset() is not None else None
    except (ValueError,OverflowError):
        return None


def queue_order(job):
    timestamp=queue_timestamp(job.get('created_at'))
    # Timestamp-free observations support existing single-repository callers.
    # Shared API snapshots reject queued jobs lacking both job/run timestamps.
    return (timestamp if timestamp is not None else float('inf'),
            repository_of(job),job['run_id'],job['run_attempt'],job['id'])


def queued_windows(snapshot):
    runs={run_key(run):run for run in snapshot['runs']}
    result=[]
    for job in snapshot['jobs']:
        run=runs.get(run_key(job))
        labels={label.lower() for label in job.get('labels',[])}
        if (run and run['trusted'] and run['status']!='completed'
                and job.get('platform')=='windows' and job['status']=='queued'
                and job['run_attempt']==run['run_attempt']
                and {'self-hosted','windows','x64','v8-ci-windows'}<=labels):
            result.append(job)
    return sorted(result,key=queue_order)


def reconcile(snapshot, state, now):
    state['diagnostic'] = None
    if state.get('last_tick') is not None and now < state['last_tick']:
        state['idle_since'] = None
        state['boot_since'] = None
    state['last_tick'] = now
    if not snapshot.get('complete'):
        state.update(phase='UNKNOWN', idle_since=None, diagnostic='github-snapshot-incomplete')
        return []
    runs = {run_key(r): r for r in snapshot['runs']}
    for key, lease in list(state['leases'].items()):
        run = runs.get(run_key(lease))
        if not run:
            state.update(phase='UNKNOWN', idle_since=None, diagnostic='leased-run-missing')
            return []
        if run['status'] == 'completed' or run['run_attempt'] > lease['attempt']:
            del state['leases'][key]
        elif not run['trusted']:
            state.update(phase='UNKNOWN', idle_since=None, diagnostic='leased-run-untrusted')
            return []
    queued = queued_windows(snapshot)
    for job in queued:
        run=runs[run_key(job)]
        state['leases'][lease_key(run,run['run_attempt'])] = dict(repository=repository_of(run),run_id=run['id'],attempt=run['run_attempt'])
    demand = bool(state['leases'] or queued)
    vm = snapshot.get('vm')
    if state['power_task'] in ('start', 'shutdown'):
        if not snapshot.get('power_task_done'):
            state.update(phase='BOOTING' if state['power_task']=='start' else 'SHUTTING_DOWN', idle_since=None)
            return []
        # A terminal task may have failed. Re-evaluate demand and all shutdown
        # guards from the observed VM state, including a fresh idle interval.
        state['power_task'] = None
        state.pop('power_upid',None)
        state['idle_since'] = None
    if vm == 'stopped':
        state.update(phase='OFF', idle_since=None)
        if demand:
            state.update(phase='BOOTING', power_task='start', boot_since=now)
            return ['start']
        return []
    if vm != 'running':
        state.update(phase='UNKNOWN', idle_since=None, diagnostic='vm-state-unknown')
        return []
    guest = snapshot.get('guest')
    if not guest or not guest.get('ready'):
        state.update(phase='BOOTING' if demand else 'UNKNOWN', idle_since=None)
        if state['boot_since'] is None:
            state['boot_since'] = now
        if demand and now - state['boot_since'] >= 900:
            state['diagnostic'] = 'guest-startup-timeout'
        return []
    state['boot_since'] = None
    session = state['session']
    if session:
        assigned = [j for j in snapshot['jobs'] if j.get('runner_name') == session['runner_name'] and same_repository(j,session)]
        if len(assigned) > 1:
            state.update(phase='UNKNOWN', idle_since=None, diagnostic='session-job-ambiguous')
            return []
        if assigned:
            if session.get('job_id') not in (None, assigned[0]['id']):
                state.update(phase='UNKNOWN', idle_since=None, diagnostic='session-job-changed')
                return []
            session['job_id'] = assigned[0]['id']
            session['run_id'] = assigned[0]['run_id']
        actual = next((j for j in snapshot['jobs'] if j['id'] == session.get('job_id') and same_repository(j,session)), None)
        if actual and actual['status'] == 'completed' and guest.get('listener_alive') is False:
            state['session'] = None
        else:
            state.update(phase='SESSION', idle_since=None)
            online = any(r.get('name') == session['runner_name'] and r.get('status') == 'online' for r in snapshot['runners'])
            if not actual and guest.get('listener_alive') is False:
                state['diagnostic'] = 'unassigned-session-requires-recovery'
            elif not online and not actual and now - session['started_at'] >= 300:
                state['diagnostic'] = 'runner-online-timeout'
            return []
    if guest.get('listener_alive') is not False:
        state.update(phase='UNKNOWN', idle_since=None, diagnostic='listener-alive-or-unknown')
        return []
    if queued:
        state.update(phase='READY', idle_since=None)
        return ['start-session']
    busy = any(r.get('busy') for r in snapshot['runners'] if 'v8-ci-windows' in {l['name'].lower() for l in r.get('labels', [])})
    if demand or busy:
        state.update(phase='READY', idle_since=None)
        return []
    if state['maintenance']:
        state.update(phase='MAINTENANCE', idle_since=None)
        return []
    state['phase'] = 'IDLE'
    if state['idle_since'] is None:
        state['idle_since'] = now
    if now - state['idle_since'] >= 900:
        state.update(phase='SHUTTING_DOWN', power_task='shutdown', idle_since=None)
        return ['shutdown']
    return []


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ControllerError('api-redirect-denied')


class JsonApi:
    def __init__(self, base, authorization, *, cafile=None, github=True):
        parsed = urllib.parse.urlsplit(base)
        if parsed.scheme != 'https' or parsed.username or parsed.password or parsed.query or parsed.fragment:
            raise ControllerError('https-api-required')
        self.base = base.rstrip('/')
        self.authorization = authorization
        self.github = github
        self.context = ssl.create_default_context(cafile=cafile)
        self.opener = urllib.request.build_opener(urllib.request.HTTPSHandler(context=self.context), NoRedirect())

    def request(self, method, path, body=None):
        if not path.startswith('/') or path.startswith('//'):
            raise ControllerError('invalid-api-path')
        headers = {'Authorization': self.authorization(), 'User-Agent': 'v8-ci-linux-controller'}
        if self.github:
            headers.update(Accept='application/vnd.github+json', **{'X-GitHub-Api-Version':'2022-11-28'})
        data = json.dumps(body).encode() if body is not None else None
        if data is not None:
            headers['Content-Type'] = 'application/json'
        request = urllib.request.Request(self.base+path, data=data, headers=headers, method=method)
        try:
            with self.opener.open(request, timeout=20) as response:
                data = response.read(16 * 1024**2 + 1)
                if len(data) > 16 * 1024**2:
                    raise ControllerError('api-response-too-large')
                return json.loads(data) if data else None
        except (OSError, ValueError, urllib.error.URLError) as error:
            code = getattr(error, 'code', 'transport')
            if isinstance(error, urllib.error.HTTPError):
                error.close()
            raise ControllerError(f'api-request-failed:{code}') from None


def paginated(read, path, key):
    items, seen, expected = [], set(), None
    separator = '&' if '?' in path else '?'
    for page in range(1, 101):
        response = read(f'{path}{separator}per_page=100&page={page}')
        if not isinstance(response, dict) or not isinstance(response.get(key), list):
            raise ControllerError('invalid-api-page')
        total = response.get('total_count')
        if type(total) is not int or total < 0 or (expected is not None and total != expected):
            raise ControllerError('unstable-api-pagination')
        expected = total
        for item in response[key]:
            if type(item.get('id')) is not int or item['id'] in seen:
                raise ControllerError('duplicate-api-item')
            seen.add(item['id'])
            items.append(item)
        if len(response[key]) < 100:
            if len(items) != expected:
                raise ControllerError('incomplete-api-pagination')
            return items
    raise ControllerError('api-pagination-limit')


def base64url(data):
    return base64.urlsafe_b64encode(data).decode().rstrip('=')


def execution_jobs(jobs):
    # Failed-only reruns clone inherited successes with new REST IDs/attempts
    # but the original runner and execution timestamps. Artifacts belong to
    # that original execution, not to its later API copies.
    seen=set()
    result=[]
    for job in sorted(jobs,key=lambda j:(j['run_attempt'],j['id'])):
        key=None
        if (job.get('status')=='completed' and type(job.get('runner_id')) is int and job['runner_id']>0
                and job.get('runner_name') and job.get('started_at') and job.get('completed_at')):
            key=tuple(job.get(k) for k in ('name','runner_id','runner_name','started_at','completed_at','conclusion'))
        if key is not None:
            if key in seen:
                continue
            seen.add(key)
        result.append(job)
    return result


class Github:
    def __init__(self, config):
        self.config = config
        self.repository = config.get('repository', DEFAULT_REPOSITORY)
        if self.repository not in artifacts.REPOSITORIES:
            raise ControllerError('repository-denied')
        self.repo = '/repos/'+self.repository
        self.cached_token = None
        self.token_until = 0
        self.app_api = JsonApi('https://api.github.com', lambda: 'Bearer '+self.jwt())
        self.api = JsonApi('https://api.github.com', lambda: 'Bearer '+self.token())

    def jwt(self):
        now = int(time.time())
        header = base64url(b'{"alg":"RS256","typ":"JWT"}')
        payload = base64url(json.dumps(dict(iat=now-60, exp=now+540, iss=self.config['client_id'])).encode())
        message = f'{header}.{payload}'.encode()
        try:
            result = subprocess.run(['openssl','dgst','-sha256','-sign',self.config['private_key']],
                                    input=message,capture_output=True,timeout=10)
        except (OSError, subprocess.TimeoutExpired):
            raise ControllerError('app-jwt-signing-failed') from None
        if result.returncode:
            raise ControllerError('app-jwt-signing-failed')
        return message.decode()+'.'+base64url(result.stdout)

    def token(self):
        if self.cached_token and time.monotonic() < self.token_until:
            return self.cached_token
        token = self.app_api.request('POST',f'/app/installations/{int(self.config["installation_id"])}/access_tokens',
                                    dict(repositories=[self.repository.split('/')[1]],permissions=dict(actions='read',administration='write',metadata='read',contents='read')))
        permissions = token.get('permissions',{})
        if permissions != dict(actions='read',administration='write',metadata='read',contents='read'):
            raise ControllerError('installation-permissions-mismatch')
        self.cached_token = token['token']
        self.token_until = time.monotonic()+3000
        return self.cached_token

    def registration_token(self):
        return self.api.request('POST', self.repo+'/actions/runners/registration-token')['token']

    def trusted(self, run):
        if run.get('repository',{}).get('full_name') != self.repository:
            return False
        if run.get('head_repository',{}).get('full_name') != self.repository:
            return False
        if self.repository == 'Kyrales/Sample_1C':
            return self.trusted_sample(run)
        event, branch = run.get('event'), run.get('head_branch','')
        if event == 'pull_request':
            prs = run.get('pull_requests', [])
            if not prs:
                return False
            repo_id=run['repository'].get('id')
            return (type(repo_id) is int and run['head_repository'].get('id')==repo_id
                    and all(pr.get('head',{}).get('repo',{}).get('id')==repo_id for pr in prs))
        if event not in ('push','workflow_dispatch'):
            return False
        if branch == 'main' or branch.startswith('feature/'):
            return True
        if self.repository == 'Kyrales/v8-ci' and event == 'push' and branch.startswith('fix/'):
            return True
        allowed=self.config.get('trusted_dispatch_branches',[])
        if event=='workflow_dispatch' and isinstance(allowed,list) and branch in allowed:
            # A dispatch ref may name a tag too. Prove it is the administrator's
            # explicitly approved branch history before letting any checkout run.
            ref=self.api.request('GET',self.repo+'/git/ref/heads/'+urllib.parse.quote(branch,safe=''))['object']
            if ref.get('type')!='commit':
                return False
            if ref.get('sha')==run['head_sha']:
                return True
            comparison=self.api.request('GET',self.repo+'/compare/'+run['head_sha']+'...'+urllib.parse.quote(branch,safe=''))
            return comparison.get('status') in ('identical','ahead')
        if not branch.startswith('v'):
            return False
        tag = self.api.request('GET',self.repo+'/git/ref/tags/'+urllib.parse.quote(branch,safe=''))['object']
        for _ in range(5):
            if tag['type']=='commit':
                break
            if tag['type']!='tag':
                return False
            tag=self.api.request('GET',self.repo+'/git/tags/'+tag['sha'])['object']
        if tag['type']!='commit' or tag['sha']!=run['head_sha']:
            return False
        branches = self.branch_names()
        for name in branches:
            if name=='main' or name.startswith('feature/'):
                comparison=self.api.request('GET',self.repo+'/compare/'+run['head_sha']+'...'+urllib.parse.quote(name,safe=''))
                if comparison['status'] in ('identical','ahead'):
                    return True
        return False

    def branch_contains(self, branch, sha):
        ref=self.api.request('GET',self.repo+'/git/ref/heads/'+urllib.parse.quote(branch,safe=''))['object']
        if ref.get('type')!='commit':
            return False
        if ref.get('sha')==sha:
            return True
        comparison=self.api.request('GET',self.repo+'/compare/'+sha+'...'+urllib.parse.quote(branch,safe=''))
        return comparison.get('status') in ('identical','ahead')

    def trusted_sample(self, run):
        event, branch, sha=run.get('event'),run.get('head_branch',''),run.get('head_sha')
        if event=='pull_request':
            repo_id=run['repository'].get('id')
            prs=run.get('pull_requests',[])
            return (type(repo_id) is int and run['head_repository'].get('id')==repo_id and bool(prs)
                    and all(pr.get('head',{}).get('repo',{}).get('id')==repo_id
                            and pr.get('base',{}).get('repo',{}).get('id')==repo_id
                            and pr.get('base',{}).get('ref')=='main' for pr in prs))
        if event=='workflow_dispatch':
            return branch in ('main','feature/rules_code') and self.branch_contains(branch,sha)
        if event!='push':
            return False
        if branch=='main':
            return self.branch_contains('main',sha)
        if not branch.startswith('v'):
            return False
        tag=self.api.request('GET',self.repo+'/git/ref/tags/'+urllib.parse.quote(branch,safe=''))['object']
        for _ in range(5):
            if tag.get('type')=='commit':
                break
            if tag.get('type')!='tag':
                return False
            tag=self.api.request('GET',self.repo+'/git/tags/'+tag['sha'])['object']
        return tag.get('type')=='commit' and tag.get('sha')==sha and self.branch_contains('main',sha)

    def branch_names(self):
        result=[]
        for page in range(1,101):
            batch=self.api.request('GET',self.repo+f'/branches?per_page=100&page={page}')
            if not isinstance(batch,list):
                raise ControllerError('invalid-branch-page')
            result.extend(b['name'] for b in batch)
            if len(batch)<100:
                return result
        raise ControllerError('branch-pagination-limit')

    def snapshot(self, tracked_run_ids=()):
        try:
            raw_runs={}
            for status in ('queued','in_progress','waiting','requested','pending'):
                runs=paginated(lambda p:self.api.request('GET',p),self.repo+'/actions/runs?status='+status,'workflow_runs')
                raw_runs.update((r['id'],r) for r in runs)
            for run_id in tracked_run_ids:
                if run_id not in raw_runs:
                    raw_runs[run_id]=self.api.request('GET',self.repo+f'/actions/runs/{int(run_id)}')
            jobs, runs=[],[]
            for raw in raw_runs.values():
                workflow=raw['path'].split('@',1)[0].rsplit('/',1)[-1].removesuffix('.yml')
                if workflow not in self.config['jobs']:
                    continue
                run=dict(repository=self.repository,id=raw['id'], run_attempt=raw['run_attempt'], status=raw['status'],
                         sha=raw['head_sha'], workflow=workflow, trusted=self.trusted(raw))
                runs.append(run)
                if not run['trusted']:
                    continue
                all_jobs=paginated(lambda p:self.api.request('GET',p),self.repo+f'/actions/runs/{run["id"]}/jobs?filter=all','jobs')
                mapping=self.config['jobs'][workflow]
                for raw_job in execution_jobs(all_jobs):
                    rule=next((dict(value,yaml_job=key) for key,values in mapping.items() for value in values
                               if value['name']==raw_job['name']),None)
                    if rule is None:
                        continue
                    if type(raw_job.get('run_attempt')) is not int:
                        raise ControllerError('missing-job-attempt')
                    created_at=raw_job.get('created_at')
                    if queue_timestamp(created_at) is None:
                        created_at=raw.get('created_at')
                    if (self.config.get('require_queue_timestamps') and rule.get('platform')=='windows'
                            and raw_job['status']=='queued' and queue_timestamp(created_at) is None):
                        raise ControllerError('queued-job-creation-time-unavailable')
                    jobs.append(dict(id=raw_job['id'],created_at=created_at,run_id=run['id'],run_attempt=raw_job['run_attempt'],
                                     sha=run['sha'],workflow=workflow,repository=self.repository,
                                     status=raw_job['status'],conclusion=raw_job['conclusion'],
                                     runner_name=raw_job.get('runner_name'),runner_id=raw_job.get('runner_id'),
                                     labels=raw_job['labels'],**rule))
            runners=paginated(lambda p:self.api.request('GET',p),self.repo+'/actions/runners','runners')
            return dict(complete=True,runs=runs,jobs=jobs,runners=runners)
        except (ControllerError,KeyError,TypeError,ValueError):
            return dict(complete=False,runs=[],jobs=[],runners=[])


class SharedGithub:
    def __init__(self, config):
        repositories=config.get('repositories')
        if not isinstance(repositories,dict) or set(repositories)!=set(artifacts.REPOSITORIES):
            raise ControllerError('explicit-two-repositories-required')
        self.clients={name:Github(dict(config,**settings,repository=name,require_queue_timestamps=True)) for name,settings in repositories.items()}

    def snapshot(self, tracked=()):
        result=dict(complete=True,runs=[],jobs=[],runners=[])
        for repository,client in self.clients.items():
            ids=[]
            for value in tracked:
                if repository==DEFAULT_REPOSITORY and type(value) is int:
                    ids.append(value)
                elif isinstance(value,str) and value.startswith(repository+':'):
                    ids.append(int(value[len(repository)+1:]))
            snapshot=client.snapshot(ids)
            result['complete'] = result['complete'] and snapshot['complete']
            for key in ('runs','jobs','runners'):
                result[key].extend(dict(item,repository=repository) for item in snapshot[key])
        return result

    def registration_token(self, repository=DEFAULT_REPOSITORY):
        return self.clients[repository].registration_token()


class Proxmox:
    def __init__(self, config):
        self.config=config
        self.vmid=int(config['vmid'])
        if self.vmid!=207 or config['node']!='pve-node':
            raise ControllerError('vm-scope-denied')
        self.api=JsonApi(config['url'].rstrip('/')+'/api2/json',
                         lambda:'PVEAPIToken='+Path(config['token_file']).read_text().strip(),
                         cafile=config['ca_file'],github=False)
        self.path='/nodes/pve-node/qemu/207'

    def status(self):
        return self.api.request('GET',self.path+'/status/current')['data']['status']

    def start(self, vmid=207):
        if vmid!=207:
            raise ControllerError('vm-scope-denied')
        return self.api.request('POST',self.path+'/status/start',{})['data']

    def shutdown(self, vmid=207):
        if vmid!=207:
            raise ControllerError('vm-scope-denied')
        return self.api.request('POST',self.path+'/status/shutdown',dict(timeout=120,forceStop=0))['data']

    def task_done(self, upid):
        result=self.api.request('GET','/nodes/pve-node/tasks/'+urllib.parse.quote(upid,safe='')+'/status')['data']
        if result['status']=='running':
            return False
        if result['status']!='stopped':
            raise ControllerError('proxmox-task-state-unknown')
        return True

    def power_idle(self):
        # A lost POST response (or a crash before saving its UPID) does not
        # prove rejection. The token can list its own tasks without Sys.Audit.
        tasks=self.api.request('GET','/nodes/pve-node/tasks?vmid=207&source=active&limit=100')['data']
        if (not isinstance(tasks,list) or len(tasks)>=100
                or any(not isinstance(task,dict) or not isinstance(task.get('status'),str) for task in tasks)):
            raise ControllerError('proxmox-task-list-incomplete')
        return not any(task['status']=='RUNNING' for task in tasks)


class Guest:
    def __init__(self, config):
        self.config=config

    def request(self, value):
        c=self.config
        command=['ssh','-F','/dev/null','-T','-i',c['identity_file'],
                 '-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','IdentitiesOnly=yes',
                 '-o','IdentityAgent=none','-o','PreferredAuthentications=publickey',
                 '-o','GlobalKnownHostsFile=/dev/null','-o','UserKnownHostsFile='+c['known_hosts'],
                 '-o','UpdateHostKeys=no','-o','ConnectTimeout=10','ci-control@'+c['host']]
        try:
            result=subprocess.run(command,input=json.dumps(value),text=True,capture_output=True,timeout=30)
            status=json.loads(result.stdout)
        except (OSError,ValueError,subprocess.TimeoutExpired):
            raise ControllerError('guest-unavailable') from None
        if result.returncode or status.get('error') or type(status.get('ready')) is not bool:
            raise ControllerError('guest-control-failed')
        if status.get('listener_alive') is not None and type(status['listener_alive']) is not bool:
            raise ControllerError('guest-state-invalid')
        return status

    def status(self):
        return self.request(dict(operation='status'))

    def start_session(self, request):
        return self.request(dict(request,operation='start-session'))


def write_meta(root,path,value):
    parts=artifacts.safe_parts(path)
    if parts[0]!='meta':
        raise ControllerError('metadata-path-denied')
    with artifacts.directory(root,parts[:-1],create=True,mode=0o750) as fd:
        temporary=parts[-1]+'.tmp-'+uuid.uuid4().hex
        artifacts.write_json(fd,temporary,value,mode=0o640)
        os.rename(temporary,parts[-1],src_dir_fd=fd,dst_dir_fd=fd)
        os.fsync(fd)


def identity_of(job):
    return dict(repository=repository_of(job),workflow=job['workflow'],run_id=job['run_id'],
                run_attempt=job['run_attempt'],producer_job_id=job['id'],target=job['target'],sha=job['sha'])


class Runtime:
    def __init__(self,config,store,github,proxmox,guest):
        self.config,self.store,self.github,self.proxmox,self.guest=config,store,github,proxmox,guest
        if 'repositories' in config.get('github',{}):
            workers=config.get('workers',{})
            if set(workers)!=set(artifacts.REPOSITORIES):
                raise ControllerError('explicit-workers-required')
            uids=[item.get('uid') for item in workers.values()]
            names=[item.get('runner_name') for item in workers.values()]
            if (any(type(uid) is not int or uid<=0 or uid==config['controller_uid'] for uid in uids)
                    or len(set(uids))!=2 or any(not isinstance(name,str) or not name for name in names) or len(set(names))!=2):
                raise ControllerError('distinct-worker-identities-required')
        self.state=store.load()
        self.snapshot=dict(complete=False,runs=[],jobs=[],runners=[])
        self.snapshot_time=0
        self.lock=threading.RLock()
        self.next_api=0
        self.failures=0

    def input_map(self,consumer):
        identity=identity_of(consumer)
        root=self.config['artifact_root']
        path=artifacts.metadata_map(identity)
        normalized=[dict(identity_of(j),status=j['status'],conclusion=j.get('conclusion')) for j in self.snapshot['jobs']]
        inputs={}
        owner=lease_key(consumer,consumer['run_attempt'])
        self.state['leases'][owner]=dict(repository=repository_of(consumer),run_id=consumer['run_id'],attempt=consumer['run_attempt'])
        for target in consumer.get('inputs',[]):
            ref=artifacts.resolve_input(consumer['run_id'],consumer['sha'],target,consumer['run_attempt'],normalized,repository=repository_of(consumer))
            artifacts.verify(root,ref,consumer['sha'])
            inputs[target]=ref
            owners=self.state['pins'].setdefault(ref['path'],[])
            if owner not in owners:
                owners.append(owner)
        # Persist pins before making a readable map visible to any consumer.
        self.store.save(self.state)
        write_meta(root,path,dict(identity=identity,inputs=inputs))
        return dict(map_path=path,pins=[r['path'] for r in inputs.values()],identity=identity)

    def handle(self,request,uid):
        operation=request.get('operation')
        repository=request.get('repository',DEFAULT_REPOSITORY)
        if repository not in artifacts.REPOSITORIES:
            raise ControllerError('rpc-repository-denied')
        workers=self.config.get('workers',{DEFAULT_REPOSITORY:dict(uid=self.config.get('worker_uid'),runner_name=self.config.get('linux_runner_name'))})
        worker=workers.get(repository,{}).get('uid')
        runner_name=workers.get(repository,{}).get('runner_name')
        admin=uid in (0,self.config['controller_uid'])
        if uid!=worker and not admin:
            raise ControllerError('rpc-peer-denied')
        fields={
            'status':{'operation'},'maintenance':{'operation','enabled'},
            'acquire':{'operation','run_id','attempt'},'release':{'operation','run_id','attempt'},
            'current-job':{'operation','run_id','attempt','runner_name','yaml_job','target'},
            'resolve-inputs':{'operation','run_id','attempt','consumer_job_id'},'cleanup':{'operation','dry_run'},
            'commit-artifacts':{'operation','run_id','attempt','producer_job_id','target','upload','files','checkout_sha'}
        }
        if operation not in fields or set(request)-{'repository'}!=fields[operation]:
            raise ControllerError('rpc-operation-denied')
        with self.lock:
            if operation=='status':
                return dict(phase=self.state['phase'],diagnostic=self.state['diagnostic'],
                            maintenance=self.state['maintenance'],leases=list(self.state['leases']),
                            session=self.state['session'],complete=self.snapshot['complete'],mode=self.config['mode'])
            if operation=='maintenance':
                if not admin or type(request['enabled']) is not bool:
                    raise ControllerError('rpc-admin-required')
                self.state['maintenance']=request['enabled']
                self.state['idle_since']=None
                self.store.save(self.state)
                return dict(maintenance=request['enabled'])
            if not self.snapshot['complete']:
                raise ControllerError('github-snapshot-unavailable')
            if operation=='cleanup':
                if not admin or type(request['dry_run']) is not bool:
                    raise ControllerError('rpc-admin-required')
                completed=set(self.state['completed_jobs'])
                result=artifacts.cleanup(self.config['artifact_root'],time.time(),set(self.state['pins']),completed,dry_run=request['dry_run'])
                active={repository_of(j) for j in self.snapshot['jobs'] if j['status']!='completed'}
                result['staging_removed']=artifacts.cleanup_staging(self.config['artifact_root'],time.time(),active,dry_run=request['dry_run'])
                return result
            for name in ('run_id','attempt'):
                if type(request[name]) is not int or request[name]<=0:
                    raise ControllerError('rpc-numeric-id-required')
            run=next((r for r in self.snapshot['runs'] if repository_of(r)==repository and r['id']==request['run_id'] and r['run_attempt']==request['attempt']),None)
            if not run or not run['trusted']:
                raise ControllerError('rpc-run-denied')
            if operation=='commit-artifacts':
                return self.commit_artifacts(request, repository, runner_name, platform='linux')
            if operation=='current-job':
                if request['runner_name']!=runner_name:
                    raise ControllerError('rpc-runner-denied')
                identity=current_job(self.snapshot['jobs'],runner_name,request['run_id'],request['attempt'],request['yaml_job'],request['target'],repository=repository)
                # Tracking artifacts does not itself request Windows power.
                self.state['artifact_runs']=sorted(set(self.state['artifact_runs'])|{run_key(run)},key=str)
                self.store.save(self.state)
                return identity
            if operation=='resolve-inputs':
                matches=[j for j in self.snapshot['jobs'] if repository_of(j)==repository and j['id']==request['consumer_job_id']
                         and j['run_id']==run['id'] and j['run_attempt']==run['run_attempt']
                         and j['status']=='in_progress' and j.get('runner_name')==runner_name]
                if len(matches)!=1:
                    raise ControllerError('rpc-consumer-denied')
                return self.input_map(matches[0])
            key=lease_key(run,run['run_attempt'])
            if operation=='acquire':
                if run['status']=='completed':
                    raise ControllerError('run-already-terminal')
                self.state['leases'][key]=dict(repository=repository,run_id=run['id'],attempt=run['run_attempt'])
                self.state['idle_since']=None
                self.store.save(self.state)
                return dict(acquired=True,ready=(self.snapshot.get('guest') or {}).get('ready',False))
            # Release is a hint: only a full API observation proves workflow completion.
            return dict(released=key not in self.state['leases'])

    def commit_artifacts(self,request,repository,runner_name,*,platform):
        if not self.snapshot['complete'] or time.monotonic()-self.snapshot_time>90:
            raise ControllerError('publication-snapshot-stale')
        if any(type(request.get(key)) is not int or request[key]<=0 for key in ('run_id','attempt','producer_job_id')):
            raise ControllerError('publication-numeric-identity-required')
        artifacts.validate_upload(request.get('upload'),request.get('files'))
        matches=[j for j in self.snapshot['jobs'] if repository_of(j)==repository
                 and j['run_id']==request['run_id'] and j['run_attempt']==request['attempt']
                 and j['id']==request['producer_job_id'] and j['status']=='in_progress'
                 and j.get('runner_name')==runner_name and j['target']==request['target']
                 and j['platform']==platform]
        if len(matches)!=1:
            raise ControllerError('publication-job-denied')
        actual=matches[0]
        run=next((r for r in self.snapshot['runs'] if repository_of(r)==repository
                  and r['id']==actual['run_id'] and r['run_attempt']==actual['run_attempt']),None)
        checkout=request['checkout_sha']
        # A PR's merge checkout differs from Actions head_sha. This field is
        # producer metadata only; authorization uses the API job/source identity.
        if not run or not run['trusted'] or not isinstance(checkout,str) or not re.fullmatch('[0-9a-f]{40}|[0-9a-f]{64}',checkout):
            raise ControllerError('publication-checkout-denied')
        return artifacts.commit_staged(self.config['artifact_root'],identity_of(actual),
                                       request['upload'],request['files'],checkout_sha=request['checkout_sha'])

    def process_publications(self):
        """SFTP has no shell/RPC privilege; authenticated project inbox supplies requests."""
        if not self.snapshot['complete'] or self.state['maintenance'] or not self.config.get('artifact_root'):
            return
        root=self.config['artifact_root']
        for repository, slug in artifacts.REPOSITORIES.items():
            try:
                with artifacts.directory(root,['staging',slug]) as parent:
                    uploads=sorted(os.listdir(parent))
                processed=0
                for upload in uploads:
                    if not re.fullmatch('[0-9a-f]{32}',upload):
                        continue
                    if processed>=32:
                        break
                    try:
                        with artifacts.directory(root,['responses',slug]) as responses:
                            try:
                                os.stat(upload+'.json',dir_fd=responses,follow_symlinks=False)
                                continue
                            except FileNotFoundError:
                                pass
                        with artifacts.directory(root,['staging',slug,upload]) as inbox:
                            request=artifacts.read_json(inbox,'request.json')
                        if (not isinstance(request,dict) or request.get('repository')!=repository
                                or request.get('upload')!=upload or request.get('operation')!='commit-artifacts'
                                or set(request)!={'operation','repository','run_id','attempt','producer_job_id',
                                                  'target','upload','files','checkout_sha'}):
                            raise ControllerError('publication-request-denied')
                        session=self.state['session']
                        if (not session or repository_of(session)!=repository
                                or session.get('job_id')!=request['producer_job_id']):
                            raise ControllerError('publication-session-denied')
                        result=self.commit_artifacts(request,repository,session['runner_name'],platform='windows')
                    except (ControllerError,artifacts.ArtifactError,OSError,ValueError,KeyError,TypeError):
                        # An upload without its final request is still transferring.
                        try:
                            with artifacts.directory(root,['staging',slug,upload]) as inbox:
                                os.stat('request.json',dir_fd=inbox,follow_symlinks=False)
                        except (OSError,artifacts.ArtifactError):
                            continue
                        result=dict(error='publication-rejected')
                    processed+=1
                    with artifacts.directory(root,['responses',slug]) as responses:
                        try:
                            artifacts.write_json(responses,upload+'.json',result)
                            os.fsync(responses)
                        except FileExistsError:
                            pass
            except (OSError,artifacts.ArtifactError):
                continue

    def tick(self):
        with self.lock:
            now=time.monotonic()
            if now<self.next_api:
                return
            tracked={run_key(v) for v in self.state['leases'].values()}
            tracked.update(self.state['artifact_runs'])
            if self.state['session'] and self.state['session'].get('run_id'):
                tracked.add(run_key(self.state['session']))
            snapshot=self.github.snapshot(tracked)
            self.snapshot=snapshot
            self.snapshot_time=time.monotonic() if snapshot['complete'] else 0
            if not snapshot['complete']:
                self.failures+=1
                self.next_api=now+min(300,60*2**min(self.failures-1,3))
                reconcile(snapshot,self.state,now)
                self.store.save(self.state)
                return
            self.failures=0
            terminal={run_key(r) for r in snapshot['runs'] if r['trusted'] and r['status']=='completed'}
            self.state['artifact_runs']=sorted(set(self.state['artifact_runs'])-terminal,key=str)
            # ponytail: immutable job IDs persist; compact against manifests if this state grows large.
            self.state['completed_jobs']=sorted(set(self.state['completed_jobs'])|
                {artifacts.qualified(repository_of(j),j['id']) for j in snapshot['jobs'] if run_key(j) in terminal
                 and j['status']=='completed' and type(j['id']) is int},key=str)
            try:
                snapshot['vm']=self.proxmox.status()
                upid=self.state.get('power_upid')
                snapshot['power_task_done']=True
                if self.state['power_task'] is not None:
                    snapshot['power_task_done']=self.proxmox.task_done(upid) if upid else self.proxmox.power_idle()
                    if snapshot['power_task_done']:
                        snapshot['vm']=self.proxmox.status()
                if snapshot['vm']=='running':
                    try:
                        snapshot['guest']=self.guest.status()
                    except ControllerError:
                        snapshot['guest']=None
                else:
                    snapshot['guest']=None
                before=json.loads(json.dumps(self.state))
                actions=reconcile(snapshot,self.state,now)
                if self.state['power_task'] is None:
                    self.state.pop('power_upid',None)
                if self.config['mode']=='observe':
                    self.state=before
                    self.state['observed_actions']=actions
                    self.state['diagnostic']='observe-only'
                    self.store.save(self.state)
                    return
                if self.config['mode']!='power':
                    raise ControllerError('invalid-controller-mode')
                # Workflow-owned pins survive uncertain state and are released only on terminal runs.
                for path,owners in list(self.state['pins'].items()):
                    remaining=[owner for owner in owners if owner in self.state['leases']]
                    if remaining:
                        self.state['pins'][path]=remaining
                    else:
                        del self.state['pins'][path]
                for candidate in queued_windows(snapshot):
                    try:
                        self.input_map(candidate)
                    except artifacts.ArtifactError:
                        pass  # Assigned job receives an explicit error map below.
                session=self.state['session']
                if session and session.get('job_id'):
                    actual=next((j for j in snapshot['jobs'] if j['id']==session['job_id'] and same_repository(j,session)),None)
                    if actual and actual['status']=='in_progress':
                        try:
                            mapping=self.input_map(actual)
                        except artifacts.ArtifactError:
                            mapping=dict(identity=identity_of(actual),map_path=artifacts.metadata_map(identity_of(actual)))
                            write_meta(self.config['artifact_root'],mapping['map_path'],dict(identity=mapping['identity'],error='full-rerun-required'))
                        write_meta(self.config['artifact_root'],'meta/sessions/'+session['runner_name']+'.json',
                                   dict(mapping,runner_name=session['runner_name']))
                for action in actions:
                    if action in ('start','shutdown'):
                        self.store.save(self.state)
                        self.state['power_upid']=getattr(self.proxmox,action)(207)
                    elif action=='start-session':
                        identifier=uuid.uuid4().hex
                        name='v8-ci-win-'+identifier
                        candidate=queued_windows(snapshot)[0]
                        repository=repository_of(candidate)
                        token=self.github.registration_token(repository) if isinstance(self.github,SharedGithub) else self.github.registration_token()
                        self.state['session']=dict(id=identifier,repository=repository,runner_name=name,started_at=now,job_id=None)
                        self.store.save(self.state)
                        self.guest.start_session(dict(session_id=identifier,repository=repository,runner_name=name,
                                                      labels=['v8-ci-windows'],registration_token=token))
                        token=None
                self.store.save(self.state)
            except (ControllerError,artifacts.ArtifactError,OSError,ValueError,KeyError):
                self.state.update(phase='UNKNOWN',idle_since=None,diagnostic='controller-operation-failed')
                self.store.save(self.state)

            self.process_publications()


def rpc(socket_path,request):
    with socket.socket(socket.AF_UNIX,socket.SOCK_STREAM) as connection:
        connection.settimeout(45)
        try:
            connection.connect(socket_path)
            connection.sendall(json.dumps(request).encode()+b'\n')
            with connection.makefile('rb') as stream:
                data=stream.readline(1024*1024+1)
            if len(data)>1024*1024:
                raise ControllerError('rpc-response-too-large')
            response=json.loads(data)
        except (OSError,ValueError):
            raise ControllerError('controller-unavailable') from None
    if response.get('error'):
        raise ControllerError(response['error'])
    return response


def serve(runtime):
    class Handler(socketserver.StreamRequestHandler):
        def handle(self):
            self.connection.settimeout(15)
            try:
                _,uid,_=struct.unpack('3i',self.connection.getsockopt(socket.SOL_SOCKET,socket.SO_PEERCRED,12))
                data=self.rfile.readline(16385)
                if len(data)>16384:
                    raise ControllerError('rpc-request-too-large')
                result=runtime.handle(json.loads(data),uid)
            except (ControllerError,artifacts.ArtifactError):
                result=dict(error='request-rejected')
            except (OSError,ValueError,KeyError,TypeError):
                result=dict(error='invalid-request')
            self.wfile.write(json.dumps(result).encode()+b'\n')
    path=Path(runtime.config['socket'])
    if path.exists():
        if not path.is_socket() or path.stat().st_uid!=os.getuid():
            raise ControllerError('unsafe-controller-socket')
        path.unlink()
    server=socketserver.ThreadingUnixStreamServer(str(path),Handler)
    server.daemon_threads=True
    import grp
    group=grp.getgrnam('v8-ci-workers').gr_gid
    os.chown(path.parent,-1,group)
    os.chmod(path.parent,0o750)
    os.chown(path,-1,group)
    os.chmod(path,0o660)
    thread=threading.Thread(target=server.serve_forever,daemon=True)
    thread.start()
    try:
        while True:
            runtime.tick()
            print(json.dumps(dict(phase=runtime.state['phase'],diagnostic=runtime.state['diagnostic'])),flush=True)
            time.sleep(60)
    finally:
        server.shutdown()
        server.server_close()
        path.unlink(missing_ok=True)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--socket',default='/run/v8-ci-controller/control.sock')
    commands=parser.add_subparsers(dest='operation',required=True)
    daemon=commands.add_parser('daemon')
    daemon.add_argument('--config',default='/etc/v8-ci-controller/config.json')
    commands.add_parser('status')
    maintenance=commands.add_parser('maintenance');maintenance.add_argument('value',choices=['on','off'])
    cleanup=commands.add_parser('cleanup');cleanup.add_argument('--dry-run',action='store_true')
    for name in ('acquire','release','current-job','resolve-inputs'):
        sub=commands.add_parser(name)
        sub.add_argument('--repository',default=None)
        sub.add_argument('--run-id',type=int,required=True)
        sub.add_argument('--attempt',type=int,required=True)
        if name=='current-job':
            sub.add_argument('--runner-name',required=True)
            sub.add_argument('--yaml-job',required=True)
            sub.add_argument('--target',required=True)
        if name=='resolve-inputs':
            sub.add_argument('--consumer-job-id',type=int,required=True)
    args=parser.parse_args()
    if args.operation=='daemon':
        config=json.loads(Path(args.config).read_text())
        for key in (args.config,config['github']['private_key'],config['proxmox']['token_file'],config['guest']['identity_file']):
            info=os.stat(key)
            if info.st_mode&0o077 or info.st_uid not in (0,os.getuid()):
                raise ControllerError('unsafe-controller-credentials')
        runtime=Runtime(config,StateStore(config['state_file']),(SharedGithub(config['github']) if 'repositories' in config['github'] else Github(config['github'])),Proxmox(config['proxmox']),Guest(config['guest']))
        serve(runtime)
        return
    request={key:value for key,value in vars(args).items() if key not in ('socket','value','config')}
    if request.get('repository') is None:
        request.pop('repository',None)
    if args.operation=='maintenance':
        request['enabled']=args.value=='on'
    deadline=time.monotonic()+900
    while True:
        result=rpc(args.socket,request)
        if args.operation!='acquire' or result.get('ready'):
            print(json.dumps(result))
            return
        if time.monotonic()>=deadline:
            raise ControllerError('guest-warmup-timeout')
        time.sleep(3)


if __name__=='__main__':
    try:
        main()
    except (ControllerError,artifacts.ArtifactError,OSError,ValueError):
        print('{"error":"controller-command-failed"}',file=sys.stderr)
        sys.exit(1)
