"""Temporary Linux filesystem proof of idle-only lock and empty directory migration."""
import json,pathlib,subprocess,sys,tempfile
repo=pathlib.Path(__file__).resolve().parents[2];script=(repo/'tools/migrate-readable-server-layout.py').read_text(encoding='utf-8-sig')
with tempfile.TemporaryDirectory(prefix='layout-migrate-') as tmp:
 root=pathlib.Path(tmp);old=root/'.input-store.lock';old.touch();inode=old.stat().st_ino
 version=root/'inputs/project/platform/8_5';version.mkdir(parents=True)
 (root/'inputs/project/.v8-ci-owner').write_text('a'*64)
 base=root/'inputs/project/base/test.dt';base.parent.mkdir();base.write_bytes(b'base')
 op=root/'ci-image-builds'/('a'*32)/('b'*64)/('c'*32);op.mkdir(parents=True);(op/'status').write_text('running\timage\t-\t-\t-\t-\n')
 def run():return subprocess.run([sys.executable,'-c',script],input=json.dumps(dict(Root=str(root),References=[],Resources=[])),capture_output=True,text=True)
 result=run();assert result.returncode!=0 and old.exists() and not (root/'locks/inputs.lock').exists()
 (op/'status').write_text('succeeded\tcomplete\t-\t-\t-\t-\n')
 result=run();assert result.returncode==0,result.stderr
 assert not old.exists() and (root/'locks/inputs.lock').stat().st_ino==inode
 assert not version.exists() and base.read_bytes()==b'base'
 result=run();assert result.returncode==0,result.stderr
 assert (root/'locks/inputs.lock').stat().st_ino==inode
 print('PASS idle gate, lock inode move, empty component removal, base preservation, repeat')
