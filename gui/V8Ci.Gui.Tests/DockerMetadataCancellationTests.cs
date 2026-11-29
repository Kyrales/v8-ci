using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class DockerMetadataCancellationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchMetadataProbeStopsItsProcessOnCancellationOrTimeout(bool timeout)
    {
        var root=Directory.CreateTempSubdirectory("metadata-probe-stop-").FullName;
        try
        {
            var id="sha256:"+new string('a',64);var second="sha256:"+new string('b',64);
            var state=Path.Combine(root,"state.json");var marker=Path.Combine(root,"started");
            await File.WriteAllTextAsync(state,new JsonObject{["components"]=true,["context"]="desktop-linux",["endpoint"]="npipe:////./pipe/dockerDesktopLinuxEngine",
                ["targetReference"]="local/test:tag",["candidateId"]=id,["scenario"]="success",["images"]=new JsonArray(),["metadataWait"]=marker}.ToJsonString());
            var exe=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
            var environment=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
            var owner=new OperationSnapshot(Guid.NewGuid(),ProjectCatalog.Resolve(root),OperationKind.Plan,exe,[],root,environment,[],[]);
            var runtime=new DockerRuntime(exe,environment){ProbeTimeout=TimeSpan.FromSeconds(timeout?5:30)};
            using var cancellation=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var task=runtime.ProbeAsync(owner,["--context","desktop-linux","image","inspect",id,second,"--format",LocalImageCatalog.MetadataFormat],cancellation.Token);
            while(!File.Exists(marker)){cancellation.Token.ThrowIfCancellationRequested();if(task.IsCompleted)await task;await Task.Delay(20,cancellation.Token);}
            var pid=int.Parse(await File.ReadAllTextAsync(marker,cancellation.Token));
            if(timeout)await Assert.ThrowsAsync<TimeoutException>(()=>task);
            else{cancellation.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);}
            try{using var process=Process.GetProcessById(pid);Assert.True(process.HasExited);}
            catch(ArgumentException){}
            var invalid=new[]{"--context","desktop-linux","image","inspect",id,"--privileged","--format",LocalImageCatalog.MetadataFormat};
            Assert.False(DockerRuntime.IsInspectionArguments(invalid));
        }
        finally{Directory.Delete(root,true);}
    }
}
