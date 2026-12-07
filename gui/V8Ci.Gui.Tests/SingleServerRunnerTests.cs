using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class SingleServerRunnerTests
{
    [Fact]
    public void ReplacementRefreshesAllEndpointReferencesAndPreservesOtherServerAndCheckpoint()
    {
        var directory=Directory.CreateTempSubdirectory("single-runner-");
        try
        {
            var store=new ServerProfileStore(directory.FullName);
            var old=new RemoteImageInputs{RunnerServerPath="/srv/v8-ci/inputs/software/v8-runner/develop/"+new string('a',64)+"/v8-runner",
                RunnerSha256=new string('a',64),RunnerVersion="0.11.2"};
            var profile=new ServerProfile{Host="one.example",ImageInputs=old,PendingImageInputs=old};
            var other=new ServerProfile{Host="other.example",ImageInputs=old};store.Save([profile,other]);
            var project=new LocalProjectKey("peer",Path.Combine(directory.FullName,"v8ci.yaml"));
            store.UpdateConnected(profile,project,current=>current with{ImageInputs=old});
            var selected=old with{RunnerServerPath=ServerImageBuild.SharedRunnerPath,RunnerSha256=new string('b',64),RunnerVersion="0.11.3"};
            store.UpdateSharedRunner(profile,selected);
            Assert.Equal(selected.RunnerSha256,store.Load().Single(p=>p.Id==profile.Id).ImageInputs!.RunnerSha256);
            Assert.Equal(selected.RunnerServerPath,store.Load(project).Single(p=>p.Id==profile.Id).ImageInputs!.RunnerServerPath);
            Assert.Equal(old,store.Load().Single(p=>p.Id==profile.Id).PendingImageInputs);
            Assert.Equal(old,store.Load().Single(p=>p.Id==other.Id).ImageInputs);
        }
        finally{directory.Delete(true);}
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task LinuxPublicationReplacesOneFileAndRemovesPriorHashedCopies()
    {
        var template=DockerRecipeTemplate.Render("remote-image-build",new Dictionary<string,string>(),false);
        var functions=template[template.IndexOf("copy_file()",StringComparison.Ordinal)..template.IndexOf("state()",StringComparison.Ordinal)]+
            template[template.IndexOf("physical_directory()",StringComparison.Ordinal)..template.IndexOf("stage=save-inputs",StringComparison.Ordinal)];
        var script="functions="+JsonSerializer.Serialize(functions)+"\nprune="+JsonSerializer.Serialize(ServerRunnerStorage.PruneScript)+"\n"+"""
            import hashlib,json,pathlib,subprocess,tempfile
            with tempfile.TemporaryDirectory(prefix='single-runner-') as directory:
                root=pathlib.Path(directory)
                (root/'context/inputs').mkdir(parents=True)
                first=root/'first';second=root/'second'
                first.write_bytes(b'runner-first');second.write_bytes(b'runner-second')
                runner=root/'inputs/software/v8-runner/v8-runner'
                old=runner.parent/'develop'/hashlib.sha256(first.read_bytes()).hexdigest()/'v8-runner'
                old.parent.mkdir(parents=True);old.write_bytes(first.read_bytes())
                shell='set -euo pipefail\ninputs_base='+str(root/'inputs')+'\ninput_owner='+('a'*64)+'\nprepared=();backups=();promoted=()\n'+functions
                first_shell=shell+'\npromote '+str(first)+' '+str(runner)+' 700\n'
                subprocess.run(['bash','-c',first_shell],check=True,cwd=root)
                manifest=runner.parent.parent/'.manifest.json'
                manifest.write_text(json.dumps(dict(Version=1,Files={'v8-runner/v8-runner':dict(Component='v8-runner',Version='1',Sha256=hashlib.sha256(first.read_bytes()).hexdigest(),Bytes=len(first.read_bytes()))},System=dict(entries=[],metadata=None))))
                shell+='\npromote '+str(second)+' '+str(runner)+' 700\npromote '+str(second)+' '+str(runner)+' 700\n'
                shell+='for backup in "${backups[@]}"; do if [[ -n $backup ]]; then rm -f -- "$backup"; fi; done\n'
                shell+=prune.replace('/srv/v8-ci/inputs/software/v8-runner',str(runner.parent))
                subprocess.run(['bash','-c',shell],check=True,cwd=root)
                assert runner.read_bytes()==b'runner-second'
                assert runner.stat().st_mode&0o777==0o700
                assert [p for p in runner.parent.rglob('v8-runner') if p.is_file()]==[runner]
            """;
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var error=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,await error);
    }
}
