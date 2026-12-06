using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class OfflineRecipeTests
{
    [Theory]
    [Trait("Category","Workstation")]
    [InlineData("file","1Cv8.1CD")]
    [InlineData("server","base.dt")]
    public async Task SeedCopyKeepsDirectoriesSearchableWithoutLinuxCapabilities(string seedMode,string seedFile)
    {
        var root=System.IO.Directory.CreateTempSubdirectory("v8ci-seed-permissions-");
        var image="local/v8-ci-seed-permissions-test:"+Guid.NewGuid().ToString("N");
        async Task<(int Exit,string Log)> Docker(params string[] args)
        {
            var start=new System.Diagnostics.ProcessStartInfo("docker"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};
            foreach(var arg in args)start.ArgumentList.Add(arg);
            using var process=System.Diagnostics.Process.Start(start)!;
            var error=process.StandardError.ReadToEndAsync();var output=process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();return(process.ExitCode,await output+await error);
        }
        try
        {
            var inputs=System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root.FullName,"inputs"));
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(inputs.FullName,seedFile),"seed");
            var recipe=new RecipeBuilder().GenerateRemoteOffline(new(){Repository="v8-ci-remote",SeedMode=seedMode,RunnerVersion="0.11.3"})[".v8-ci/docker/Dockerfile"];
            var copy=recipe.Split('\n').Single(line=>line.StartsWith("COPY --chmod=0600 inputs/",StringComparison.Ordinal));
            var prepare=System.Text.RegularExpressions.Regex.Match(recipe,@"mkdir -p /opt/onec-ci/base-ib && chmod 0755 /opt/onec-ci /opt/onec-ci/base-ib").Value;
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(root.FullName,"Dockerfile"),
                "FROM alpine:3.22\n"+(prepare.Length==0?"":"RUN "+prepare+"\n")+copy+"\n");
            var build=await Docker("build","--pull=false","--network=none","--tag",image,root.FullName);
            Assert.True(build.Exit==0,build.Log);
            var run=await Docker("run","--rm","--network=none","--cap-drop","ALL","--security-opt","no-new-privileges",image,
                "/bin/sh","-ec","test -x /opt/onec-ci; test -x /opt/onec-ci/base-ib; test -s /opt/onec-ci/base-ib/"+seedFile+
                "; test \"$(stat -c %a /opt/onec-ci/base-ib/"+seedFile+")\" = 600");
            Assert.True(run.Exit==0,"Base must be readable with cap-drop ALL. "+run.Log);
        }
        finally
        {
            await Docker("image","rm","--no-prune",image);
            if(!root.FullName.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Unsafe temporary directory");
            root.Delete(true);
        }
    }
    [Fact]
    [Trait("Category","Workstation")]
    public async Task ChangingOnlySeedAndRunnerKeepsInstallerBindMountCached()
    {
        var root=System.IO.Directory.CreateTempSubdirectory("v8ci-cache-");
        try
        {
            var inputs=System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root.FullName,"inputs"));
            foreach(var name in new[]{"platform.run","edt.tar.gz","v8-runner","1Cv8.1CD"})
                await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(inputs.FullName,name),name);
            var recipe=new RecipeBuilder().GenerateRemoteOffline(new(){Repository="v8-ci-remote",RequiresEdt=true,RunnerVersion="0.11.3"})[".v8-ci/docker/Dockerfile"];
            var install=recipe.Split('\n').Single(line=>line.StartsWith("RUN --mount=",StringComparison.Ordinal));
            var mounts=System.Text.RegularExpressions.Regex.Matches(install,@"--mount=\S+").Select(match=>match.Value);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(root.FullName,"Dockerfile"),
                "FROM alpine:3.22 AS installed\nRUN "+string.Join(' ',mounts)+" sha256sum /distr/platform.run /distr/edt.tar.gz > /installed\n"+
                "FROM scratch\nCOPY --from=installed /installed /installed\nCOPY --chmod=0600 inputs/1Cv8.1CD /1Cv8.1CD\nCOPY inputs/v8-runner /v8-runner\n");
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(root.FullName,".dockerignore"),"out\n");
            async Task<string> Build()
            {
                var start=new System.Diagnostics.ProcessStartInfo("docker"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};
                foreach(var arg in new[]{"build","--pull=false","--network=none","--progress=plain","--output","type=local,dest="+System.IO.Path.Combine(root.FullName,"out"),root.FullName})start.ArgumentList.Add(arg);
                using var process=System.Diagnostics.Process.Start(start)!;
                var log=process.StandardError.ReadToEndAsync();var output=process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();var text=await log+await output;Assert.True(process.ExitCode==0,text);return text;
            }
            await Build();
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(inputs.FullName,"1Cv8.1CD"),"changed seed");
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(inputs.FullName,"v8-runner"),"changed runner");
            var second=await Build();
            var step=System.Text.RegularExpressions.Regex.Match(second,@"(?m)^(#\d+) \[installed \d+/\d+\] RUN .*sha256sum");
            Assert.True(step.Success,second);Assert.Contains(step.Groups[1].Value+" CACHED",second);
            Assert.Equal("changed seed",await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(root.FullName,"out","1Cv8.1CD")));
        }
        finally{root.Delete(true);}
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflineFinalRecipeUsesVerifiedLocalSystemImageAndOnlyExistingInputs(bool edt)
    {
        var settings=new DockerBuildSettings{Repository="v8-ci-remote",RequiresEdt=edt,OnecVersion="8.5.4.2072",EdtVersion="2026.2.2",RunnerVersion="0.11.3"};
        var files=new RecipeBuilder().GenerateRemoteOffline(settings);
        var recipe=files[".v8-ci/docker/Dockerfile"];
        Assert.StartsWith("ARG V8_CI_SYSTEM_IMAGE\nFROM ${V8_CI_SYSTEM_IMAGE}\n",recipe);
        foreach(var forbidden in new[]{"apt-get","http://","https://","git clone","scrot-builder","microsoft-fonts","cargo","# syntax="})
            Assert.DoesNotContain(forbidden,recipe);
        Assert.Contains("COPY inputs/v8-runner",recipe);
        Assert.Contains("COPY v8-ci",recipe);
        Assert.Contains("8.5.4.2072",recipe);
        Assert.Contains("source=inputs/platform.run,target=/distr/platform.run",recipe);
        Assert.DoesNotContain("source=inputs,target=",recipe);
        Assert.Equal(edt,recipe.Contains("source=inputs/edt.tar.gz,target=/distr/edt.tar.gz"));
        Assert.DoesNotContain("cp /distr/edt.tar.gz",recipe);
        Assert.Contains("COPY --chmod=0600 inputs/1Cv8.1CD",recipe);
        Assert.DoesNotContain("RUN chmod 0600 /opt/onec-ci/base-ib",recipe);
        Assert.Equal(edt,recipe.Contains("edt.tar.gz"));
        Assert.Contains("/tmp/platform.run --mode unattended",files[".v8-ci/docker/scripts/install.sh"]);
        Assert.Contains("rm -f -- /tmp/platform.run",files[".v8-ci/docker/scripts/install.sh"]);
        if(edt)Assert.Contains("tar -xzf /distr/edt.tar.gz",files[".v8-ci/docker/scripts/install.sh"]);
    }

    [Fact]
    public void NormalRecipeRetainsNetworkPreparationAndDoesNotRequireOfflineArguments()
    {
        var files=new RecipeBuilder().GenerateRemote(new(){Repository="v8-ci-remote",RunnerVersion="0.11.3"});
        Assert.Contains("apt-get update",files[".v8-ci/docker/Dockerfile"]);
        Assert.DoesNotContain("V8_CI_SYSTEM_IMAGE",files[".v8-ci/docker/Dockerfile"]);
    }
}
