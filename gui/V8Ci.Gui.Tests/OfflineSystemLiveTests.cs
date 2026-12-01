using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class OfflineSystemLiveTests
{
    [Fact]
    [Trait("Category","Workstation")]
    public async Task RealSystemBuildStartsColdWithoutNetworkAndReusesImageAfterDeletingTransferredDependencies()
    {
        if(Environment.GetEnvironmentVariable("V8CI_OFFLINE_SYSTEM_LIVE")!="1")throw new InvalidOperationException("Set V8CI_OFFLINE_SYSTEM_LIVE=1 for 192.168.1.43.");
        var local=Environment.GetEnvironmentVariable("V8CI_OFFLINE_LIVE_ROOT")??throw new InvalidOperationException("Set V8CI_OFFLINE_LIVE_ROOT.");
        var store=new ServerProfileStore();var profile=store.Load().Single(item=>item.Host=="192.168.1.43");
        var control=new ServerSsh(profile,store);var id=Guid.NewGuid().ToString("N");
        var daemon="/srv/v8-ci/offline-acceptance/"+id;
        var operation="/srv/v8-ci/ci-image-builds/system-test-"+id;
        var defaultBefore=await control.RunAsync("docker info --format '{{.ID}}'",default);Assert.Equal(0,defaultBefore.ExitCode);
        string? receiptDirectory=null;
        var extraDirectories=new List<string>();
        try
        {
            var started=await control.RunAsync("bash -s -- start "+id,default,OfflineDaemonLifecycleTests.Script,TimeSpan.FromMinutes(2));
            Assert.True(started.ExitCode==0,started.Output+started.Error);
            var line=started.Output.Split('\n').Single(item=>item.StartsWith("OFFLINE_DAEMON_READY\t"));
            var engine=line.Split('\t')[3].Trim();
            receiptDirectory="/srv/v8-ci/offline-cache/images/"+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(engine)));
            await File.WriteAllTextAsync(Path.Combine(local,"isolated-system-network.txt"),started.Output);
            var ssh=new HostSsh(control,"unix://"+daemon+"/docker.sock");
            var actualEngine=await ssh.RunAsync("docker info --format '{{.ID}}'",default);
            Assert.Equal(engine,actualEngine.Output.Trim());Assert.NotEqual(defaultBefore.Output.Trim(),engine);
            profile=profile with{DockerConfigPath=daemon+"/client"};
            var builder=new ServerImageBuild(ssh,profile);
            using var bundle=await OfflineImageBundle.PrepareAsync(local,default);
            var definition=new OfflineSystemBuild(bundle.RecipeRevision,bundle.LocalReference,bundle.SourceManifestDigest,bundle.BaseLayers);
            Assert.False(await builder.IsOfflineImageReadyAsync(definition,false,default));
            Assert.False(await builder.IsOfflineImageReadyAsync(definition,true,default));
            var setup=await control.RunAsync($"umask 077; test \"$(realpath -m /srv/v8-ci/ci-image-builds)\" = /srv/v8-ci/ci-image-builds && mkdir -p /srv/v8-ci/ci-image-builds && mkdir -m 700 '{operation}'",default);
            Assert.Equal(0,setup.ExitCode);
            var checksum=await builder.StageOfflineSystemAsync(bundle,definition,false,operation,default,null,null);
            var layout=await control.RunAsync("find "+ServerSsh.Quote(operation+"/system")+" -mindepth 2 -type d -print",default);
            Assert.Equal(0,layout.ExitCode);Assert.Equal("",layout.Output.Trim());
            Assert.All(bundle.Files,file=>Assert.Equal(file.Component+"/"+Path.GetFileName(file.LocalPath),file.RelativePath));
            var worker="set -euo pipefail\numask 077\nid="+id+"\ncd "+ServerSsh.Quote(operation)+"\ndocker_cmd() { printf '%q ' \"$@\" >> docker-commands.log; printf '\\n' >> docker-commands.log; docker \"$@\"; }\nstate() { :; }\n";
            var first=await ssh.RunAsync(worker+definition.WorkerScript(checksum),default,timeout:TimeSpan.FromMinutes(15));
            await File.WriteAllTextAsync(Path.Combine(local,"isolated-system-build.log"),first.Output+first.Error);
            Assert.True(first.ExitCode==0,"System build failed; see isolated-system-build.log: "+first.Error);
            Assert.NotEqual(0,(await control.RunAsync("docker image inspect "+ServerSsh.Quote(definition.SystemReference),default)).ExitCode);
            Assert.True(await builder.IsOfflineImageReadyAsync(definition,false,default));
            var transferred=ssh.Bytes;
            var remove=await control.RunAsync($"test \"$(realpath -e '{operation}/system')\" = '{operation}/system' && test -O '{operation}/system' && rm -rf -- '{operation}/system'; : > '{operation}/docker-commands.log'",default);
            Assert.Equal(0,remove.ExitCode);
            var repeated=await ssh.RunAsync(worker+definition.WorkerScript("-"),default,timeout:TimeSpan.FromMinutes(2));
            Assert.True(repeated.ExitCode==0,repeated.Output+repeated.Error);Assert.Contains("без изменений",repeated.Output);
            var commands=await control.RunAsync("cat "+ServerSsh.Quote(operation+"/docker-commands.log"),default);
            Assert.DoesNotContain("build ",commands.Output);Assert.DoesNotContain("load ",commands.Output);
            Assert.Equal(transferred,ssh.Bytes);
            await File.WriteAllTextAsync(Path.Combine(local,"isolated-system-result.txt"),$"First input transfer: {transferred} bytes\nSecond: 0 bytes; no load/build; prepared input directory absent\n"+commands.Output);
            if(Environment.GetEnvironmentVariable("V8CI_OFFLINE_FULL_COMPOSITIONS")=="1")
            {
                bundle.Dispose();
                var acceptance=profile with{Id=Guid.NewGuid(),ProjectUrl="https://offline.test/acceptance-"+id,CiProvider="",Registry="local",PolicyPath=operation+"/no-policy.yaml"};
                extraDirectories.Add("/srv/v8-ci/ci-image-builds/"+acceptance.Id.ToString("N"));
                extraDirectories.Add("/srv/v8-ci/inputs/acceptance-"+id);
                var builds=new ServerImageBuild(ssh,acceptance);
                var newPlatformOnly=Environment.GetEnvironmentVariable("V8CI_OFFLINE_NEW_PLATFORM_ONLY")=="1";
                var cases=newPlatformOnly?new[]{(RemoteBaseFormat.Dump,false)}:new[]{(RemoteBaseFormat.Dump,true),(RemoteBaseFormat.File,true),(RemoteBaseFormat.Dump,false),(RemoteBaseFormat.File,false)};
                foreach(var (format,edt) in cases)
                {
                    var version=newPlatformOnly?"8.5.4.2072":"8.5.1.1621";
                    var inputs=new RemoteImageInputs{ServerWithoutInternet=true,ImageFilesDirectory=local,BaseFormat=format,
                        Base=new(newPlatformOnly?@"F:\1C\Projects\v8_ci_gitlab\build\ci\template-export-20261029\base.dt":format==RemoteBaseFormat.Dump?@"F:\1C\Projects\v8_ci_gitlab\build\seed\base.dt":@"F:\1C\Projects\v8_ci_gitlab\build\ib\1Cv8.1CD"),
                        Platform=new(@"C:\Downloads\server64_"+version.Replace('.','_')+".zip"),PlatformVersion=version,
                        Edt=edt?new(@"F:\1C\Projects\RT_VT\onec-images\distr\1c_edt_distr_offline_2026.2.2_21_linux_x86_64.tar.gz"):null,EdtVersion="2026.2.2",
                        RunnerRevision="develop",TargetRepository="local/acceptance-"+id};
                    var buildId=Guid.NewGuid();
                    if(newPlatformOnly)
                    {
                        var preview=builds.Preview(buildId,inputs);var project="/srv/v8-ci/inputs/acceptance-"+id;
                        Assert.Equal(0,(await control.RunAsync($"umask 077; mkdir -p '{project}/base'; printf '%s\\n' '{preview.StorageScope}' > '{project}/.v8-ci-owner'",default)).ExitCode);
                        using var old=File.OpenRead(@"F:\1C\Projects\v8_ci_gitlab\build\seed\base.dt");
                        await control.UploadAsync(old,preview.BasePath,default);
                    }
                    var state=await builds.BuildAsync(buildId,inputs,null,default);
                    var deadline=DateTimeOffset.UtcNow.AddMinutes(30);
                    while(state.Status is "staging" or "running")
                    {
                        Assert.True(DateTimeOffset.UtcNow<deadline,"Timed out observing owned acceptance build "+buildId);
                        await Task.Delay(TimeSpan.FromSeconds(5));
                        state=(await builds.GetStatusAsync(buildId,default))!;
                        await File.WriteAllTextAsync(Path.Combine(local,$"composition-{version}-{format}-{edt}.log"),state.Status+" / "+state.Stage+"\n"+state.Log);
                    }
                    Assert.True(state.Verified,$"{format}, EDT={edt}: {state.Status}/{state.Stage}; see composition log");
                    var final=await builds.FinalizeAsync(state,inputs,default);Assert.True(final.Verified);
                    Assert.NotEqual(0,(await control.RunAsync("docker image inspect "+ServerSsh.Quote(final.Reference),default)).ExitCode);
                    using(var expected=File.OpenRead(inputs.Base.LocalPath))
                    {
                        var hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(expected));
                        var stored=await ssh.RunAsync("docker run --rm --network none --entrypoint sha256sum "+ServerSsh.Quote(final.Reference)+" /opt/onec-ci/base-ib/"+(format==RemoteBaseFormat.Dump?"base.dt":"1Cv8.1CD"),default);
                        Assert.Equal(0,stored.ExitCode);Assert.StartsWith(hash,stored.Output);
                    }
                    Assert.Equal(0,(await ssh.RunAsync("docker image rm -- "+ServerSsh.Quote(final.Reference)+" && docker builder prune --all --force",default,timeout:TimeSpan.FromMinutes(2))).ExitCode);
                    var inputRoot="/srv/v8-ci/inputs/acceptance-"+id;
                    Assert.Equal(0,(await control.RunAsync($"test \"$(realpath -e '{inputRoot}')\" = '{inputRoot}' && test -O '{inputRoot}' && rm -rf -- '{inputRoot}'",default)).ExitCode);
                }
            }
        }
        finally
        {
            var stopped=await control.RunAsync("bash -s -- stop "+id,default,OfflineDaemonLifecycleTests.Script,TimeSpan.FromMinutes(1));
            Assert.True(stopped.ExitCode==0,stopped.Output+stopped.Error);
            foreach(var path in new[]{operation,receiptDirectory}.OfType<string>().Concat(extraDirectories))
            {
                var cleaned=await control.RunAsync($"if test -e '{path}'; then test \"$(realpath -e '{path}')\" = '{path}' && test -O '{path}' && rm -rf -- '{path}'; fi",default);
                Assert.Equal(0,cleaned.ExitCode);
            }
            var after=await control.RunAsync("docker info --format '{{.ID}}'",default);Assert.Equal(0,after.ExitCode);Assert.Equal(defaultBefore.Output,after.Output);
        }
    }

    private sealed class HostSsh(IServerSsh inner,string host):IServerSsh
    {
        internal long Bytes;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)=>
            inner.RunAsync("unset DOCKER_CONTEXT BUILDX_BUILDER BUILDKIT_HOST; export DOCKER_HOST="+ServerSsh.Quote(host)+"; export DOCKER_CONFIG="+
                ServerSsh.Quote(host[7..host.LastIndexOf('/')]+"/client")+"; export BUILDX_CONFIG=\"$DOCKER_CONFIG/buildx\"\n"+
                "docker() { command /usr/bin/docker --host "+ServerSsh.Quote(host)+" \"$@\"; }; export -f docker\n"+command,ct,standardInput,timeout);
        public async Task UploadAsync(Stream source,string target,CancellationToken ct)
        {
            if(target.EndsWith("/build.sh",StringComparison.Ordinal))
            {
                // Pin detached workers too: no inherited shell or client context can select the default daemon.
                using var reader=new StreamReader(source,Encoding.UTF8,leaveOpen:true);
                var script=await reader.ReadToEndAsync(ct);
                script=script.Replace("#!/bin/bash\n","#!/bin/bash\nexport DOCKER_HOST="+ServerSsh.Quote(host)+"\ndocker() { command /usr/bin/docker --host "+ServerSsh.Quote(host)+" \"$@\"; }\n",StringComparison.Ordinal);
                using var pinned=new MemoryStream(Encoding.UTF8.GetBytes(script));
                await inner.UploadAsync(pinned,target,ct);Bytes+=pinned.Length;return;
            }
            var count=source.Length-source.Position;await inner.UploadAsync(source,target,ct);Bytes+=count;
        }
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>inner.DownloadAsync(source,target,ct);
    }
}
