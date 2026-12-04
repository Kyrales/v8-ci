"""Real Linux regression for readable image operation names and lock inode continuity."""
import base64,json,pathlib,subprocess,sys,tempfile
repo=pathlib.Path(__file__).resolve().parents[2]
assets=repo/'gui/V8Ci.Gui/Assets/Docker'
allocator=(assets/'readable-image-operation.py.template').read_text(encoding='utf-8-sig')
lock_script=(assets/'readable-storage-locks.py.template').read_text(encoding='utf-8-sig')
def run(script,payload):
 p=subprocess.run([sys.executable,'-c',script,base64.b64encode(json.dumps(payload).encode()).decode()],text=True,capture_output=True)
 assert p.returncode==0,p.stderr
 return p.stdout.strip()
with tempfile.TemporaryDirectory(prefix='readable-image-') as tmp:
 root=pathlib.Path(tmp)
 def request(operation,scope='server/project',create=True):
  return dict(Root=str(root),Legacy=str(root/'ci-image-builds'/scope/operation),Scope=scope,Label='v8_ci_gitlab',Id=operation,Create=create)
 first=pathlib.Path(run(allocator,request('a'*32)))
 assert first.parent.name=='v8_ci_gitlab' and len(first.name)>=19 and 'a'*32 not in str(first)
 assert run(allocator,request('a'*32,create=False))==str(first)
 second=pathlib.Path(run(allocator,request('b'*32)))
 assert second!=first
 peer=pathlib.Path(run(allocator,request('c'*32,'another/scope')))
 assert peer.parent.name=='v8_ci_gitlab-2'
 legacy=root/'ci-image-builds/server/project'/('d'*32)
 legacy.mkdir(parents=True)
 assert run(allocator,request('d'*32))==str(legacy)
 absent=request('e'*32,create=False)
 assert run(allocator,absent)==absent['Legacy'] and not pathlib.Path(absent['Legacy']).exists()
 old=root/'.input-store.lock';old.touch();inode=old.stat().st_ino
 run(lock_script,dict(Root=str(root),Locks=[['.input-store.lock','locks/inputs.lock']]))
 assert (root/'locks/inputs.lock').stat().st_ino==inode
 old.unlink()
 run(lock_script,dict(Root=str(root),Locks=[['.input-store.lock','locks/inputs.lock']]))
 assert (root/'locks/inputs.lock').stat().st_ino==inode and not old.exists()
 print('PASS readable image allocation, collision, recovery, legacy history, lock inode continuity')
