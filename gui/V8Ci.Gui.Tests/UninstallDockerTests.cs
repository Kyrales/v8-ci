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
assert report['Networks']=={'c'*64:'other'}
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
