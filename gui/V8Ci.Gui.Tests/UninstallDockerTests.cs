using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Tests;

public sealed class UninstallDockerTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task DockerInventoryReadsStoppedContainersWithoutExposingEnvironment()
    {
        var source = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false);
        var harness = "script = " + JsonSerializer.Serialize(source) + "\n" + """
import base64, contextlib, io, json, subprocess, sys, types
cid = 'a' * 64
network_id = 'network-a'
def run(args, **kw):
 if args[1]=='info': output='engine'
 elif args[1:3]==['container','ls']:
  assert '--all' in args
  output=cid
 elif args[1:3]==['container','inspect']:
  output=json.dumps([dict(Id=cid, Image='sha256:image-a', State=dict(Running=False,Status='exited'),
      Name='/external', Config=dict(Env=['SECRET=private'],Labels={}),
      Mounts=[dict(Type='volume',Name='data',Source='/var/lib/docker/volumes/data/_data'),
              dict(Type='bind',Source='/srv/external')],
      NetworkSettings=dict(Networks=dict(service=dict(NetworkID=network_id))))])
 elif args[1:3]==['volume','ls']: output='data'
 elif args[1:3]==['volume','inspect']: output=json.dumps([dict(Name='data',Options=dict(device='/srv/device'))])
 elif args[1:3]==['network','inspect']: return types.SimpleNamespace(returncode=1,stdout='',stderr='')
 elif args[1:3]==['network','ls']: output='b'*64+'\tbridge\n'+'c'*64+'\tother'
 else: raise AssertionError(args)
 return types.SimpleNamespace(returncode=0,stdout=output,stderr='')
subprocess.run=run
sys.argv=['probe',base64.b64encode(json.dumps(dict(Mode='containers',EngineId='engine')).encode()).decode()]
output=io.StringIO()
with contextlib.redirect_stdout(output): exec(script,{'__name__':'__main__'})
assert 'SECRET' not in output.getvalue() and 'private' not in output.getvalue()
report=json.loads(output.getvalue())
assert not report['Partial']
assert report['Networks']=={'c'*64:dict(Name='other',Proof=None)}
assert report['Containers']==[dict(Id=cid,ImageId='sha256:image-a',Running=False,Volumes=['data'],
 BindSources=['/srv/device','/srv/external','/var/lib/docker/volumes/data/_data'],Networks=['network-a'],Evidence=None)]
network_id=''
output=io.StringIO()
with contextlib.redirect_stdout(output): exec(script,{'__name__':'__main__'})
assert json.loads(output.getvalue())['Partial'], output.getvalue()
""";
        await RunHarnessAsync(harness);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RemovesOnlyOwnedDockerNetworksWithoutForeignEndpoints()
    {
        var source = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false);
        var harness = "script = " + JsonSerializer.Serialize(source) + "\n" + """
import base64, contextlib, io, json, os, socket, struct, subprocess, sys, types
network='a'*64
container='b'*64
scope='c'*64
nonce='d'*32
name='v8-ci-network-'+nonce
labels={'io.v8-ci.network.schema':'1','io.v8-ci.network.installation':scope,'io.v8-ci.network.nonce':nonce}
attached=False
removed=[]
def run(args, **kw):
 if args[1]=='--host': args=args[:1]+args[3:]
 command=args[1:3]
 if args[1]=='info': output='engine'
 elif command==['network','ls']: output=network+'\t'+name
 elif command==['network','inspect']:
  output=json.dumps([dict(Id=network,Name=name,Driver='bridge',Scope='local',Created='now',Labels=labels,Containers={})])
 elif command==['container','ls']: output=container if attached else ''
 elif command==['container','inspect']:
  output=json.dumps([dict(Id=container,NetworkSettings=dict(Networks={name:dict(NetworkID=network)}))])
 elif command==['volume','ls']: output=''
 elif command==['network','rm']:
  assert args[-1]==network
  removed.append(network)
  output=network
 else: raise AssertionError(args)
 return types.SimpleNamespace(returncode=0,stdout=output,stderr='')
subprocess.run=run
class LocalPeer:
 def __init__(self,*args): pass
 def __enter__(self): return self
 def __exit__(self,*args): pass
 def settimeout(self,*args): pass
 def connect(self,path): assert path=='/run/docker.sock'
 def getsockopt(self,*args): return struct.pack('3i',1,0,0)
socket.socket=LocalPeer
os.readlink=lambda path: '/usr/bin/dockerd'
os.environ['DOCKER_HOST']='unix:///run/docker.sock'
os.environ.pop('DOCKER_CONTEXT',None)
def request(mode, **parameters):
 args=dict(Mode=mode,EngineId='engine',RequireLocal=True,**parameters)
 sys.argv=['probe',base64.b64encode(json.dumps(args).encode()).decode()]
 output=io.StringIO()
 with contextlib.redirect_stdout(output):
  try:
   exec(script,{'__name__':'__main__'})
  except SystemExit as result:
   assert result.code==0
 return json.loads(output.getvalue())
assert request('containers',NetworkScope='e'*64)['Networks'][network]['Proof'] is None
proof=request('containers',NetworkScope=scope)['Networks'][network]['Proof']
assert proof
params=dict(NetworkScope=scope,Kind='network',ResourceId=network,Proof=proof,ApprovedContainers=[container])
attached=True
assert request('remove-docker-resource',ValidateOnly=True,**params)['Ready']==network
try:
 request('remove-docker-resource',**params)
except ValueError as error:
 assert 'in use' in str(error)
else:
 raise AssertionError('stopped consumer did not protect the network')
assert removed==[]
attached=False
assert request('remove-docker-resource',**params)['Removed']==network
assert removed==[network]
""";
        await RunHarnessAsync(harness);
    }

    [Fact]
    public void StoppedForeignContainerProtectsMountsAndImages()
    {
        var image = new Resource("image", "sha256:image-a", "v8-ci image metadata", [], null);
        var volume = new Resource("volume", "volume-a", "v8-ci volume metadata", [], null);
        var directory = new Resource("path", "/srv/v8-ci/data", "v8-ci managed data", [], null);
        var ownImage = new Resource("image", "sha256:image-b", "v8-ci image metadata", [], null);
        var boundVolume = new Resource("volume", "volume-b", "v8-ci volume metadata", [], null);
        var container = new ServerUninstallDocker.Container("foreign", image.Id, false,
            [volume.Id], ["/srv/v8-ci/data/nested", "/var/lib/docker/volumes/volume-b/_data/work"], [], null);

        var volumePaths = new Dictionary<string, ServerUninstallDocker.Volume>
        {
            [boundVolume.Id] = new("proof", "/var/lib/docker/volumes/volume-b/_data")
        };
        var result = ServerUninstallDocker.Merge([image, volume, directory, ownImage, boundVolume], [container], volumePaths);
        var plan = Build(new("pinned", "engine", true, ["/srv/v8-ci"], result, []));

        Assert.Equal(ownImage.Id, Assert.Single(plan.Remove).Id);
        Assert.Contains(plan.Keep, item => item.Id == image.Id);
        Assert.Contains(plan.Keep, item => item.Id == volume.Id);
        Assert.Contains(plan.Keep, item => item.Id == directory.Id);
        Assert.Contains(plan.Keep, item => item.Id == boundVolume.Id);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RemoteEndpointIsRejectedBeforeInspectingDockerEngine()
    {
        var source = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false);
        var harness = "script = " + JsonSerializer.Serialize(source) + "\n" + """
import base64, json, os, subprocess, sys
env = dict(os.environ, DOCKER_HOST='tcp://example.test:2376')
env.pop('DOCKER_CONTEXT', None)
request = base64.b64encode(json.dumps(dict(Mode='list', RequireLocal=True)).encode()).decode()
result = subprocess.run([sys.executable, '-c', script, request], env=env, capture_output=True, text=True)
assert result.returncode == 0, result.stderr
data = json.loads(result.stdout)
assert data['Local'] is False and data['EngineId'] == '' and data['Errors'], data
""";
        await RunHarnessAsync(harness);
    }

    private static async Task RunHarnessAsync(string harness)
    {
        using var process = Process.Start(new ProcessStartInfo("wsl.exe", "-d Ubuntu --exec python3 -")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false)
        })!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
    }
}
