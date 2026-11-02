"""LAN artifact publication and retention. Local storage operations require Linux."""
from contextlib import contextmanager
import argparse
import ctypes
import glob
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import uuid


class ArtifactError(RuntimeError):
    pass


def safe_parts(value):
    if not isinstance(value, str) or not value or any(c in value for c in '\\:<>"|?*') or any(ord(c) < 32 for c in value):
        raise ArtifactError('unsafe-path')
    parts = value.split('/')
    if any(p in ('', '.', '..') for p in parts):
        raise ArtifactError('unsafe-path')
    return parts


def validate_identity(identity):
    fields = {'repository', 'workflow', 'run_id', 'run_attempt', 'producer_job_id', 'target', 'sha'}
    if set(identity) != fields or identity['repository'] not in REPOSITORIES:
        raise ArtifactError('invalid-identity')
    for key in ('run_id', 'run_attempt', 'producer_job_id'):
        if type(identity[key]) is not int or identity[key] <= 0:
            raise ArtifactError('numeric-rest-id-required')
    for key in ('workflow', 'target'):
        if not isinstance(identity[key], str) or not re.fullmatch(r'[A-Za-z0-9_.-]{1,100}', identity[key]):
            raise ArtifactError('invalid-identity')
        safe_parts(identity[key])
    if not isinstance(identity['sha'], str) or not re.fullmatch(r'[0-9a-f]{40}|[0-9a-f]{64}', identity['sha']):
        raise ArtifactError('invalid-sha')


REPOSITORIES = {'Kyrales/v8-ci': 'Kyrales_v8-ci', 'Kyrales/Merilo_1C': 'Kyrales_Merilo_1C'}

def metadata_map(identity):
    prefix = '' if identity['repository'] == 'Kyrales/v8-ci' else REPOSITORIES[identity['repository']]+'/'
    return f'meta/maps/{prefix}{identity["run_id"]}-{identity["run_attempt"]}-{identity["producer_job_id"]}.json'

def qualified(repository, value):
    return value if repository == 'Kyrales/v8-ci' else f'{repository}:{value}'


def receipt_path(identity):
    validate_identity(identity)
    return f'meta/commits/{REPOSITORIES[identity["repository"]]}/{identity["run_id"]}-{identity["run_attempt"]}-{identity["producer_job_id"]}-{identity["target"]}.json'


def manifest_digest(manifest):
    return hashlib.sha256(json.dumps(manifest, sort_keys=True, separators=(',', ':')).encode()).hexdigest()


def validate_receipt(receipt, manifest):
    if receipt != dict(path=namespace(manifest['identity']), manifest_sha256=manifest_digest(manifest)):
        raise ArtifactError('publication-receipt-mismatch')


def require_receipt(root, manifest):
    try:
        parts = safe_parts(receipt_path(manifest['identity']))
        with directory(root, parts[:-1]) as parent:
            validate_receipt(read_json(parent, parts[-1]), manifest)
    except (OSError, ArtifactError) as error:
        raise ArtifactError('untrusted-legacy-or-missing-publication-receipt') from error


def rename_noreplace(source, destination, parent):
    # Linux/ext4 is an explicit prerequisite; never fall back to overwriting rename.
    rename = ctypes.CDLL(None, use_errno=True).renameat2
    rename.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    rename.restype = ctypes.c_int
    if rename(parent, source.encode(), parent, destination.encode(), 1):
        error = ctypes.get_errno()
        raise OSError(error, os.strerror(error))

def namespace(identity):
    validate_identity(identity)
    return '/'.join(['data', REPOSITORIES[identity['repository']], identity['workflow'], str(identity['run_id']),
                     str(identity['run_attempt']), str(identity['producer_job_id']), identity['target']])


def resolve_input(run_id, sha, target, consumer_attempt, jobs, *, repository='Kyrales/v8-ci'):
    matches = [j for j in jobs if j.get('repository') == repository
               and j.get('run_id') == run_id and j.get('sha') == sha
               and j.get('target') == target and j.get('run_attempt', 0) <= consumer_attempt]
    current = [j for j in matches if j['run_attempt'] == consumer_attempt]
    if current and any(j.get('status') != 'completed' or j.get('conclusion') != 'success' for j in current):
        raise ArtifactError('current-producer-not-successful')
    successful = [j for j in matches if j.get('status') == 'completed' and j.get('conclusion') == 'success']
    if not successful:
        raise ArtifactError('full-rerun-required')
    latest_attempt = max(j['run_attempt'] for j in successful)
    latest = [j for j in successful if j['run_attempt'] == latest_attempt]
    if len(latest) != 1:
        raise ArtifactError('ambiguous-producer')
    identity = {key: latest[0][key] for key in IDENTITY_FIELDS}
    return dict(identity, path=namespace(identity))


IDENTITY_FIELDS = ('repository', 'workflow', 'run_id', 'run_attempt', 'producer_job_id', 'target', 'sha')


def require_volume(root):
    if os.name != 'posix' or not os.path.ismount(root):
        raise ArtifactError('artifact-mount-missing')
    fd = os.open(Path(root) / '.v8ci-volume.json', os.O_RDONLY | os.O_NOFOLLOW)
    with os.fdopen(fd, 'r') as stream:
        info = os.fstat(stream.fileno())
        if info.st_uid != 0 or info.st_mode & 0o022 or not stat.S_ISREG(info.st_mode):
            raise ArtifactError('unsafe-volume-marker')
        marker = json.loads(stream.read(4096))
    result = subprocess.run(['findmnt', '-n', '-o', 'SOURCE,FSTYPE', '-T', str(root)], capture_output=True, text=True, timeout=10)
    fsid = subprocess.run(['stat','-f','-c','%i',str(root)],capture_output=True,text=True,timeout=10)
    if (result.returncode or fsid.returncode or result.stdout.split()!=[marker.get('source'),'ext4']
            or fsid.stdout.strip()!=marker.get('fsid')):
        raise ArtifactError('artifact-volume-mismatch')
    if shutil.disk_usage('/').free < 20 * 1024**3:
        raise ArtifactError('root-free-reserve-below-20GiB')


@contextmanager
def directory(root, parts=(), create=False, mode=0o750):
    fd = None
    try:
        fd = os.open(root, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        require_volume(root)
        if os.fstat(fd).st_dev != os.stat(root).st_dev:
            raise ArtifactError('artifact-volume-changed')
        for part in parts:
            created = False
            if create:
                try:
                    os.mkdir(part, mode=mode, dir_fd=fd)
                    created = True
                except FileExistsError:
                    pass
            child = os.open(part, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=fd)
            if created:
                os.fchmod(child, mode | (os.fstat(child).st_mode & stat.S_ISGID))
            os.close(fd)
            fd = child
        yield fd
    except (OSError, ValueError) as error:
        raise ArtifactError('artifact-filesystem-error') from error
    finally:
        if fd is not None:
            os.close(fd)


def write_json(fd, name, value, mode=0o640):
    temporary = name + '.partial-' + uuid.uuid4().hex
    output = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, mode, dir_fd=fd)
    os.fchmod(output, mode)
    with os.fdopen(output, 'w', encoding='utf-8') as stream:
        json.dump(value, stream, sort_keys=True)
        stream.flush()
        os.fsync(stream.fileno())
    rename_noreplace(temporary, name, fd)
    os.fsync(fd)


def read_json(fd, name):
    source = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=fd)
    with os.fdopen(source, 'r', encoding='utf-8') as stream:
        if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
            raise ArtifactError('not-a-regular-file')
        data = stream.read(2 * 1024 * 1024 + 1)
        if len(data) > 2 * 1024 * 1024:
            raise ArtifactError('manifest-too-large')
        return json.loads(data)


def copy_file(source, directory_fd, name, *, allow_source_hardlinks=False):
    input_fd = os.dup(source) if isinstance(source, int) else os.open(source, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with os.fdopen(input_fd, 'rb') as src:
        info = os.fstat(src.fileno())
        if not stat.S_ISREG(info.st_mode) or (info.st_nlink != 1 and not allow_source_hardlinks):
            raise ArtifactError('source-not-a-regular-file')
        output_fd = os.open(name, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o640, dir_fd=directory_fd)
        os.fchmod(output_fd, 0o640)
        with os.fdopen(output_fd, 'wb') as dst:
            digest = hashlib.sha256()
            size = 0
            while chunk := src.read(1024 * 1024):
                if size + len(chunk) > min(info.st_size, 2 * 1024**3):
                    raise ArtifactError('artifact-file-too-large')
                dst.write(chunk)
                digest.update(chunk)
                size += len(chunk)
            dst.flush()
            os.fsync(dst.fileno())
        after = os.fstat(src.fileno())
        if (after.st_size, after.st_mtime_ns, after.st_ctime_ns, after.st_nlink) != (info.st_size, info.st_mtime_ns, info.st_ctime_ns, info.st_nlink):
            raise ArtifactError('staging-changed-during-copy')
        return {'size': size, 'sha256': digest.hexdigest()}


def publish(root, identity, files, *, now=None, checkout_sha=None, publication_id=None):
    path = namespace(identity)
    if not files or 'manifest.json' in files:
        raise ArtifactError('invalid-artifact-files')
    for relative in files:
        safe_parts(relative)
    parts = safe_parts(path)
    temporary = parts[-1] + '.partial-' + uuid.uuid4().hex
    manifest = dict(identity=identity, path=path, created=time.time() if now is None else now,
                    checkout_sha=checkout_sha or identity['sha'],files={})
    manifest['publication_id'] = publication_id or uuid.uuid4().hex
    with directory(root, parts[:-1], create=True) as parent:
        os.mkdir(temporary, mode=0o700, dir_fd=parent)
        fd = os.open(temporary, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=parent)
        try:
            for relative, source in files.items():
                segments = safe_parts(relative)
                target = os.dup(fd)
                try:
                    for segment in segments[:-1]:
                        created = False
                        try:
                            os.mkdir(segment, mode=0o750, dir_fd=target)
                            created = True
                        except FileExistsError:
                            pass
                        child = os.open(segment, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=target)
                        if created:
                            os.fchmod(child, 0o750 | (os.fstat(child).st_mode & stat.S_ISGID))
                        os.close(target)
                        target = child
                    manifest['files'][relative] = copy_file(source, target, segments[-1])
                finally:
                    os.close(target)
            write_json(fd, 'manifest.json', manifest)
            os.fchmod(fd, 0o750 | (os.fstat(fd).st_mode & stat.S_ISGID))
            os.fsync(fd)
            rename_noreplace(temporary, parts[-1], parent)
            os.fsync(parent)
        except OSError as error:
            raise ArtifactError('artifact-publication-incomplete') from error
        finally:
            os.close(fd)
    receipt = safe_parts(receipt_path(identity))
    with directory(root, receipt[:-1], create=True) as parent:
        write_json(parent, receipt[-1], dict(path=path, manifest_sha256=manifest_digest(manifest)))
        os.fsync(parent)
    return manifest


def validate_upload(upload, files):
    if not isinstance(upload, str) or not re.fullmatch('[0-9a-f]{32}', upload):
        raise ArtifactError('invalid-upload')
    if (not isinstance(files, list) or not 1 <= len(files) <= 512
            or any(not isinstance(name, str) or len(name) > 1024 for name in files)
            or len(set(files)) != len(files) or {'manifest.json','request.json','request.partial'} & set(files)):
        raise ArtifactError('invalid-artifact-files')
    for name in files:
        if len(safe_parts(name)) > 24:
            raise ArtifactError('artifact-path-too-deep')


def commit_staged(root, identity, upload, files, *, checkout_sha):
    """Only the controller calls this: copy pinned staging fds into new final inodes."""
    validate_identity(identity)
    validate_upload(upload, files)
    try:
        with directory(root, safe_parts(namespace(identity))) as final:
            existing = read_json(final, 'manifest.json')
        if (existing.get('legacy_unverified') or existing.get('publication_id') != upload or existing.get('identity') != identity
                or existing.get('checkout_sha') != checkout_sha or sorted(existing['files']) != sorted(files)):
            raise ArtifactError('artifact-already-published')
        # Recover a lost response (or crash before writing the commit receipt) without
        # reading producer bytes again. Only controller-created final files qualify.
        receipt = safe_parts(receipt_path(identity))
        with directory(root, receipt[:-1], create=True) as parent:
            try:
                write_json(parent, receipt[-1], dict(path=existing['path'], manifest_sha256=manifest_digest(existing)))
                os.fsync(parent)
            except FileExistsError:
                validate_receipt(read_json(parent, receipt[-1]), existing)
        return existing
    except ArtifactError as error:
        if not isinstance(error.__cause__, FileNotFoundError):
            raise
    except FileNotFoundError:
        pass
    sources = {}
    total = 0
    try:
        for name in files:
            parts = safe_parts(name)
            with directory(root, ['staging', REPOSITORIES[identity['repository']], upload, *parts[:-1]]) as parent:
                fd = os.open(parts[-1], os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=parent)
            sources[name] = fd
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode) or info.st_nlink != 1
                    or info.st_dev != os.stat(root).st_dev or info.st_size > 2 * 1024**3):
                raise ArtifactError('unsafe-staged-file')
            total += info.st_size
            if total > 4 * 1024**3:
                raise ArtifactError('artifact-upload-too-large')
        return publish(root, identity, sources, checkout_sha=checkout_sha, publication_id=upload)
    except OSError as error:
        raise ArtifactError('artifact-staging-error') from error
    finally:
        for fd in sources.values():
            os.close(fd)


def publication_request(identity, upload, files, checkout_sha):
    validate_upload(upload, list(files))
    request = dict(operation='commit-artifacts', repository=identity['repository'],
                   run_id=identity['run_id'], attempt=identity['run_attempt'],
                   producer_job_id=identity['producer_job_id'], target=identity['target'],
                   upload=upload, files=list(files), checkout_sha=checkout_sha)
    if len(json.dumps(request).encode()) > 16000:
        raise ArtifactError('publication-request-too-large')
    return request


def publish_local(config, identity, files, checkout_sha):
    from controller import rpc
    upload = uuid.uuid4().hex
    request = publication_request(identity, upload, files, checkout_sha)
    root = config['artifact_root']
    with directory(root, ['staging', REPOSITORIES[identity['repository']], upload], create=True, mode=0o770):
        for relative, source in files.items():
            parts = safe_parts(relative)
            with directory(root, ['staging', REPOSITORIES[identity['repository']], upload, *parts[:-1]], create=True, mode=0o770) as parent:
                # Cargo links its release executable to deps/. This producer-side
                # copy creates a new single-link staging inode; controller-side
                # copies keep the strict no-hardlinks default.
                copy_file(source, parent, parts[-1], allow_source_hardlinks=True)
    return rpc(config['socket'], request)


def validate_manifest(manifest, identity, expected_checkout_sha=None):
    if manifest.get('identity')!=identity or manifest.get('path')!=namespace(identity) or not manifest.get('files'):
        raise ArtifactError('artifact-identity-mismatch')
    checkout=manifest.get('checkout_sha')
    if not isinstance(checkout,str) or not re.fullmatch(r'[0-9a-f]{40}|[0-9a-f]{64}',checkout):
        raise ArtifactError('artifact-checkout-sha-missing')
    if expected_checkout_sha is not None and checkout!=expected_checkout_sha:
        raise ArtifactError('artifact-checkout-sha-mismatch')


def verify(root, manifest, expected_sha, expected_checkout_sha=None):
    identity = manifest.get('identity', {key: manifest.get(key) for key in IDENTITY_FIELDS})
    expected_path = namespace(identity)
    if identity['sha'] != expected_sha or manifest['path'] != expected_path:
        raise ArtifactError('artifact-identity-mismatch')
    try:
        with directory(root, safe_parts(expected_path)) as fd:
            stored = read_json(fd, 'manifest.json')
            validate_manifest(stored,identity,expected_checkout_sha)
            require_receipt(root, stored)
            for relative, expected in stored['files'].items():
                parts = safe_parts(relative)
                source = os.dup(fd)
                try:
                    for part in parts[:-1]:
                        child = os.open(part, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=source)
                        os.close(source)
                        source = child
                    input_fd = os.open(parts[-1], os.O_RDONLY | os.O_NOFOLLOW, dir_fd=source)
                    with os.fdopen(input_fd, 'rb') as stream:
                        if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
                            raise ArtifactError('artifact-not-regular')
                        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
                        if digest != expected['sha256'] or os.fstat(stream.fileno()).st_size != expected['size']:
                            raise ArtifactError('artifact-hash-mismatch')
                finally:
                    os.close(source)
    except (OSError, ArtifactError) as error:
        raise ArtifactError('full-rerun-required: artifact unavailable or corrupt') from error


def _candidates(fd, parts=()):
    for name in os.listdir(fd):
        try:
            child = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=fd)
        except OSError:
            continue
        try:
            if len(parts) == 5:
                yield fd, name, child, ('data', *parts, name)
            else:
                yield from _candidates(child, (*parts, name))
        finally:
            os.close(child)


def _remove_contents(fd):
    for name in os.listdir(fd):
        try:
            child = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=fd)
        except OSError as error:
            if error.errno not in (20, 40):  # regular file or symlink; never follow it
                raise
            os.unlink(name, dir_fd=fd)
        else:
            try:
                _remove_contents(child)
            finally:
                os.close(child)
            os.rmdir(name, dir_fd=fd)


def cleanup(root, now, pinned, completed, *, dry_run=True):
    """Caller holds controller's storage lock; completed comes from a full API snapshot."""
    removed = []
    with directory(root, ('data',)) as data:
        for parent, name, child, parts in _candidates(data):
            path = '/'.join(parts)
            if path in pinned or not parts[-2].isdigit() or qualified(next((r for r,n in REPOSITORIES.items() if n == parts[1]), None), int(parts[-2])) not in completed:
                continue
            try:
                manifest = read_json(child, 'manifest.json')
                identity = manifest['identity']
                expected = namespace(identity)
                partial = path.startswith(expected + '.partial-')
                if path != expected and not partial:
                    continue
                created = float(manifest['created'])
            except FileNotFoundError:
                if '.partial-' not in name:
                    continue
                created = os.fstat(child).st_mtime
            except (OSError, ValueError, KeyError, ArtifactError):
                continue
            if now - created < 7 * 86400:
                continue
            removed.append(path)
            if not dry_run:
                _remove_contents(child)
                os.rmdir(name, dir_fd=parent)
    return {'removed': sorted(removed), 'dry_run': dry_run}


def cleanup_staging(root, now, active_repositories, *, dry_run=True):
    removed=[]
    for repository,slug in REPOSITORIES.items():
        if repository in active_repositories:
            continue
        try:
            with directory(root,['staging',slug]) as parent:
                for upload in os.listdir(parent):
                    if not re.fullmatch('[0-9a-f]{32}',upload):
                        continue
                    child=os.open(upload,os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW,dir_fd=parent)
                    try:
                        modified=os.fstat(child).st_mtime
                        with directory(root,['responses',slug]) as responses:
                            try:
                                modified=max(modified,os.stat(upload+'.json',dir_fd=responses,follow_symlinks=False).st_mtime)
                            except FileNotFoundError:
                                pass
                            if now-modified<7*86400:
                                continue
                            removed.append('staging/'+slug+'/'+upload)
                            if not dry_run:
                                _remove_contents(child)
                                os.rmdir(upload,dir_fd=parent)
                                try: os.unlink(upload+'.json',dir_fd=responses)
                                except FileNotFoundError: pass
                    finally:
                        os.close(child)
        except (OSError,ArtifactError):
            continue
    return sorted(removed)


def validate_session_pointer(pointer, runner_name, run_id, attempt, sha):
    identity = pointer['identity']
    validate_identity(identity)
    expected_map = metadata_map(identity)
    if (pointer.get('runner_name') != runner_name or identity['run_id'] != run_id
            or identity['run_attempt'] != attempt or identity['sha'] != sha
            or pointer.get('map_path') != expected_map):
        raise ArtifactError('session-pointer-identity-mismatch')
    safe_parts(pointer['map_path'])
    return pointer


def wait_session_pointer(read, *, clock=time.monotonic, sleep=time.sleep):
    deadline = clock() + 180
    while True:
        try:
            return read()
        except (ArtifactError, FileNotFoundError):
            if clock() >= deadline:
                raise ArtifactError('session-map-timeout') from None
            sleep(min(3, deadline - clock()))


class Sftp:
    def __init__(self, config):
        self.config = config
        if config['host'] != '192.168.1.145' or config['user'] not in ('v8-ci-artifacts', 'v8-ci-sftp', 'merilo-sftp'):
            raise ArtifactError('storage-endpoint-denied')

    def command(self):
        c = self.config
        return ['sftp', '-F', 'NUL' if os.name == 'nt' else '/dev/null', '-b', '-',
                '-i', c['identity_file'], '-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=yes',
                '-o', 'IdentitiesOnly=yes', '-o', 'IdentityAgent=none',
                '-o', 'PreferredAuthentications=publickey', '-o', 'GlobalKnownHostsFile=none',
                '-o', f'UserKnownHostsFile={c["known_hosts"]}', '-o', 'UpdateHostKeys=no',
                '-o', 'ConnectTimeout=10', f'{c["user"]}@{c["host"]}']

    @staticmethod
    def quote(value):
        value = str(value).replace('\\', '/')
        if any(ord(c) < 32 for c in value) or '"' in value:
            raise ArtifactError('unsafe-transfer-path')
        return '"' + value + '"'

    def batch(self, commands, timeout=1800):
        try:
            result = subprocess.run(self.command(), input='\n'.join(commands) + '\n',
                                    text=True, encoding='utf-8', capture_output=True, timeout=timeout)
        except (OSError, subprocess.TimeoutExpired) as error:
            raise ArtifactError('sftp-unavailable') from error
        if result.returncode:
            raise ArtifactError('sftp-transfer-failed')

    def get_json(self, path, timeout=20):
        safe_parts(path)
        with tempfile.TemporaryDirectory() as temp:
            output = Path(temp) / 'value.json'
            self.batch([f'get {self.quote("/"+path)} {self.quote(output)}'],timeout=timeout)
            if output.stat().st_size > 2 * 1024**2:
                raise ArtifactError('manifest-too-large')
            return json.loads(output.read_text(encoding='utf-8'))

    def publish(self, identity, files, checkout_sha=None):
        path = namespace(identity)
        if not files or 'manifest.json' in files:
            raise ArtifactError('invalid-artifact-files')
        upload = uuid.uuid4().hex
        request = publication_request(identity, upload, files, checkout_sha or identity['sha'])
        expected_user = {'Kyrales/v8-ci': 'v8-ci-sftp', 'Kyrales/Merilo_1C': 'merilo-sftp'}[identity['repository']]
        if self.config['user'] != expected_user:
            raise ArtifactError('project-sftp-principal-mismatch')
        staged = 'staging/' + REPOSITORIES[identity['repository']] + '/' + upload
        directories = set()
        manifest = dict(identity=identity, path=path, created=time.time(),checkout_sha=checkout_sha or identity['sha'],files={})
        commands = []
        def mkdirs(relative):
            parts = safe_parts(relative)
            for index in range(1, len(parts)+1):
                directory = '/' + '/'.join(parts[:index])
                if directory not in directories:
                    commands.append(f'-mkdir {self.quote(directory)}')
                    directories.add(directory)
        mkdirs(staged)
        for relative, source in files.items():
            safe_parts(relative)
            source = Path(source)
            if source.is_symlink() or not source.is_file():
                raise ArtifactError('source-not-a-regular-file')
            with source.open('rb') as stream:
                manifest['files'][relative] = dict(size=os.fstat(stream.fileno()).st_size,
                                                  sha256=hashlib.file_digest(stream, 'sha256').hexdigest())
            if '/' in relative:
                mkdirs(staged + '/' + relative.rsplit('/', 1)[0])
            commands.append(f'put {self.quote(source.absolute())} {self.quote("/"+staged+"/"+relative)}')
        self.batch(commands)
        # Read back uploaded bytes before publishing a manifest; no remote shell required.
        with tempfile.TemporaryDirectory() as temp:
            for index, (relative, expected) in enumerate(manifest['files'].items()):
                output = Path(temp) / str(index)
                self.batch([f'get {self.quote("/"+staged+"/"+relative)} {self.quote(output)}'])
                with output.open('rb') as stream:
                    if output.stat().st_size != expected['size'] or hashlib.file_digest(stream, 'sha256').hexdigest() != expected['sha256']:
                        raise ArtifactError('sftp-upload-verification-failed')
                output.unlink()
            local_request = Path(temp) / 'request.json'
            local_request.write_text(json.dumps(request), encoding='utf-8')
            self.batch([f'put {self.quote(local_request)} {self.quote("/"+staged+"/request.partial")}',
                        f'rename {self.quote("/"+staged+"/request.partial")} {self.quote("/"+staged+"/request.json")}'])
        deadline = time.monotonic() + 300
        while time.monotonic() < deadline:
            try:
                response = self.get_json(f'responses/{REPOSITORIES[identity["repository"]]}/{upload}.json')
            except ArtifactError:
                time.sleep(2)
                continue
            if 'error' in response:
                raise ArtifactError('controller-publication-rejected')
            validate_manifest(response, identity, checkout_sha or identity['sha'])
            if response['files'] != manifest['files']:
                raise ArtifactError('controller-upload-hash-mismatch')
            validate_receipt(self.get_json(receipt_path(identity)), response)
            return response
        raise ArtifactError('controller-publication-timeout')

    def fetch(self, ref, expected_sha, destination, checkout_sha=None):
        identity = {key: ref[key] for key in IDENTITY_FIELDS}
        path = namespace(identity)
        if identity['sha'] != expected_sha or ref['path'] != path:
            raise ArtifactError('artifact-identity-mismatch')
        manifest = self.get_json(path+'/manifest.json')
        validate_manifest(manifest,identity,checkout_sha)
        validate_receipt(self.get_json(receipt_path(identity)), manifest)
        destination = Path(destination).absolute()
        with tempfile.TemporaryDirectory() as temp:
            for index, (relative, expected) in enumerate(manifest['files'].items()):
                parts = safe_parts(relative)
                output = Path(temp) / str(index)
                self.batch([f'get {self.quote("/"+path+"/"+relative)} {self.quote(output)}'])
                with output.open('rb') as stream:
                    if output.stat().st_size != expected['size'] or hashlib.file_digest(stream, 'sha256').hexdigest() != expected['sha256']:
                        raise ArtifactError('artifact-hash-mismatch')
                target = destination.joinpath(*parts)
                for parent in (target, *target.parents):
                    if parent.is_symlink():
                        raise ArtifactError('unsafe-download-destination')
                target.parent.mkdir(parents=True, exist_ok=True)
                with target.open('xb') as stream, output.open('rb') as source:
                    shutil.copyfileobj(source, stream)
        return manifest


def job_context(config,target):
    from controller import rpc
    run_id,attempt=int(os.environ['GITHUB_RUN_ID']),int(os.environ['GITHUB_RUN_ATTEMPT'])
    repository=os.environ.get('GITHUB_REPOSITORY','Kyrales/v8-ci')
    if repository not in REPOSITORIES:
        raise ArtifactError('repository-denied')
    checkout=os.environ['GITHUB_SHA']
    source=checkout
    if os.environ.get('GITHUB_EVENT_NAME')=='pull_request':
        source=json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text(encoding='utf-8'))['pull_request']['head']['sha']
    runner=os.environ['RUNNER_NAME']
    if os.name=='nt':
        if not re.fullmatch(r'v8-ci-win-[a-zA-Z0-9-]{1,80}',runner):
            raise ArtifactError('invalid-runner-name')
        client=Sftp(config['sftp'])
        deadline=time.monotonic()+180
        pointer=wait_session_pointer(lambda:client.get_json('meta/sessions/'+runner+'.json',
                                                          timeout=max(.1,min(20,deadline-time.monotonic()))))
        validate_session_pointer(pointer,runner,run_id,attempt,source)
        identity=pointer['identity']
        if identity['repository'] != repository:
            raise ArtifactError('repository-mismatch')
        if identity['target']!=target:
            raise ArtifactError('job-target-mismatch')
        return identity,pointer['map_path'],checkout
    identity=rpc(config['socket'],dict(operation='current-job',repository=repository,run_id=run_id,attempt=attempt,
                                     runner_name=runner,yaml_job=os.environ['GITHUB_JOB'],target=target))
    if identity['sha']!=source:
        raise ArtifactError('job-source-sha-mismatch')
    return identity,None,checkout


def load_config(path):
    config=json.loads(Path(path).read_text(encoding='utf-8-sig'))
    if os.name=='nt' and 'principals' in config:
        result=subprocess.run(['C:/Windows/System32/whoami.exe','/user','/fo','csv','/nh'],
                              capture_output=True,text=True,check=True,timeout=10)
        sids=re.findall(r'S-1-5-[0-9-]+',result.stdout)
        if len(sids)!=1 or sids[0] not in config['principals']:
            raise ArtifactError('windows-project-principal-denied')
        config=json.loads(Path(config['principals'][sids[0]]).read_text(encoding='utf-8-sig'))
    return config


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--config',default='C:/ProgramData/V8CiArtifacts/config.json' if os.name=='nt' else '/etc/v8-ci-worker.json')
    sub=parser.add_subparsers(dest='operation',required=True)
    publish_parser=sub.add_parser('publish');publish_parser.add_argument('--target',required=True)
    publish_parser.add_argument('--file',action='append',default=[],help='relative-artifact-path=local-file')
    publish_parser.add_argument('--include',action='append',default=[],help='workspace glob; preserves relative paths')
    fetch_parser=sub.add_parser('fetch');fetch_parser.add_argument('--job-target',required=True)
    fetch_parser.add_argument('--target',required=True);fetch_parser.add_argument('--destination',required=True)
    cleanup_parser=sub.add_parser('cleanup');cleanup_parser.add_argument('--dry-run',action='store_true')
    args=parser.parse_args()
    config=load_config(args.config)
    from controller import rpc
    if args.operation=='cleanup':
        print(json.dumps(rpc(config['socket'],dict(operation='cleanup',dry_run=args.dry_run))))
        return
    target=args.target if args.operation=='publish' else args.job_target
    identity,map_path,checkout=job_context(config,target)
    if args.operation=='publish':
        actual=subprocess.run(['git','rev-parse','HEAD'],capture_output=True,text=True,check=True).stdout.strip()
        if actual!=checkout:
            raise ArtifactError('checkout-does-not-match-job')
        files={}
        for value in args.file:
            alias,source=value.split('=',1)
            safe_parts(alias);files[alias]=Path(source)
        for pattern in args.include:
            for source in glob.glob(pattern,recursive=True):
                path=Path(source)
                if path.is_symlink():
                    raise ArtifactError('symlink-source-denied')
                if path.is_file():
                    alias=path.as_posix();safe_parts(alias);files[alias]=path
        if os.name=='nt':
            manifest=Sftp(config['sftp']).publish(identity,files,checkout_sha=checkout)
        else:
            manifest=publish_local(config,identity,files,checkout)
        print(json.dumps(dict(identity=identity,path=manifest['path'],files=list(manifest['files']))))
        summary=os.environ.get('GITHUB_STEP_SUMMARY')
        if summary:
            with open(summary,'a',encoding='utf-8') as stream:
                stream.write(f'\nArtifacts: `{manifest["path"]}` on homelander (LAN/SFTP).\n')
                stream.write(f'Repository: `{identity["repository"]}`, workflow: `{identity["workflow"]}`.\n')
                stream.write(f'Run: `{identity["run_id"]}`, attempt: `{identity["run_attempt"]}`, job: `{identity["producer_job_id"]}`.\n')
                stream.write(f'Source SHA: `{identity["sha"]}`; checkout SHA: `{checkout}`.\n\nVerified files:\n\n')
                for name in sorted(manifest['files']):
                    stream.write(f'- `{name}`\n')
        return
    if map_path is None:
        mapping=rpc(config['socket'],dict(operation='resolve-inputs',repository=identity['repository'],run_id=identity['run_id'],
                                        attempt=identity['run_attempt'],consumer_job_id=identity['producer_job_id']))
        map_path=mapping['map_path']
    client=Sftp(config['sftp'])
    mapping=client.get_json(map_path)
    if mapping.get('identity')!=identity or mapping.get('error'):
        raise ArtifactError('full-rerun-required')
    ref=mapping['inputs'].get(args.target)
    if ref is None:
        raise ArtifactError('input-target-not-authorized')
    manifest=client.fetch(ref,identity['sha'],args.destination,checkout_sha=checkout)
    print(json.dumps(dict(path=manifest['path'],files=list(manifest['files']))))


if __name__=='__main__':
    try:
        main()
    except (ArtifactError,OSError,ValueError,KeyError,subprocess.CalledProcessError) as error:
        # Only our fixed diagnostics are safe to print; transport/native errors are opaque.
        message=str(error) if isinstance(error,ArtifactError) else 'artifact-command-failed'
        print(json.dumps(dict(error=message)),file=sys.stderr)
        sys.exit(1)
